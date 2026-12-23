using System.IO.Compression;
using System.Text;
using Sift.Core.Config;
using Sift.Core.Pipeline;
using Sift.Core.Rules;
using SkiaSharp;
using Xunit;

namespace Sift.Tests;

public sealed class PipelineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _repoRoot;

    public PipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sift-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repoRoot = FindRepoRoot();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "models")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    [Fact]
    public void MagicSniffer_DetectsRealFormats_EvenWithoutExtension()
    {
        Assert.Equal(SniffedKind.Image, MagicSniffer.SniffBytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], ""));
        Assert.Equal(SniffedKind.Image, MagicSniffer.SniffBytes([0xFF, 0xD8, 0xFF, 0xE0], ""));
        Assert.Equal(SniffedKind.Document, MagicSniffer.SniffBytes("%PDF-1.7"u8, ""));
        Assert.Equal(SniffedKind.Rom, MagicSniffer.SniffBytes("PFS0\x00\x00\x00\x00"u8, ""));
        Assert.Equal(SniffedKind.Rom, MagicSniffer.SniffBytes("MComprHD"u8, ""));
        Assert.Equal(SniffedKind.CameraRaw, MagicSniffer.SniffBytes("FUJIFILMCCD-RAW"u8, ".raf"));
        Assert.Equal(SniffedKind.Archive7z, MagicSniffer.SniffBytes([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04], ""));
    }

    [Fact]
    public void RomCatalog_DistinguishesRomsFromMarkdownAndOsIsos()
    {
        Assert.True(RomCatalog.TryGetConsole("Zelda.nsp", out var c1));
        Assert.Equal("Switch", c1);

        Assert.True(RomCatalog.TryGetConsole("Pokemon.gba", out var c2));
        Assert.Equal("GBA", c2);

        Assert.True(RomCatalog.TryGetConsole("Metroid Prime (USA).iso", out var c3));
        Assert.Equal("Disc-ISO", c3);

        // README.md must NEVER be classified as MegaDrive ROM
        Assert.False(RomCatalog.TryGetConsole("README.md", out _));

        // OS installer ISOs must NOT be classified as console ROMs
        Assert.False(RomCatalog.TryGetConsole("cachyos-desktop-linux-2612.iso", out _));
        Assert.True(RomCatalog.IsOsInstallerIso("cachyos-desktop-linux-2612.iso"));
    }

    [Fact]
    public void DeterministicRules_NeverLoadOnnxSessions()
    {
        var romFile = Path.Combine(_tempDir, "fire_emblem.gba");
        File.WriteAllBytes(romFile, [0x00, 0x01, 0x02, 0x03]);

        var pdfFile = Path.Combine(_tempDir, "invoice.pdf");
        File.WriteAllBytes(pdfFile, "%PDF-1.7\n"u8.ToArray());

        var partFile = Path.Combine(_tempDir, "movie.mkv.crdownload");
        File.WriteAllBytes(partFile, [0x01, 0x02]);

        var rawFile = Path.Combine(_tempDir, "DSC01234.ARW");
        File.WriteAllBytes(rawFile, [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00]);

        var shotFile = Path.Combine(_tempDir, "Screenshot_2026-12-23.png");
        CreateSolidPng(shotFile, 32, 32, new SKColor(20, 40, 60));

        var cfg = new SiftConfig { ModelsDirectory = Path.Combine(_repoRoot, "models") };
        using var pipeline = new FileClassifierPipeline(cfg);

        var rRom = pipeline.Classify(romFile);
        var rPdf = pipeline.Classify(pdfFile);
        var rPart = pipeline.Classify(partFile);
        var rRaw = pipeline.Classify(rawFile);
        var rShot = pipeline.Classify(shotFile);

        Assert.Equal(Path.Combine("ROMs", "GBA"), rRom.RelativeTargetFolder);
        Assert.Equal("Documentos", rPdf.RelativeTargetFolder);
        Assert.Equal(FileDecisionStage.Ignored, rPart.Stage);
        Assert.Equal("Fotos-Camara", rRaw.RelativeTargetFolder);
        Assert.Equal("Capturas", rShot.RelativeTargetFolder);

        // Zero ONNX models should have been loaded for any of these!
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public void ExifInspector_DetectsCameraJpegWithExif()
    {
        var camJpg = Path.Combine(_tempDir, "IMG_8821.jpg");
        CreateJpegWithCameraExif(camJpg, "SONY", "ILCE-7M4");

        var cfg = new SiftConfig { ModelsDirectory = Path.Combine(_repoRoot, "models") };
        using var pipeline = new FileClassifierPipeline(cfg);

        var res = pipeline.Classify(camJpg);
        Assert.Equal("Fotos-Camara", res.RelativeTargetFolder);
        Assert.Equal(FileDecisionStage.ExifMetadata, res.Stage);
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public void ArchiveInspector_DetectsRomInsideZipWithoutExtracting()
    {
        var zipPath = Path.Combine(_tempDir, "pack_mystery.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("Chrono Trigger (USA).sfc");
            using var s = entry.Open();
            s.Write([0x01, 0x02, 0x03, 0x04]);
        }

        var cfg = new SiftConfig { ModelsDirectory = Path.Combine(_repoRoot, "models") };
        using var pipeline = new FileClassifierPipeline(cfg);

        var res = pipeline.Classify(zipPath);
        Assert.Equal(Path.Combine("ROMs", "SNES"), res.RelativeTargetFolder);
        Assert.Equal(FileDecisionStage.ArchiveInspection, res.Stage);
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public void StrippedOnnxPipeline_ClassifiesRealAnimeAndMangaProbes_AndUnloadsOnIdle()
    {
        var probesDir = Path.Combine(_repoRoot, ".cache", "probes");
        var photoProbeRaw = Path.Combine(probesDir, "beignets_photo.png");
        var animeProbe = Path.Combine(probesDir, "anime_plot.png");
        var comicProbe = Path.Combine(probesDir, "comic_plot.png");

        Assert.True(File.Exists(photoProbeRaw), $"Probe missing: {photoProbeRaw}");
        Assert.True(File.Exists(animeProbe), $"Probe missing: {animeProbe}");
        Assert.True(File.Exists(comicProbe), $"Probe missing: {comicProbe}");

        // Re-encode through SkiaSharp (strips EXIF) so it exercises the ONNX real-photo branch
        var photoProbe = Path.Combine(_tempDir, "downloaded_photo.jpg");
        using (var bmp = SKBitmap.Decode(photoProbeRaw))
        using (var img = SKImage.FromBitmap(bmp))
        using (var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 92))
        using (var fs = File.Create(photoProbe))
        {
            encoded.SaveTo(fs);
        }

        var cfg = new SiftConfig
        {
            ModelsDirectory = Path.Combine(_repoRoot, "models"),
            Vision = new VisionSettings { Enabled = true, IdleUnloadSeconds = 1 }
        };

        using var pipeline = new FileClassifierPipeline(cfg);
        Assert.Equal(0, pipeline.LoadedOnnxSessions);

        var rPhoto = pipeline.Classify(photoProbe);
        Assert.Equal(FileDecisionStage.OnnxVision, rPhoto.Stage);
        Assert.True(rPhoto.Scores!["real"] > 0.5f, $"Expected real>0.5, got {rPhoto.Scores["real"]}");
        Assert.Equal("Imagenes/General", rPhoto.RelativeTargetFolder);

        // Matplotlib chart probes should be recognized as 2D UI/not_painting -> Imagenes/Graficos-UI
        var rAnimePlot = pipeline.Classify(animeProbe);
        Assert.Equal(FileDecisionStage.OnnxVision, rAnimePlot.Stage);
        Assert.True(rAnimePlot.Scores!["cls_not_painting"] > 0.7f, $"Expected not_painting>0.7, got {rAnimePlot.Scores["cls_not_painting"]}");
        Assert.Equal("Imagenes/Graficos-UI", rAnimePlot.RelativeTargetFolder);

        var rComicPlot = pipeline.Classify(comicProbe);
        Assert.Equal(FileDecisionStage.OnnxVision, rComicPlot.Stage);
        Assert.True(rComicPlot.Scores!["safe"] > 0.7f, $"Expected safe>0.7, got {rComicPlot.Scores["safe"]}");

        Assert.Equal(4, pipeline.LoadedOnnxSessions);

        // Verify explicit unload drops sessions back to 0
        int unloaded = pipeline.UnloadIdleModelsNow();
        Assert.Equal(4, unloaded);
        Assert.Equal(0, pipeline.LoadedOnnxSessions);

        // Re-load one model and confirm automatic idle timer unloads it on its own
        _ = pipeline.Classify(photoProbe);
        Assert.True(pipeline.LoadedOnnxSessions >= 2);
        Thread.Sleep(2500);
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public void MangaCbzArchive_SamplesPagesInMemoryAndClassifies()
    {
        var comicProbe = Path.Combine(_repoRoot, ".cache", "probes", "comic_plot.png");
        Assert.True(File.Exists(comicProbe));

        var cbzPath = Path.Combine(_tempDir, "vol01.cbz");
        using (var zip = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
        {
            for (int i = 1; i <= 5; i++)
            {
                zip.CreateEntryFromFile(comicProbe, $"{i:000}.png", CompressionLevel.Fastest);
            }
        }

        var cfg = new SiftConfig { ModelsDirectory = Path.Combine(_repoRoot, "models") };
        using var pipeline = new FileClassifierPipeline(cfg);

        var res = pipeline.Classify(cbzPath);
        Assert.Equal(FileDecisionStage.ArchiveOnnxSampling, res.Stage);
        Assert.Equal("Mangas", res.RelativeTargetFolder);
    }

    [Fact]
    public void FileMoverAndJournal_CollisionSafeMoveAndUndoRoundTrip()
    {
        var srcDir = Path.Combine(_tempDir, "in");
        var dstDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(dstDir, "Documentos"));

        // Pre-existing DIFFERENT file forces collision-safe renaming; IDENTICAL file is skipped as exact duplicate
        File.WriteAllText(Path.Combine(dstDir, "Documentos", "notes.pdf"), "existing");
        File.WriteAllText(Path.Combine(dstDir, "Documentos", "exact.pdf"), "identical-bytes");

        var dup = Path.Combine(srcDir, "exact.pdf");
        File.WriteAllText(dup, "identical-bytes");
        var dupOutcome = FileMover.Move(dup, dstDir, "Documentos", dryRun: false);
        Assert.False(dupOutcome.Moved);
        Assert.Contains("Exact duplicate", dupOutcome.SkippedReason);

        var incoming = Path.Combine(srcDir, "notes.pdf");
        File.WriteAllText(incoming, "incoming");

        var journal = new TransactionJournal(Path.Combine(_tempDir, "journal.jsonl"));
        var move = FileMover.Move(incoming, dstDir, "Documentos", dryRun: false);

        Assert.True(move.Moved);
        Assert.EndsWith("notes (1).pdf", move.DestinationPath);
        Assert.False(File.Exists(incoming));
        Assert.True(File.Exists(move.DestinationPath));

        journal.Append(new JournalEntry("b1", DateTimeOffset.UtcNow, move.SourcePath, move.DestinationPath, "Document", "test", 1f));
        var undo = journal.UndoBatch("b1", dryRun: false);

        Assert.Equal(1, undo.Restored);
        Assert.True(File.Exists(incoming));
        Assert.Equal("incoming", File.ReadAllText(incoming));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(dstDir, "Documentos", "notes.pdf")));
    }

    [Fact]
    public async Task FolderWatcher_IgnoresPartialsAndOrganizesCompletedDownload()
    {
        var watchDir = Path.Combine(_tempDir, "downloads");
        var destDir = Path.Combine(_tempDir, "sorted");
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(destDir);

        var cfg = new SiftConfig
        {
            ModelsDirectory = Path.Combine(_repoRoot, "models"),
            Watcher = new WatcherSettings { DebounceMs = 80, StabilityChecks = 1, StabilityIntervalMs = 50 }
        };

        using var pipeline = new FileClassifierPipeline(cfg);
        var journal = new TransactionJournal(Path.Combine(destDir, ".sift-journal.jsonl"));
        var watcher = new FolderWatcher(pipeline, cfg, journal);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var processedTcs = new TaskCompletionSource<WatchProcessedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = watcher.RunAsync(watchDir, destDir, dryRun: false, ev => processedTcs.TrySetResult(ev), cts.Token);

        // Simulate browser download: write .crdownload then atomically rename to .nsp
        var partial = Path.Combine(watchDir, "zelda.nsp.crdownload");
        var finalFile = Path.Combine(watchDir, "zelda.nsp");
        await File.WriteAllBytesAsync(partial, "PFS0\x00\x00\x00\x00"u8.ToArray(), cts.Token);
        await Task.Delay(120, cts.Token);
        File.Move(partial, finalFile);

        var ev = await processedTcs.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        cts.Cancel();
        await watchTask;

        Assert.Equal("ROM/Switch", ev.Classification.Category);
        Assert.True(ev.MoveOutcome?.Moved);
        Assert.True(File.Exists(Path.Combine(destDir, "ROMs", "Switch", "zelda.nsp")));
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public async Task FolderWatcher_ExitIfEmpty_AndAutoExitAfterIdle()
    {
        var watchDir = Path.Combine(_tempDir, "empty_watch");
        var destDir = Path.Combine(_tempDir, "empty_out");
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(destDir);

        var cfg = new SiftConfig
        {
            ModelsDirectory = Path.Combine(_repoRoot, "models"),
            Watcher = new WatcherSettings { DebounceMs = 40, StabilityChecks = 1, StabilityIntervalMs = 30 }
        };

        using var pipeline = new FileClassifierPipeline(cfg, loadVisionInProcess: false);
        var journal = new TransactionJournal(Path.Combine(destDir, ".sift-journal.jsonl"));
        var watcher = new FolderWatcher(pipeline, cfg, journal);

        // 1. ExitIfEmpty returns immediately when directory has no candidate files
        var ct = TestContext.Current.CancellationToken;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await watcher.RunAsync(watchDir, destDir, dryRun: false, new FolderWatcherOptions(SweepExistingOnStart: true, ExitIfEmpty: true, ExitAfterIdleSeconds: 5), _ => { }, ct);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected fast exit, took {sw.ElapsedMilliseconds}ms");

        // 2. With a pending file, SweepExistingOnStart processes it and ExitAfterIdleSeconds exits automatically
        var rom = Path.Combine(watchDir, "metroid.gba");
        await File.WriteAllBytesAsync(rom, [0x01, 0x02, 0x03], ct);
        int events = 0;
        await watcher.RunAsync(watchDir, destDir, dryRun: false, new FolderWatcherOptions(SweepExistingOnStart: true, ExitIfEmpty: true, ExitAfterIdleSeconds: 1), _ => Interlocked.Increment(ref events), ct);

        Assert.Equal(1, events);
        Assert.True(File.Exists(Path.Combine(destDir, "ROMs", "GBA", "metroid.gba")));
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public async Task FolderWatcher_WatchesMultipleFoldersSimultaneously()
    {
        var dirA = Path.Combine(_tempDir, "multi_a");
        var dirB = Path.Combine(_tempDir, "multi_b");
        var outA = Path.Combine(_tempDir, "out_a");
        var outB = Path.Combine(_tempDir, "out_b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(outA);
        Directory.CreateDirectory(outB);

        var cfg = new SiftConfig
        {
            ModelsDirectory = Path.Combine(_repoRoot, "models"),
            Watcher = new WatcherSettings { DebounceMs = 40, StabilityChecks = 1, StabilityIntervalMs = 30 }
        };

        using var pipeline = new FileClassifierPipeline(cfg, loadVisionInProcess: false);
        var journal = new TransactionJournal(Path.Combine(_tempDir, "multi-journal.jsonl"));
        var watcher = new FolderWatcher(pipeline, cfg, journal);

        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(Path.Combine(dirA, "game.gba"), [0x01, 0x02], ct);
        await File.WriteAllBytesAsync(Path.Combine(dirB, "paper.pdf"), "%PDF-1.7\n"u8.ToArray(), ct);

        int count = 0;
        var targets = new List<WatchTarget>
        {
            new() { Source = dirA, Destination = outA },
            new() { Source = dirB, Destination = outB }
        };

        await watcher.RunManyAsync(
            targets,
            dryRun: false,
            new FolderWatcherOptions(SweepExistingOnStart: true, ExitIfEmpty: true, ExitAfterIdleSeconds: 1),
            _ => Interlocked.Increment(ref count),
            ct);

        Assert.Equal(2, count);
        Assert.True(File.Exists(Path.Combine(outA, "ROMs", "GBA", "game.gba")));
        Assert.True(File.Exists(Path.Combine(outB, "Documentos", "paper.pdf")));
    }

    [Fact]
    public void BinaryIsoInspection_DetectsPspPlayStationAndElToritoOs()
    {
        // Synthetic PSP ISO9660 PVD at 0x8000
        var pspIso = Path.Combine(_tempDir, "mystery_game.iso");
        var pspBuf = new byte[0x8800];
        pspBuf[0x8000] = 1;
        "CD001"u8.CopyTo(pspBuf.AsSpan(0x8001));
        "PSP GAME"u8.CopyTo(pspBuf.AsSpan(0x8008));
        File.WriteAllBytes(pspIso, pspBuf);

        // Synthetic El Torito OS ISO at 0x8000 + 0x8800
        var osIso = Path.Combine(_tempDir, "mystery_disc.iso");
        var osBuf = new byte[0x9000];
        osBuf[0x8000] = 1;
        "CD001"u8.CopyTo(osBuf.AsSpan(0x8001));
        "MY_OS"u8.CopyTo(osBuf.AsSpan(0x8028));
        osBuf[0x8800] = 0;
        "CD001"u8.CopyTo(osBuf.AsSpan(0x8801));
        "EL TORITO SPECIFICATION"u8.CopyTo(osBuf.AsSpan(0x8807));
        File.WriteAllBytes(osIso, osBuf);

        var gguf = Path.Combine(_tempDir, "qwen.gguf");
        File.WriteAllBytes(gguf, "GGUF"u8.ToArray());

        var torrent = Path.Combine(_tempDir, "archive.torrent");
        File.WriteAllText(torrent, "d8:announce");

        var svg = Path.Combine(_tempDir, "icon.svg");
        File.WriteAllText(svg, "<svg/>");

        var cfg = new SiftConfig { ModelsDirectory = Path.Combine(_repoRoot, "models") };
        using var pipeline = new FileClassifierPipeline(cfg);

        Assert.Equal(Path.Combine("ROMs", "PSP"), pipeline.Classify(pspIso).RelativeTargetFolder);
        Assert.Equal("Instaladores", pipeline.Classify(osIso).RelativeTargetFolder);
        Assert.Equal("Modelos-IA", pipeline.Classify(gguf).RelativeTargetFolder);
        Assert.Equal("Torrents", pipeline.Classify(torrent).RelativeTargetFolder);
        Assert.Equal("Imagenes/Graficos-UI", pipeline.Classify(svg).RelativeTargetFolder);
        Assert.Equal(0, pipeline.LoadedOnnxSessions);
    }

    [Fact]
    public void TransparentPng_DecodesAndClassifiesWithoutError()
    {
        var alphaPng = Path.Combine(_tempDir, "logo_alpha.png");
        using (var bmp = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul)))
        {
            bmp.Erase(new SKColor(0, 128, 255, 128));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(alphaPng);
            data.SaveTo(fs);
        }

        var cfg = new SiftConfig { ModelsDirectory = Path.Combine(_repoRoot, "models") };
        using var pipeline = new FileClassifierPipeline(cfg);
        var res = pipeline.Classify(alphaPng);

        Assert.Equal(FileDecisionStage.OnnxVision, res.Stage);
    }

    private static void CreateSolidPng(string path, int w, int h, SKColor color)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private static void CreateJpegWithCameraExif(string path, string make, string model)
    {
        using var bmp = new SKBitmap(32, 32);
        bmp.Erase(new SKColor(120, 140, 160));
        using var img = SKImage.FromBitmap(bmp);
        using var jpegData = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        var jpegBytes = jpegData.ToArray();

        // Build minimal little-endian TIFF/EXIF APP1 block with IFD0 Make (0x010F) and Model (0x0110)
        var makeBytes = Encoding.ASCII.GetBytes(make + "\0");
        var modelBytes = Encoding.ASCII.GetBytes(model + "\0");
        using var tiff = new MemoryStream();
        using var bw = new BinaryWriter(tiff);

        bw.Write(Encoding.ASCII.GetBytes("II")); // little-endian
        bw.Write((ushort)42);                    // TIFF magic
        bw.Write((uint)8);                       // offset to IFD0
        bw.Write((ushort)2);                     // 2 entries

        uint dataOffset = 8 + 2 + (2 * 12) + 4;  // header + count + 2 entries + nextIFD(0)
        // Entry 1: Make (0x010F), ASCII (2)
        bw.Write((ushort)0x010F);
        bw.Write((ushort)2);
        bw.Write((uint)makeBytes.Length);
        bw.Write(dataOffset);
        uint modelOffset = dataOffset + (uint)makeBytes.Length;

        // Entry 2: Model (0x0110), ASCII (2)
        bw.Write((ushort)0x0110);
        bw.Write((ushort)2);
        bw.Write((uint)modelBytes.Length);
        bw.Write(modelOffset);

        bw.Write((uint)0); // next IFD offset
        bw.Write(makeBytes);
        bw.Write(modelBytes);

        var tiffBytes = tiff.ToArray();
        var exifHeader = "Exif\0\0"u8.ToArray();
        int payloadLen = 2 + exifHeader.Length + tiffBytes.Length;

        using var outFs = File.Create(path);
        // Write SOI (FF D8), inject APP1 (FF E1), then rest of JPEG
        outFs.Write(jpegBytes, 0, 2);
        outFs.WriteByte(0xFF);
        outFs.WriteByte(0xE1);
        outFs.WriteByte((byte)(payloadLen >> 8));
        outFs.WriteByte((byte)(payloadLen & 0xFF));
        outFs.Write(exifHeader);
        outFs.Write(tiffBytes);
        outFs.Write(jpegBytes, 2, jpegBytes.Length - 2);
    }
}
