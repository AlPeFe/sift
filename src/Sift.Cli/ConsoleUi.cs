using Sift.Core.Pipeline;

namespace Sift.Cli;

internal static class ConsoleUi
{
    private static readonly bool UseColor = !Console.IsOutputRedirected &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    public static string Dim(string s) => UseColor ? $"\x1b[2m{s}\x1b[0m" : s;
    public static string Bold(string s) => UseColor ? $"\x1b[1m{s}\x1b[0m" : s;
    public static string Cyan(string s) => UseColor ? $"\x1b[36m{s}\x1b[0m" : s;
    public static string Green(string s) => UseColor ? $"\x1b[32m{s}\x1b[0m" : s;
    public static string Yellow(string s) => UseColor ? $"\x1b[33m{s}\x1b[0m" : s;
    public static string Red(string s) => UseColor ? $"\x1b[31m{s}\x1b[0m" : s;
    public static string Magenta(string s) => UseColor ? $"\x1b[35m{s}\x1b[0m" : s;

    public static string FormatStage(FileDecisionStage stage) => stage switch
    {
        FileDecisionStage.DeterministicRule => Green("RULE"),
        FileDecisionStage.ExifMetadata => Cyan("EXIF"),
        FileDecisionStage.ArchiveInspection => Cyan("ARCH"),
        FileDecisionStage.OnnxVision => Magenta("ONNX"),
        FileDecisionStage.ArchiveOnnxSampling => Magenta("CBZ+ONNX"),
        FileDecisionStage.Ignored => Dim("SKIP"),
        _ => Yellow("FALLBACK")
    };

    public static string FormatCategory(string category)
    {
        if (category.Contains("NSFW", StringComparison.OrdinalIgnoreCase))
            return Red(category);
        if (category.Contains("Review", StringComparison.OrdinalIgnoreCase))
            return Yellow(category);
        return Green(category);
    }

    public static void PrintResultRow(ClassificationResult r, string? actionLabel = null)
    {
        var name = Sift.Core.Rules.PathSecurity.SanitizeForTerminal(Path.GetFileName(r.SourcePath));
        if (name.Length > 34) name = name[..31] + "...";
        var reason = Sift.Core.Rules.PathSecurity.SanitizeForTerminal(r.Reason);
        var folder = Sift.Core.Rules.PathSecurity.SanitizeForTerminal(r.RelativeTargetFolder);

        var prefix = actionLabel is null ? "" : $"{actionLabel} ";
        Console.WriteLine(
            $"{prefix}{FormatStage(r.Stage),-18} {name,-34} -> {FormatCategory(r.Category),-26} " +
            $"{Dim($"[{folder}]")} {Dim($"{r.ElapsedMs:F1}ms")} {Dim(reason)}");
    }

    public static void PrintHelp()
    {
        Console.WriteLine(Bold("sift") + " — Ultra-fast .NET 11 local file organizer (Rules + EXIF + Archive Peek + Stripped ONNX)");
        Console.WriteLine();
        Console.WriteLine(Bold("Commands:"));
        Console.WriteLine("  sift scan <dir> [options]          Dry-run classification preview without moving files");
        Console.WriteLine("  sift organize <dir> [options]      Classify and move files (logged for instant undo)");
        Console.WriteLine("  sift watch [dir1 dir2 ...]         Zero-poll multi-folder watcher (or uses config watchTargets)");
        Console.WriteLine("  sift inspect <file> [options]      Full diagnostic breakdown (magic, EXIF, archive, ONNX scores)");
        Console.WriteLine("  sift undo [options]                Revert last (or specified) batch cleanly");
        Console.WriteLine("  sift bench <dir|file> [options]    Benchmark latency, throughput & idle RSS unload");
        Console.WriteLine("  sift init-config [path]            Write default config JSON (default: sift.config.json)");
        Console.WriteLine("  sift install-service [dirs...]     Generate systemd.path (0 MB idle) or persistent user service");
        Console.WriteLine();
        Console.WriteLine(Bold("Options:"));
        Console.WriteLine("  --dest <dir>         Folder where categories are created (default: config destinationRoot, else the source dir)");
        Console.WriteLine("  --config <path>      Path to JSON config file");
        Console.WriteLine("  --models <dir>       Path to stripped ONNX models directory");
        Console.WriteLine("  --journal <path>     Path to transaction journal JSONL");
        Console.WriteLine("  --batch <id>         Specific batch ID for `undo`");
        Console.WriteLine("  --dry-run            Simulate without touching disk");
        Console.WriteLine("  --recursive          Include subdirectories when scanning/organizing");
        Console.WriteLine("  --no-vision          Disable ONNX models (rules + EXIF + archive peek only)");
        Console.WriteLine("  --workers <n>            Parallel workers for organize/scan");
        Console.WriteLine("  --limit <n>              Process only the N most recent files");
        Console.WriteLine("  --runs <n>               Iterations for `bench` (default: 15)");
        Console.WriteLine("  --exit-after-idle <sec>  Auto-exit `watch` after N idle seconds (for 0 MB systemd.path)");
        Console.WriteLine("  --exit-if-empty          Exit `watch` immediately if directory has no pending files");
        Console.WriteLine("  --in-process-vision      Keep ONNX inside `watch` process instead of isolated worker");
        Console.WriteLine("  --zero-idle / --persistent  Choose systemd.path (0 MB idle, default) vs always-on service");
    }
}
