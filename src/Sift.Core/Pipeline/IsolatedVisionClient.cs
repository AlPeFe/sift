using System.Diagnostics;
using System.Text.Json;
using Sift.Core.Config;
using Sift.Core.Rules;

namespace Sift.Core.Pipeline;

/// <summary>
/// Technique B: Process-isolated ephemeral vision worker client.
/// The parent watch daemon NEVER loads libonnxruntime.so or libSkiaSharp.so into its address space.
/// When a visual file arrives, this client lazily spawns `sift --vision-worker`, reuses it across the
/// burst over NDJSON stdio, and deterministically closes + reaps it after idle timeout so the OS
/// kernel reclaims 100% of native RAM and shared libraries.
/// </summary>
public sealed class IsolatedVisionClient : IDisposable
{
    private readonly string _executablePath;
    private readonly string? _configPath;
    private readonly string? _modelsDir;
    private readonly int _workerIdleExitSeconds;
    private readonly SemaphoreSlim _rpcLock = new(1, 1);
    private readonly Timer _idleTimer;

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private long _lastUsedTicks = Stopwatch.GetTimestamp();
    private int _inFlight;
    private bool _disposed;

    public IsolatedVisionClient(
        string executablePath,
        string? configPath,
        string? modelsDir,
        int workerIdleExitSeconds)
    {
        _executablePath = executablePath;
        _configPath = configPath;
        _modelsDir = modelsDir;
        _workerIdleExitSeconds = Math.Max(1, workerIdleExitSeconds);
        _idleTimer = new Timer(OnIdleTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public bool IsWorkerRunning => _process is { HasExited: false };

    public int? WorkerPid => _process is { HasExited: false } p ? p.Id : null;

    public async Task<ClassificationResult> ClassifyAsync(
        string filePath,
        DeterministicClassifier.NextAction action,
        SniffedKind sniffedKind,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long t0 = Stopwatch.GetTimestamp();
        string mode = action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling
            ? "manga_archive"
            : "image";
        var stage = action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling
            ? FileDecisionStage.ArchiveOnnxSampling
            : FileDecisionStage.OnnxVision;

        await _rpcLock.WaitAsync(ct);
        Interlocked.Increment(ref _inFlight);
        try
        {
            Volatile.Write(ref _lastUsedTicks, Stopwatch.GetTimestamp());
            for (int attempt = 0; attempt < 2; attempt++)
            {
                EnsureWorkerStarted();

                try
                {
                    var req = new VisionWorkerRequest(filePath, mode, (int)sniffedKind);
                    var line = JsonSerializer.Serialize(req, SiftJournalJsonContext.Default.VisionWorkerRequest);
                    await _stdin!.WriteLineAsync(line.AsMemory(), ct);
                    await _stdin.FlushAsync(ct);

                    // Guard against corrupt images hanging native codecs indefinitely
                    using var reqTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reqTimeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

                    string? respLine;
                    try
                    {
                        respLine = await _stdout!.ReadLineAsync(reqTimeoutCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        CleanupProcess();
                        throw new TimeoutException("Vision worker timed out classifying image (>30s); worker recycled.");
                    }

                    if (respLine is null)
                    {
                        CleanupProcess();
                        continue;
                    }

                    var resp = JsonSerializer.Deserialize(respLine, SiftJournalJsonContext.Default.VisionWorkerResponse);
                    if (resp is null)
                    {
                        CleanupProcess();
                        continue;
                    }

                    double totalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    if (!resp.Ok)
                    {
                        return new ClassificationResult(
                            filePath,
                            resp.RelativeTargetFolder,
                            resp.Category,
                            resp.Error ?? resp.Reason,
                            FileDecisionStage.Fallback,
                            resp.Confidence,
                            totalMs);
                    }

                    return new ClassificationResult(
                        filePath,
                        resp.RelativeTargetFolder,
                        resp.Category,
                        resp.Reason,
                        stage,
                        resp.Confidence,
                        totalMs);
                }
                catch (IOException)
                {
                    CleanupProcess();
                    if (attempt == 1) throw;
                }
            }

            throw new IOException("Vision worker terminated unexpectedly.");
        }
        finally
        {
            Volatile.Write(ref _lastUsedTicks, Stopwatch.GetTimestamp());
            Interlocked.Decrement(ref _inFlight);
            _rpcLock.Release();
        }
    }

    public void StopWorkerNow()
    {
        _rpcLock.Wait();
        try
        {
            CleanupProcess();
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    private void OnIdleTick(object? state)
    {
        if (_disposed || _process is null || Volatile.Read(ref _inFlight) > 0)
            return;

        if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastUsedTicks)).TotalSeconds >= _workerIdleExitSeconds)
        {
            if (_rpcLock.Wait(0))
            {
                try
                {
                    if (Volatile.Read(ref _inFlight) == 0 &&
                        Stopwatch.GetElapsedTime(Volatile.Read(ref _lastUsedTicks)).TotalSeconds >= _workerIdleExitSeconds)
                    {
                        CleanupProcess();
                    }
                }
                finally
                {
                    _rpcLock.Release();
                }
            }
        }
    }

    private void EnsureWorkerStarted()
    {
        if (_process is { HasExited: false } && _stdin is not null && _stdout is not null)
            return;

        CleanupProcess();

        var psi = new ProcessStartInfo
        {
            FileName = _executablePath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--vision-worker");
        if (!string.IsNullOrWhiteSpace(_configPath))
        {
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(_configPath);
        }

        if (!string.IsNullOrWhiteSpace(_modelsDir))
        {
            psi.ArgumentList.Add("--models");
            psi.ArgumentList.Add(_modelsDir);
        }

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to spawn vision worker: {_executablePath}");
        _stdin = _process.StandardInput;
        _stdout = _process.StandardOutput;
        Volatile.Write(ref _lastUsedTicks, Stopwatch.GetTimestamp());
        var checkMs = Math.Clamp(_workerIdleExitSeconds * 250, 250, 2000);
        _idleTimer.Change(checkMs, checkMs);
    }

    private void CleanupProcess()
    {
        _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try { _stdin?.Close(); } catch { /* ignore */ }
        try { _stdin?.Dispose(); } catch { /* ignore */ }
        try { _stdout?.Dispose(); } catch { /* ignore */ }

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    if (!_process.WaitForExit(1500))
                        _process.Kill(entireProcessTree: true);
                }
            }
            catch { /* ignore */ }
            _process.Dispose();
        }

        _stdin = null;
        _stdout = null;
        _process = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleTimer.Dispose();
        CleanupProcess();
        _rpcLock.Dispose();
    }
}
