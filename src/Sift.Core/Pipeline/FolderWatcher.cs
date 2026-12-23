using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Sift.Core.Config;
using Sift.Core.Rules;

namespace Sift.Core.Pipeline;

public sealed record WatchProcessedEvent(
    ClassificationResult Classification,
    MoveOutcome? MoveOutcome,
    string? Error = null);

public sealed record FolderWatcherOptions(
    bool SweepExistingOnStart = false,
    bool ExitIfEmpty = false,
    int? ExitAfterIdleSeconds = null,
    IsolatedVisionClient? IsolatedVision = null);

/// <summary>
/// Pure event-driven multi-folder watcher using OS kernel notifications (inotify / ReadDirectoryChangesW),
/// bounded Channel backpressure, download-stability confirmation, optional isolated vision worker
/// (Technique B), and optional auto-exit after idle timeout (Technique C for systemd.path 0 MB idle).
/// </summary>
public sealed class FolderWatcher(
    FileClassifierPipeline pipeline,
    SiftConfig config,
    TransactionJournal journal)
{
    public Task RunAsync(
        string watchDir,
        string destinationRoot,
        bool dryRun,
        Action<WatchProcessedEvent> onEvent,
        CancellationToken ct) =>
        RunAsync(watchDir, destinationRoot, dryRun, new FolderWatcherOptions(), onEvent, ct);

    public Task RunAsync(
        string watchDir,
        string destinationRoot,
        bool dryRun,
        FolderWatcherOptions options,
        Action<WatchProcessedEvent> onEvent,
        CancellationToken ct) =>
        RunManyAsync(
            [new WatchTarget { Source = watchDir, Destination = destinationRoot }],
            dryRun,
            options,
            onEvent,
            ct);

    public async Task RunManyAsync(
        IReadOnlyList<WatchTarget> rawTargets,
        bool dryRun,
        FolderWatcherOptions options,
        Action<WatchProcessedEvent> onEvent,
        CancellationToken ct)
    {
        var targets = rawTargets
            .Where(t => !string.IsNullOrWhiteSpace(t.Source))
            .Select(t =>
            {
                var src = Path.GetFullPath(SiftConfig.ExpandPath(t.Source));
                var dst = Path.GetFullPath(SiftConfig.ExpandPath(
                    !string.IsNullOrWhiteSpace(t.Destination) ? t.Destination :
                    !string.IsNullOrWhiteSpace(config.DestinationRoot) ? config.DestinationRoot :
                    src));
                return (Source: src, Destination: dst);
            })
            .Where(t => Directory.Exists(t.Source))
            .DistinctBy(t => t.Source, StringComparer.Ordinal)
            .ToList();

        if (targets.Count == 0)
            return;

        var batchId = $"watch-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";

        // Fast anti-loop check for systemd.path: if --exit-if-empty and zero candidate files across all targets, exit in ~2 ms!
        List<(string FilePath, string Destination)>? initialCandidates = null;
        if (options.SweepExistingOnStart || options.ExitIfEmpty)
        {
            initialCandidates = [];
            foreach (var (src, dst) in targets)
            {
                foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.TopDirectoryOnly))
                {
                    if (IsCandidateFileName(file) && PathSecurity.IsRegularFile(file))
                        initialCandidates.Add((file, dst));
                }
            }

            if (options.ExitIfEmpty && initialCandidates.Count == 0)
                return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;

        var channel = Channel.CreateBounded<(string FilePath, string Destination)>(new BoundedChannelOptions(2048)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        var pending = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        long lastActivityTicks = Stopwatch.GetTimestamp();
        int inFlight = 0;

        void TouchActivity() => Volatile.Write(ref lastActivityTicks, Stopwatch.GetTimestamp());

        void EnqueueIfCandidate(string fullPath, string expectedParent, string destination)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return;
            if (!IsCandidateFileName(fullPath)) return;

            var parent = Path.GetDirectoryName(Path.GetFullPath(fullPath));
            if (!string.Equals(parent, expectedParent, StringComparison.Ordinal))
                return;

            if (!PathSecurity.IsRegularFile(fullPath))
                return;

            TouchActivity();
            if (pending.TryAdd(fullPath, 0))
            {
                if (!channel.Writer.TryWrite((fullPath, destination)))
                {
                    pending.TryRemove(fullPath, out _);
                }
            }
        }

        var watchers = new List<FileSystemWatcher>(targets.Count);
        foreach (var (src, dst) in targets)
        {
            var fsw = new FileSystemWatcher(src)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite | NotifyFilters.Size
            };

            string capturedSrc = src;
            string capturedDst = dst;
            fsw.Created += (_, e) => EnqueueIfCandidate(e.FullPath, capturedSrc, capturedDst);
            fsw.Renamed += (_, e) => EnqueueIfCandidate(e.FullPath, capturedSrc, capturedDst);
            fsw.Changed += (_, e) => EnqueueIfCandidate(e.FullPath, capturedSrc, capturedDst);
            fsw.EnableRaisingEvents = true;
            watchers.Add(fsw);
        }

        if (initialCandidates is { Count: > 0 })
        {
            foreach (var (filePath, dst) in initialCandidates)
            {
                var parent = Path.GetDirectoryName(filePath) ?? "";
                EnqueueIfCandidate(filePath, parent, dst);
            }
        }

        // Technique C: Auto-exit monitor for systemd.path zero-RAM idle mode
        Task? idleMonitorTask = null;
        if (options.ExitAfterIdleSeconds is int idleSecs and > 0)
        {
            idleMonitorTask = Task.Run(async () =>
            {
                int pollMs = Math.Clamp(idleSecs * 200, 100, 1000);
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, token);
                    if (Volatile.Read(ref inFlight) == 0 && pending.IsEmpty)
                    {
                        var idleElapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref lastActivityTicks));
                        if (idleElapsed.TotalSeconds >= idleSecs)
                        {
                            linkedCts.Cancel();
                            return;
                        }
                    }
                }
            }, token);
        }

        int workers = Math.Clamp(config.Watcher.MaxConcurrency, 1, 4);
        var workerTasks = new Task[workers];

        for (int i = 0; i < workers; i++)
        {
            workerTasks[i] = Task.Run(async () =>
            {
                await foreach (var (path, destination) in channel.Reader.ReadAllAsync(token))
                {
                    Interlocked.Increment(ref inFlight);
                    TouchActivity();
                    try
                    {
                        if (!await WaitUntilFileStableAsync(path, token))
                            continue;

                        var result = await pipeline.ClassifyAsync(path, options.IsolatedVision, token);
                        if (result.Stage == FileDecisionStage.Ignored)
                            continue;

                        var move = FileMover.Move(path, destination, result.RelativeTargetFolder, dryRun);
                        if (!dryRun && move.Moved)
                        {
                            journal.Append(new JournalEntry(
                                batchId,
                                DateTimeOffset.UtcNow,
                                move.SourcePath,
                                move.DestinationPath,
                                result.Category,
                                result.Reason,
                                result.Confidence));
                        }

                        onEvent(new WatchProcessedEvent(result, move));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        onEvent(new WatchProcessedEvent(
                            new ClassificationResult(path, "", "Error", ex.Message, FileDecisionStage.Fallback, 0, 0),
                            null,
                            ex.Message));
                    }
                    finally
                    {
                        pending.TryRemove(path, out _);
                        TouchActivity();
                        Interlocked.Decrement(ref inFlight);
                    }
                }
            }, token);
        }

        try
        {
            await Task.WhenAll(workerTasks);
        }
        catch (OperationCanceledException)
        {
            // Graceful Ctrl+C or --exit-after-idle shutdown
        }
        finally
        {
            foreach (var fsw in watchers)
            {
                fsw.EnableRaisingEvents = false;
                fsw.Dispose();
            }
            channel.Writer.TryComplete();
            if (idleMonitorTask is not null)
            {
                try { await idleMonitorTask; } catch (OperationCanceledException) { }
            }
        }
    }

    private bool IsCandidateFileName(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(name) || name.StartsWith('.'))
            return false;

        var ext = Path.GetExtension(name);
        return !config.Rules.IgnoreExtensions.Any(ig => ext.Equals(ig, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> WaitUntilFileStableAsync(string path, CancellationToken ct)
    {
        if (config.Watcher.DebounceMs > 0)
            await Task.Delay(config.Watcher.DebounceMs, ct);

        long prevSize = -1;
        int stableCount = 0;

        for (int attempt = 0; attempt < 20; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (!PathSecurity.IsRegularFile(path))
                return false;

            long size;
            try
            {
                var info = new FileInfo(path);
                size = info.Length;
                using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch
            {
                stableCount = 0;
                await Task.Delay(config.Watcher.StabilityIntervalMs, ct);
                continue;
            }

            if (size == prevSize && size >= 0)
            {
                stableCount++;
                if (stableCount >= Math.Max(1, config.Watcher.StabilityChecks))
                    return true;
            }
            else
            {
                prevSize = size;
                stableCount = 0;
            }

            await Task.Delay(config.Watcher.StabilityIntervalMs, ct);
        }

        return File.Exists(path);
    }
}
