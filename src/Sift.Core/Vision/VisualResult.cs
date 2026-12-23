namespace Sift.Core.Vision;

public sealed record VisualPrediction(
    string RelativeTargetFolder,
    string Category,
    string Reason,
    float Confidence,
    float NsfwScore,
    bool IsAnime,
    bool IsComic,
    IReadOnlyDictionary<string, float> Scores);
