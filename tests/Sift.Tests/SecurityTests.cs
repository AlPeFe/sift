using System.Buffers.Binary;
using System.Diagnostics;
using Sift.Core.Config;
using Sift.Core.Pipeline;
using Sift.Core.Rules;
using Sift.Core.Vision;
using Xunit;

namespace Sift.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sift-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void PathSecurity_BlocksTraversalAndRootedEscape()
    {
        var root = Path.Combine(_tempDir, "root");
        Directory.CreateDirectory(root);

        Assert.Throws<UnauthorizedAccessException>(() => PathSecurity.ResolveConfinedDirectory(root, "../outside"));
        Assert.Throws<UnauthorizedAccessException>(() => PathSecurity.ResolveConfinedDirectory(root, "Imagenes/../../outside"));
        Assert.Throws<UnauthorizedAccessException>(() => PathSecurity.ResolveConfinedDirectory(root, "/etc/passwd"));
        Assert.Throws<UnauthorizedAccessException>(() => PathSecurity.ResolveConfinedDirectory(root, "ok\0evil"));

        var valid = PathSecurity.ResolveConfinedDirectory(root, "Imagenes/NSFW/Anime");
        Assert.Equal(Path.Combine(root, "Imagenes", "NSFW", "Anime"), valid);
    }

    [Fact]
    public void PathSecurity_RejectsSymlinksAndLinuxFifosWithoutHanging()
    {
        var secretTarget = Path.Combine(_tempDir, "secret.pdf");
        File.WriteAllBytes(secretTarget, "%PDF-1.7\nsecret"u8.ToArray());

        var symlinkPath = Path.Combine(_tempDir, "link_to_secret.pdf");
        File.CreateSymbolicLink(symlinkPath, secretTarget);

        Assert.True(PathSecurity.IsRegularFile(secretTarget));
        Assert.False(PathSecurity.IsRegularFile(symlinkPath));

        var cfg = new SiftConfig { Vision = new VisionSettings { Enabled = false } };
        using var pipeline = new FileClassifierPipeline(cfg, loadVisionInProcess: false);

        var res = pipeline.Classify(symlinkPath);
        Assert.Equal(FileDecisionStage.Ignored, res.Stage);

        var move = FileMover.Move(symlinkPath, _tempDir, "Documentos", dryRun: false);
        Assert.False(move.Moved);
        Assert.True(File.Exists(secretTarget));

        if (OperatingSystem.IsLinux())
        {
            var fifoPath = Path.Combine(_tempDir, "evil_pipe.jpg");
            using var mkfifo = Process.Start("mkfifo", fifoPath);
            mkfifo?.WaitForExit(2000);
            if (File.Exists(fifoPath))
            {
                // Must immediately detect FIFO via statx without blocking on File.OpenRead!
                Assert.False(PathSecurity.IsRegularFile(fifoPath));
                var fifoRes = pipeline.Classify(fifoPath);
                Assert.Equal(FileDecisionStage.Ignored, fifoRes.Stage);
            }
        }
    }

    [Fact]
    public void ArchiveInspector_BlocksOversizedDecompressionBomb()
    {
        // Simulate a stream producing 2 MB when budget is 512 KB
        using var oversized = new MemoryStream(new byte[2 * 1024 * 1024]);
        using var rejected = ArchiveInspector.CopyBounded(oversized, maxBytes: 512 * 1024);
        Assert.Null(rejected);

        // Within budget succeeds
        using var small = new MemoryStream(new byte[32 * 1024]);
        using var ok = ArchiveInspector.CopyBounded(small, maxBytes: 512 * 1024);
        Assert.NotNull(ok);
        Assert.Equal(32 * 1024, ok.Length);
    }

    [Fact]
    public void ImagePreprocessor_RejectsPixelFloodPngHeader()
    {
        // Minimal PNG signature + IHDR claiming 50000x50000 pixels (would be 10 GB RGBA!)
        var bombPng = Path.Combine(_tempDir, "bomb.png");
        var bytes = new byte[8 + 4 + 4 + 13 + 4];
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(bytes.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), 50_000); // width
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), 50_000); // height
        bytes[24] = 8; // bit depth
        bytes[25] = 2; // RGB
        File.WriteAllBytes(bombPng, bytes);

        Assert.Throws<InvalidDataException>(() => ImageTensorPreprocessor.PreprocessFile(bombPng));
    }

    [Fact]
    public void OnnxSessionPool_RejectsTamperedModelSha256()
    {
        var fakeModels = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(fakeModels);
        File.WriteAllBytes(Path.Combine(fakeModels, "anime_real.onnx"), [0xDE, 0xAD, 0xBE, 0xEF]);
        File.WriteAllText(Path.Combine(fakeModels, "manifest.json"), """
            {
              "models": {
                "anime_real": {
                  "file": "anime_real.onnx",
                  "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
                }
              }
            }
            """);

        using var pool = new LazyOnnxSessionPool(fakeModels, new VisionSettings { VerifyModelChecksums = true, IdleUnloadSeconds = 0 });
        var dummyBuf = System.Buffers.ArrayPool<float>.Shared.Rent(RentedImageTensor.TotalLength);
        using var tensor = new RentedImageTensor(dummyBuf);

        var ex = Assert.Throws<InvalidDataException>(() =>
        {
            Span<float> probs = stackalloc float[2];
            pool.RunProbs(SiftModelId.AnimeReal, tensor, probs);
        });
        Assert.Contains("integrity check failed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PathSecurity_SanitizesAnsiAndEscapesSystemdDirectives()
    {
        var dirty = "evil\x1b]0;pwned\x07\r\n.png";
        var clean = PathSecurity.SanitizeForTerminal(dirty);
        Assert.DoesNotContain('\x1b', clean);
        Assert.DoesNotContain('\x07', clean);
        Assert.DoesNotContain('\r', clean);
        Assert.DoesNotContain('\n', clean);

        Assert.Throws<ArgumentException>(() => PathSecurity.EscapeSystemdValue("/tmp/bad\nExecStart=/bin/sh"));
        Assert.Equal("\"%%h/my \\\"dir\\\"\"", PathSecurity.EscapeSystemdExecArg("%h/my \"dir\""));
    }

    [Fact]
    public void TransactionJournal_CreatesOwnerOnly0600FileOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;

        var journalPath = Path.Combine(_tempDir, ".sift-journal.jsonl");
        var journal = new TransactionJournal(journalPath);
        journal.Append(new JournalEntry("b1", DateTimeOffset.UtcNow, "/a", "/b", "NSFW/Anime", "test", 0.99f));

        var mode = File.GetUnixFileMode(journalPath);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public void PathSecurity_BlocksSymlinkedTargetDirectoryEscape()
    {
        var root = Path.Combine(_tempDir, "dest_root");
        var outside = Path.Combine(_tempDir, "outside_dir");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);

        var symlinkDir = Path.Combine(root, "Documentos");
        Directory.CreateSymbolicLink(symlinkDir, outside);

        Assert.Throws<UnauthorizedAccessException>(() => PathSecurity.ResolveConfinedDirectory(root, "Documentos"));
        Assert.Throws<UnauthorizedAccessException>(() => PathSecurity.ResolveConfinedDirectory(root, "Documentos/Sub"));
    }

    [Fact]
    public void OnnxSessionPool_FailsClosedWhenManifestIsMissing()
    {
        var fakeModels = Path.Combine(_tempDir, "no_manifest_models");
        Directory.CreateDirectory(fakeModels);
        File.WriteAllBytes(Path.Combine(fakeModels, "anime_real.onnx"), [0x01, 0x02, 0x03]);

        using var pool = new LazyOnnxSessionPool(fakeModels, new VisionSettings { VerifyModelChecksums = true, IdleUnloadSeconds = 0 });
        var dummyBuf = System.Buffers.ArrayPool<float>.Shared.Rent(RentedImageTensor.TotalLength);
        using var tensor = new RentedImageTensor(dummyBuf);

        var ex = Assert.Throws<InvalidDataException>(() =>
        {
            Span<float> probs = stackalloc float[2];
            pool.RunProbs(SiftModelId.AnimeReal, tensor, probs);
        });
        Assert.Contains("fail-closed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
