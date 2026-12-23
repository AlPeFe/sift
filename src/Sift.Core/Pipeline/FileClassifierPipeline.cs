using System.Diagnostics;
using Sift.Core.Config;
using Sift.Core.Rules;
using Sift.Core.Vision;

namespace Sift.Core.Pipeline;

public sealed class FileClassifierPipeline : IDisposable
{
    private readonly SiftConfig _config;
    private readonly DeterministicClassifier _deterministic;
    private readonly LazyOnnxSessionPool? _sessionPool;
    private readonly VisualClassifier? _visual;

    public FileClassifierPipeline(SiftConfig config, string? resolvedModelsDir = null, bool loadVisionInProcess = true)
    {
        _config = config;
        _deterministic = new DeterministicClassifier(config);

        if (config.Vision.Enabled && loadVisionInProcess)
        {
            var modelsDir = resolvedModelsDir ?? ResolveModelsDirectory(config.ModelsDirectory);
            _sessionPool = new LazyOnnxSessionPool(modelsDir, config.Vision);
            _visual = new VisualClassifier(_sessionPool, config);
        }
    }

    public async Task<ClassificationResult> ClassifyAsync(
        string filePath,
        IsolatedVisionClient? isolatedVision,
        CancellationToken ct = default)
    {
        if (isolatedVision is null)
            return Classify(filePath);

        long t0 = Stopwatch.GetTimestamp();
        var det = _deterministic.Evaluate(filePath, 0);
        if (det.Action is DeterministicClassifier.NextAction.Resolved or DeterministicClassifier.NextAction.Ignored)
        {
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return det.Result! with { ElapsedMs = ms };
        }

        try
        {
            return await isolatedVision.ClassifyAsync(filePath, det.Action, det.SniffedKind, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            bool isArchive = det.Action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling;
            return new ClassificationResult(
                filePath,
                isArchive ? _config.Folders.Mangas : _config.Folders.ImagesReview,
                isArchive ? "Manga" : "Review",
                $"Worker fallback ({ex.GetType().Name}: {ex.Message})",
                FileDecisionStage.Fallback,
                0.5f,
                ms);
        }
    }

    public VisualPrediction ClassifyVisualDirect(string filePath, string mode, SniffedKind sniffedKind)
    {
        if (_visual is null)
            throw new InvalidOperationException("In-process vision is not enabled on this pipeline.");

        return mode == "manga_archive"
            ? _visual.ClassifyMangaArchive(filePath, sniffedKind)
            : _visual.ClassifyImageFile(filePath);
    }

    public int LoadedOnnxSessions => _sessionPool?.LoadedSessionCount ?? 0;

    public bool AreVisionModelsAvailable(out List<string> missing)
    {
        if (_sessionPool is null)
        {
            missing = [];
            return false;
        }
        return _sessionPool.AreModelsAvailable(out missing);
    }

    public int UnloadIdleModelsNow() => _sessionPool?.UnloadAllNow() ?? 0;

    public ClassificationResult Classify(string filePath)
    {
        long t0 = Stopwatch.GetTimestamp();

        var det = _deterministic.Evaluate(filePath, 0);
        if (det.Action is DeterministicClassifier.NextAction.Resolved or DeterministicClassifier.NextAction.Ignored)
        {
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return det.Result! with { ElapsedMs = ms };
        }

        if (_visual is null)
        {
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return new ClassificationResult(
                filePath,
                det.Action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling
                    ? _config.Folders.Mangas
                    : _config.Folders.ImagesGeneral,
                det.Action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling ? "Manga" : "Image",
                "Vision disabled",
                FileDecisionStage.DeterministicRule,
                0.8f,
                ms);
        }

        try
        {
            if (det.Action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling)
            {
                var pred = _visual.ClassifyMangaArchive(filePath, det.SniffedKind);
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                return new ClassificationResult(
                    filePath,
                    pred.RelativeTargetFolder,
                    pred.Category,
                    pred.Reason,
                    FileDecisionStage.ArchiveOnnxSampling,
                    pred.Confidence,
                    ms,
                    pred.Scores);
            }
            else
            {
                var pred = _visual.ClassifyImageFile(filePath);
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                return new ClassificationResult(
                    filePath,
                    pred.RelativeTargetFolder,
                    pred.Category,
                    pred.Reason,
                    FileDecisionStage.OnnxVision,
                    pred.Confidence,
                    ms,
                    pred.Scores);
            }
        }
        catch (Exception ex)
        {
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            bool isArchive = det.Action == DeterministicClassifier.NextAction.NeedsMangaArchiveSampling;
            return new ClassificationResult(
                filePath,
                isArchive ? _config.Folders.Mangas : _config.Folders.ImagesReview,
                isArchive ? "Manga" : "Review",
                $"Vision fallback ({ex.GetType().Name}: {ex.Message})",
                FileDecisionStage.Fallback,
                0.5f,
                ms);
        }
    }

    public static string ResolveModelsDirectory(string configuredPath)
    {
        var expanded = SiftConfig.ExpandPath(configuredPath);
        if (Path.IsPathRooted(expanded) && Directory.Exists(expanded))
            return expanded;

        var cwdCandidate = Path.GetFullPath(expanded);
        if (Directory.Exists(cwdCandidate))
            return cwdCandidate;

        var xdgCandidate = SiftConfig.GetDefaultXdgModelsDir();
        if (Directory.Exists(xdgCandidate))
            return xdgCandidate;

        var systemCandidate = "/usr/share/sift/models";
        if (Directory.Exists(systemCandidate))
            return systemCandidate;

        var exeCandidate = Path.Combine(AppContext.BaseDirectory, expanded);
        if (Directory.Exists(exeCandidate))
            return exeCandidate;

        // Walk up to find repo/install root models dir
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var probe = Path.Combine(dir.FullName, expanded);
            if (Directory.Exists(probe))
                return probe;
        }

        return cwdCandidate;
    }

    public void Dispose()
    {
        _sessionPool?.Dispose();
    }
}
