namespace Sift.Core.Pipeline;

public enum FileDecisionStage
{
    Ignored,
    DeterministicRule,
    ExifMetadata,
    ArchiveInspection,
    OnnxVision,
    ArchiveOnnxSampling,
    Fallback
}

public sealed record ClassificationResult(
    string SourcePath,
    string RelativeTargetFolder,
    string Category,
    string Reason,
    FileDecisionStage Stage,
    float Confidence,
    double ElapsedMs,
    IReadOnlyDictionary<string, float>? Scores = null);
