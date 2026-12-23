using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sift.Core.Config;

public sealed class WatchTarget
{
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
}

public sealed class SiftConfig
{
    public string DestinationRoot { get; set; } = "";
    public string ModelsDirectory { get; set; } = "models";
    public string JournalPath { get; set; } = ".sift-journal.jsonl";
    public List<WatchTarget> WatchTargets { get; set; } = [];
    public FolderMap Folders { get; set; } = new();
    public RuleSettings Rules { get; set; } = new();
    public VisionSettings Vision { get; set; } = new();
    public WatcherSettings Watcher { get; set; } = new();

    public static string ExpandPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return Environment.ExpandEnvironmentVariables(path);
    }

    public static string GetDefaultXdgConfigPath()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "sift", "config.json");
    }

    public static string GetDefaultXdgModelsDir()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(baseDir, "sift", "models");
    }

    public static string? ResolveConfigPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var expanded = ExpandPath(explicitPath);
            return File.Exists(expanded) ? Path.GetFullPath(expanded) : null;
        }

        var local = Path.GetFullPath("sift.config.json");
        if (File.Exists(local)) return local;

        var xdg = GetDefaultXdgConfigPath();
        if (File.Exists(xdg)) return xdg;

        return null;
    }

    public static SiftConfig LoadOrDefault(string? configPath)
    {
        var resolved = ResolveConfigPath(configPath);
        if (resolved is null)
            return new SiftConfig();

        using var stream = File.OpenRead(resolved);
        return JsonSerializer.Deserialize(stream, SiftJsonContext.Default.SiftConfig) ?? new SiftConfig();
    }

    public void Save(string configPath)
    {
        var full = Path.GetFullPath(ExpandPath(configPath));
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(this, SiftJsonContext.Default.SiftConfig);
        File.WriteAllText(full, json + Environment.NewLine);
        Sift.Core.Rules.PathSecurity.SetOwnerOnlyFilePermissions(full);
    }
}

public sealed class FolderMap
{
    public string CameraPhotos { get; set; } = "Fotos-Camara";
    public string Screenshots { get; set; } = "Capturas";
    public string Roms { get; set; } = "ROMs";
    public string Mangas { get; set; } = "Mangas";
    public string MangasNsfw { get; set; } = "Mangas/NSFW";
    public string MangaPages { get; set; } = "Mangas/Paginas";
    public string MangaPagesNsfw { get; set; } = "Mangas/Paginas/NSFW";
    public string ImagesGeneral { get; set; } = "Imagenes/General";
    public string ImagesAnime { get; set; } = "Imagenes/Anime";
    public string ImagesGraphicsUi { get; set; } = "Imagenes/Graficos-UI";
    public string ImagesNsfwReal { get; set; } = "Imagenes/NSFW/Real";
    public string ImagesNsfwAnime { get; set; } = "Imagenes/NSFW/Anime";
    public string ImagesReview { get; set; } = "Imagenes/Revisar";
    public string Videos { get; set; } = "Videos";
    public string Audio { get; set; } = "Audio";
    public string Documents { get; set; } = "Documentos";
    public string Archives { get; set; } = "Comprimidos";
    public string Installers { get; set; } = "Instaladores";
    public string AiModels { get; set; } = "Modelos-IA";
    public string Torrents { get; set; } = "Torrents";
    public string Other { get; set; } = "Otros";
}

public sealed class RuleSettings
{
    public List<string> CameraModelAllowlist { get; set; } = [];
    public bool GroupRomsByConsole { get; set; } = true;
    public bool GroupCameraByYearMonth { get; set; } = false;
    public bool CheckNsfwOnCameraPhotos { get; set; } = false;
    public bool CheckNsfwOnScreenshots { get; set; } = false;
    public bool InspectArchives { get; set; } = true;
    public int SampleMangaArchivePages { get; set; } = 3;
    public List<string> IgnoreExtensions { get; set; } =
    [
        ".part", ".crdownload", ".tmp", ".temp", ".download", ".opdownload", ".!qb", ".aria2"
    ];
}

public sealed class VisionSettings
{
    public bool Enabled { get; set; } = true;
    public float AnimeThreshold { get; set; } = 0.55f;
    public float RealNsfwThreshold { get; set; } = 0.78f;
    public float RealReviewThreshold { get; set; } = 0.45f;
    public float AnimeR18Threshold { get; set; } = 0.58f;
    public float AnimeEcchiAsNsfwR15Threshold { get; set; } = 0.55f;
    public float AnimeR15ReviewThreshold { get; set; } = 0.35f;
    public float AnimeEnsembleMarqoWeight { get; set; } = 0.45f;
    public float ComicThreshold { get; set; } = 0.55f;
    public float NotPaintingThreshold { get; set; } = 0.72f;
    public int IntraOpThreads { get; set; } = 2;
    public int IdleUnloadSeconds { get; set; } = 45;
    public bool VerifyModelChecksums { get; set; } = true;
}

public sealed class WatcherSettings
{
    public int DebounceMs { get; set; } = 600;
    public int StabilityChecks { get; set; } = 2;
    public int StabilityIntervalMs { get; set; } = 350;
    public int MaxConcurrency { get; set; } = 2;
}

public sealed record JournalEntry(
    string BatchId,
    DateTimeOffset TimestampUtc,
    string SourcePath,
    string DestinationPath,
    string Category,
    string Reason,
    float Confidence);

public sealed record VisionWorkerRequest(
    string FilePath,
    string Mode,
    int SniffedKind);

public sealed record VisionWorkerResponse(
    bool Ok,
    string RelativeTargetFolder,
    string Category,
    string Reason,
    float Confidence,
    double ElapsedMs,
    string? Error = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SiftConfig))]
public partial class SiftJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false)]
[JsonSerializable(typeof(JournalEntry))]
[JsonSerializable(typeof(VisionWorkerRequest))]
[JsonSerializable(typeof(VisionWorkerResponse))]
public partial class SiftJournalJsonContext : JsonSerializerContext;
