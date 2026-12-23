using Sift.Core.Config;
using Sift.Core.Pipeline;
using Xunit;

namespace Sift.Tests;

public sealed class DestinationTests : IDisposable
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sift-dest-{Guid.NewGuid():N}");

    public DestinationTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public void ResolveDestination_FollowsPrecedenceAndExpandsHome()
    {
        var cfg = new SiftConfig();
        Assert.Equal("/src", cfg.ResolveDestination("/src"));

        cfg.DestinationRoot = "~/Sorted";
        Assert.Equal(Path.Combine(Home, "Sorted"), cfg.ResolveDestination("/src"));
        Assert.Equal("/target", cfg.ResolveDestination("/src", "/target"));
        Assert.Equal("/cli", cfg.ResolveDestination("/src", "/target", "/cli"));
    }

    [Theory]
    [InlineData("Sorted")]
    [InlineData("$HOME/Sorted")]
    public void ResolveDestination_RejectsNonAbsoluteSettings(string value)
    {
        Assert.Throws<SiftConfigException>(() => new SiftConfig { DestinationRoot = value }.ResolveDestination("/src"));
        Assert.Throws<SiftConfigException>(() => new SiftConfig().ResolveDestination("/src", value));
    }

    [Fact]
    public async Task DestinationRoot_ReceivesCategoriesFromEverySource_AndUndoFindsItsJournal()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_tempDir, "a")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_tempDir, "b")).FullName;
        var root = Path.Combine(_tempDir, "sorted"); // does not exist yet
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(Path.Combine(dirA, "game.gba"), [0x01, 0x02], ct);
        await File.WriteAllBytesAsync(Path.Combine(dirB, "paper.pdf"), "%PDF-1.7\n"u8.ToArray(), ct);

        var cfg = new SiftConfig
        {
            DestinationRoot = root,
            WatchTargets = [new() { Source = dirA }, new() { Source = dirB }],
            Watcher = new WatcherSettings { DebounceMs = 40, StabilityChecks = 1, StabilityIntervalMs = 30 }
        };

        using var pipeline = new FileClassifierPipeline(cfg, loadVisionInProcess: false);
        var watcher = new FolderWatcher(pipeline, cfg, new TransactionJournal(cfg.ResolveJournalPath(root)));
        await watcher.RunManyAsync(
            cfg.WatchTargets,
            dryRun: false,
            new FolderWatcherOptions(SweepExistingOnStart: true, ExitIfEmpty: true, ExitAfterIdleSeconds: 1),
            _ => { },
            ct);

        Assert.True(File.Exists(Path.Combine(root, "ROMs", "GBA", "game.gba")));
        Assert.True(File.Exists(Path.Combine(root, cfg.Folders.Documents, "paper.pdf")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dirA));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dirB));

        var undo = new TransactionJournal(cfg.FindJournalForUndo()).UndoBatch(null, dryRun: false);
        Assert.Equal(2, undo.Restored);
        Assert.True(File.Exists(Path.Combine(dirA, "game.gba")));
        Assert.True(File.Exists(Path.Combine(dirB, "paper.pdf")));
    }
}
