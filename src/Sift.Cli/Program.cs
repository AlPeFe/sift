using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Sift.Cli;
using Sift.Core.Config;
using Sift.Core.Pipeline;
using Sift.Core.Rules;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    ConsoleUi.PrintHelp();
    return 0;
}

var command = args[0].ToLowerInvariant();
var positional = new List<string>();
var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

for (int i = 1; i < args.Length; i++)
{
    var a = args[i];
    if (a.StartsWith("--", StringComparison.Ordinal))
    {
        if (a is "--dry-run" or "--recursive" or "--no-vision" or "--exit-if-empty" or "--in-process-vision" or "--zero-idle" or "--persistent")
        {
            flags.Add(a);
        }
        else if (i + 1 < args.Length)
        {
            options[a] = args[++i];
        }
    }
    else
    {
        positional.Add(a);
    }
}

string? GetOpt(string key) => options.TryGetValue(key, out var val) ? val : null;
bool HasFlag(string key) => flags.Contains(key);

if (command == "init-config")
{
    var outPath = positional.Count > 0 ? positional[0] : "sift.config.json";
    new SiftConfig().Save(outPath);
    Console.WriteLine($"{ConsoleUi.Green("Wrote config:")} {Path.GetFullPath(outPath)}");
    return 0;
}

var resolvedConfigPath = SiftConfig.ResolveConfigPath(GetOpt("--config"));
var config = SiftConfig.LoadOrDefault(resolvedConfigPath);
if (HasFlag("--no-vision")) config.Vision.Enabled = false;
if (GetOpt("--models") is string mDir) config.ModelsDirectory = mDir;
if (GetOpt("--journal") is string jPath) config.JournalPath = jPath;

switch (command)
{
    case "--vision-worker":
        return await RunVisionWorkerAsync(config, GetOpt("--idle-exit"));
    case "inspect":
        return RunInspect(positional, config);
    case "scan":
        return RunOrganize(positional, config, dryRun: true, HasFlag("--recursive"), GetOpt("--dest"), GetOpt("--workers"), GetOpt("--limit"));
    case "organize":
        return RunOrganize(positional, config, dryRun: HasFlag("--dry-run"), HasFlag("--recursive"), GetOpt("--dest"), GetOpt("--workers"), GetOpt("--limit"));
    case "watch":
        return await RunWatchAsync(
            positional,
            config,
            resolvedConfigPath,
            dryRun: HasFlag("--dry-run"),
            GetOpt("--dest"),
            GetOpt("--exit-after-idle"),
            exitIfEmpty: HasFlag("--exit-if-empty"),
            inProcessVision: HasFlag("--in-process-vision"));
    case "undo":
        return RunUndo(config, GetOpt("--batch"), HasFlag("--dry-run"));
    case "bench":
        return RunBench(positional, config, GetOpt("--runs"));
    case "install-service":
        return RunInstallService(positional, config, resolvedConfigPath, GetOpt("--dest"), zeroIdle: !HasFlag("--persistent"), GetOpt("--exit-after-idle"));
    default:
        Console.Error.WriteLine($"{ConsoleUi.Red("Unknown command:")} {command}");
        ConsoleUi.PrintHelp();
        return 1;
}

static int RunInspect(List<string> positional, SiftConfig config)
{
    if (positional.Count == 0 || !PathSecurity.IsRegularFile(positional[0]))
    {
        Console.Error.WriteLine(ConsoleUi.Red("Usage: sift inspect <regular-file>"));
        return 1;
    }

    var file = Path.GetFullPath(positional[0]);
    var sniffed = MagicSniffer.SniffFile(file);
    var exif = ExifInspector.Inspect(file, config.Rules.CameraModelAllowlist);

    using var pipeline = new FileClassifierPipeline(config);
    var result = pipeline.Classify(file);

    Console.WriteLine(ConsoleUi.Bold($"File: {file}"));
    Console.WriteLine($"  Magic sniff : {sniffed}");
    Console.WriteLine($"  EXIF camera : {exif.IsCameraPhoto} ({exif.CameraModel ?? "none"}) | Screenshot: {exif.IsScreenshot}");
    Console.WriteLine($"  Stage       : {ConsoleUi.FormatStage(result.Stage)}");
    Console.WriteLine($"  Category    : {ConsoleUi.FormatCategory(result.Category)}");
    Console.WriteLine($"  Target      : {result.RelativeTargetFolder}");
    Console.WriteLine($"  Confidence  : {result.Confidence:P1}");
    Console.WriteLine($"  Reason      : {result.Reason}");
    Console.WriteLine($"  Elapsed     : {result.ElapsedMs:F2} ms");

    if (result.Scores is { Count: > 0 })
    {
        Console.WriteLine("  ONNX Scores :");
        foreach (var kvp in result.Scores.OrderByDescending(k => k.Value))
        {
            Console.WriteLine($"    {kvp.Key,-18} {kvp.Value:F4}");
        }
    }

    return 0;
}

static int RunOrganize(List<string> positional, SiftConfig config, bool dryRun, bool recursive, string? destOverride, string? workersOpt, string? limitOpt)
{
    if (positional.Count == 0 || !Directory.Exists(positional[0]))
    {
        Console.Error.WriteLine(ConsoleUi.Red("Usage: sift organize|scan <directory> [--dest <dir>] [--dry-run] [--limit <n>]"));
        return 1;
    }

    var sourceDir = Path.GetFullPath(positional[0]);
    var destRoot = Path.GetFullPath(
        !string.IsNullOrWhiteSpace(destOverride) ? destOverride :
        !string.IsNullOrWhiteSpace(config.DestinationRoot) ? config.DestinationRoot :
        sourceDir);

    int workers = int.TryParse(workersOpt, out var w)
        ? Math.Clamp(w, 1, Environment.ProcessorCount)
        : Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
    int? limit = int.TryParse(limitOpt, out var lim) && lim > 0 ? lim : null;
    var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

    var query = Directory.EnumerateFiles(sourceDir, "*", searchOption)
        .Where(f => !Path.GetFileName(f).StartsWith('.') && PathSecurity.IsRegularFile(f));

    // When --recursive runs with sourceDir == destRoot, exclude Sift's own managed output folders
    if (recursive && string.Equals(sourceDir, destRoot, StringComparison.Ordinal))
    {
        var managedRoots = GetManagedTopLevelFolders(config.Folders)
            .Select(folder => Path.GetFullPath(Path.Combine(destRoot, folder)) + Path.DirectorySeparatorChar)
            .ToArray();
        query = query.Where(f =>
        {
            var full = Path.GetFullPath(f);
            return !managedRoots.Any(prefix => full.StartsWith(prefix, StringComparison.Ordinal));
        });
    }

    var files = limit is int maxFiles
        ? query.OrderByDescending(f => File.GetLastWriteTimeUtc(f)).Take(maxFiles).ToList()
        : query.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    if (files.Count == 0)
    {
        Console.WriteLine(ConsoleUi.Dim("No files found to process."));
        return 0;
    }

    using var pipeline = new FileClassifierPipeline(config);
    if (config.Vision.Enabled && !pipeline.AreVisionModelsAvailable(out var missing))
    {
        Console.WriteLine(ConsoleUi.Yellow($"[warn] Missing stripped ONNX models ({missing.Count}). Run `uv run tools/strip_models.py` first."));
    }

    var journalPath = Path.IsPathRooted(config.JournalPath)
        ? config.JournalPath
        : Path.Combine(destRoot, config.JournalPath);
    var journal = new TransactionJournal(journalPath);
    var batchId = $"batch-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";

    var sw = Stopwatch.StartNew();
    var results = new ConcurrentBag<(ClassificationResult Res, MoveOutcome? Move)>();

    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = workers }, file =>
    {
        var res = pipeline.Classify(file);
        if (res.Stage == FileDecisionStage.Ignored)
        {
            results.Add((res, null));
            return;
        }

        var move = FileMover.Move(file, destRoot, res.RelativeTargetFolder, dryRun);
        if (!dryRun && move.Moved)
        {
            journal.Append(new JournalEntry(
                batchId,
                DateTimeOffset.UtcNow,
                move.SourcePath,
                move.DestinationPath,
                res.Category,
                res.Reason,
                res.Confidence));
        }

        results.Add((res, move));
    });

    sw.Stop();

    var ordered = results.OrderBy(x => x.Res.SourcePath, StringComparer.OrdinalIgnoreCase).ToList();
    int movedCount = 0;
    int skippedCount = 0;
    var categoryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    foreach (var (res, move) in ordered)
    {
        categoryCounts[res.Category] = categoryCounts.GetValueOrDefault(res.Category) + 1;
        if (res.Stage == FileDecisionStage.Ignored || move is not { Moved: true })
        {
            skippedCount++;
            ConsoleUi.PrintResultRow(res, ConsoleUi.Dim(dryRun ? "[DRY-SKIP]" : "[SKIP]"));
        }
        else
        {
            movedCount++;
            ConsoleUi.PrintResultRow(res, dryRun ? ConsoleUi.Cyan("[DRY]") : ConsoleUi.Green("[MOVED]"));
        }
    }

    Console.WriteLine();
    Console.WriteLine(ConsoleUi.Bold($"Done in {sw.Elapsed.TotalMilliseconds:F1} ms") +
        $" | Files: {files.Count} | {(dryRun ? "Would move" : "Moved")}: {movedCount} | Skipped: {skippedCount} | ONNX sessions loaded: {pipeline.LoadedOnnxSessions}");

    if (!dryRun && movedCount > 0)
        Console.WriteLine(ConsoleUi.Dim($"Journal batch: {batchId} (undo with: sift undo --journal \"{journalPath}\")"));

    Console.WriteLine("Breakdown: " + string.Join(", ", categoryCounts.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}")));
    return 0;
}

static async Task<int> RunVisionWorkerAsync(SiftConfig config, string? idleExitOpt)
{
    // Parent manages idle timeout cleanly by closing stdin and reaping the child process.
    // Worker runs until stdin EOF so it never blocks on uncancelable fd-0 reads.
    _ = idleExitOpt;
    config.Vision.IdleUnloadSeconds = 0;
    using var pipeline = new FileClassifierPipeline(config);

    string? line;
    while ((line = await Console.In.ReadLineAsync()) is not null)
    {
        if (string.IsNullOrWhiteSpace(line))
            continue;

        long t0 = Stopwatch.GetTimestamp();
        VisionWorkerResponse resp;
        try
        {
            var req = JsonSerializer.Deserialize(line, SiftJournalJsonContext.Default.VisionWorkerRequest);
            if (req is null)
                continue;

            if (!PathSecurity.IsRegularFile(req.FilePath))
                throw new InvalidOperationException("Rejected non-regular file or symlink in vision worker.");

            var pred = pipeline.ClassifyVisualDirect(req.FilePath, req.Mode, (SniffedKind)req.SniffedKind);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            resp = new VisionWorkerResponse(true, pred.RelativeTargetFolder, pred.Category, pred.Reason, pred.Confidence, ms);
        }
        catch (Exception ex)
        {
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            resp = new VisionWorkerResponse(false, config.Folders.ImagesReview, "Review", ex.Message, 0.5f, ms, ex.Message);
        }

        var outJson = JsonSerializer.Serialize(resp, SiftJournalJsonContext.Default.VisionWorkerResponse);
        await Console.Out.WriteLineAsync(outJson);
        await Console.Out.FlushAsync();
    }

    return 0;
}

static List<WatchTarget> ResolveWatchTargets(List<string> positional, SiftConfig config, string? destOverride)
{
    var targets = new List<WatchTarget>();
    if (positional.Count > 0)
    {
        foreach (var raw in positional)
        {
            var src = Path.GetFullPath(SiftConfig.ExpandPath(raw));
            if (!Directory.Exists(src)) continue;
            var dst = Path.GetFullPath(SiftConfig.ExpandPath(
                !string.IsNullOrWhiteSpace(destOverride) ? destOverride :
                !string.IsNullOrWhiteSpace(config.DestinationRoot) ? config.DestinationRoot :
                src));
            targets.Add(new WatchTarget { Source = src, Destination = dst });
        }
        return targets;
    }

    foreach (var t in config.WatchTargets)
    {
        if (string.IsNullOrWhiteSpace(t.Source)) continue;
        var src = Path.GetFullPath(SiftConfig.ExpandPath(t.Source));
        if (!Directory.Exists(src)) continue;
        var dst = Path.GetFullPath(SiftConfig.ExpandPath(
            !string.IsNullOrWhiteSpace(destOverride) ? destOverride :
            !string.IsNullOrWhiteSpace(t.Destination) ? t.Destination :
            !string.IsNullOrWhiteSpace(config.DestinationRoot) ? config.DestinationRoot :
            src));
        targets.Add(new WatchTarget { Source = src, Destination = dst });
    }
    return targets;
}

static async Task<int> RunWatchAsync(
    List<string> positional,
    SiftConfig config,
    string? configPath,
    bool dryRun,
    string? destOverride,
    string? exitAfterIdleOpt,
    bool exitIfEmpty,
    bool inProcessVision)
{
    var targets = ResolveWatchTargets(positional, config, destOverride);
    if (targets.Count == 0)
    {
        Console.Error.WriteLine(ConsoleUi.Red("Usage: sift watch [dir1 dir2 ...] [--dest <dir>] [--config <path>] [--exit-after-idle <sec>]"));
        Console.Error.WriteLine(ConsoleUi.Dim("Tip: configure `watchTargets` in config.json to run `sift watch` with no directory arguments."));
        return 1;
    }

    int? exitAfterIdle = int.TryParse(exitAfterIdleOpt, out var idleSec) && idleSec > 0 ? idleSec : null;

    // Technique B: Use isolated ephemeral --vision-worker by default when running our native executable
    string? selfExe = Environment.ProcessPath;
    bool canIsolate = !inProcessVision &&
                      config.Vision.Enabled &&
                      !string.IsNullOrWhiteSpace(selfExe) &&
                      !Path.GetFileNameWithoutExtension(selfExe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    using var isolatedVision = canIsolate
        ? new IsolatedVisionClient(
            selfExe!,
            string.IsNullOrWhiteSpace(configPath) ? null : Path.GetFullPath(configPath),
            FileClassifierPipeline.ResolveModelsDirectory(config.ModelsDirectory),
            workerIdleExitSeconds: Math.Clamp(config.Vision.IdleUnloadSeconds, 5, 120))
        : null;

    // When isolated, parent NEVER touches OnnxRuntime or SkiaSharp!
    using var pipeline = new FileClassifierPipeline(config, loadVisionInProcess: !canIsolate);
    var journalPath = Path.IsPathRooted(SiftConfig.ExpandPath(config.JournalPath))
        ? SiftConfig.ExpandPath(config.JournalPath)
        : Path.Combine(targets[0].Destination, config.JournalPath);
    var journal = new TransactionJournal(journalPath);
    var watcher = new FolderWatcher(pipeline, config, journal);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    var rssMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
    var modeDesc = canIsolate ? "isolated worker (parent 0 ONNX/Skia)" : "in-process lazy ONNX";
    var exitDesc = exitAfterIdle is int ex ? $" | Auto-exit idle: {ex}s" : "";
    Console.WriteLine(ConsoleUi.Bold("sift watch") + $" | Watching {targets.Count} folder(s):");
    foreach (var t in targets)
        Console.WriteLine($"  • {t.Source} -> {t.Destination}");
    Console.WriteLine(ConsoleUi.Dim($"Mode: {modeDesc} | Worker idle exit: {config.Vision.IdleUnloadSeconds}s{exitDesc} | Startup RSS: {rssMb:F1} MB"));

    var watchOpts = new FolderWatcherOptions(
        SweepExistingOnStart: exitAfterIdle.HasValue || exitIfEmpty,
        ExitIfEmpty: exitIfEmpty,
        ExitAfterIdleSeconds: exitAfterIdle,
        IsolatedVision: isolatedVision);

    await watcher.RunManyAsync(targets, dryRun, watchOpts, ev =>
    {
        if (ev.Error is not null)
        {
            Console.Error.WriteLine($"{ConsoleUi.Red("[ERR]")} {ev.Classification.SourcePath}: {ev.Error}");
            return;
        }
        var tag = dryRun ? ConsoleUi.Cyan("[DRY]") : ConsoleUi.Green("[MOVED]");
        ConsoleUi.PrintResultRow(ev.Classification, tag);
    }, cts.Token);

    Console.WriteLine(ConsoleUi.Dim("Watcher stopped cleanly."));
    return 0;
}

static int RunUndo(SiftConfig config, string? batchId, bool dryRun)
{
    var expandedJournal = SiftConfig.ExpandPath(config.JournalPath);
    if (!Path.IsPathRooted(expandedJournal) && !File.Exists(expandedJournal) && config.WatchTargets.Count > 0)
    {
        var firstDest = SiftConfig.ExpandPath(
            !string.IsNullOrWhiteSpace(config.WatchTargets[0].Destination)
                ? config.WatchTargets[0].Destination
                : config.WatchTargets[0].Source);
        var candidate = Path.Combine(firstDest, expandedJournal);
        if (File.Exists(candidate))
            expandedJournal = candidate;
    }

    var journal = new TransactionJournal(expandedJournal);
    var summary = journal.UndoBatch(batchId, dryRun);

    Console.WriteLine($"{ConsoleUi.Bold("Undo")} batch {PathSecurity.SanitizeForTerminal(summary.BatchId)}: {(dryRun ? "would restore" : "restored")} {summary.Restored}, skipped {summary.Skipped}");
    foreach (var warn in summary.Warnings)
        Console.WriteLine(ConsoleUi.Yellow("  ! " + PathSecurity.SanitizeForTerminal(warn)));

    return 0;
}

static IEnumerable<string> GetManagedTopLevelFolders(FolderMap f)
{
    string[] raw =
    [
        f.CameraPhotos, f.Screenshots, f.Roms, f.Mangas, f.MangasNsfw, f.MangaPages, f.MangaPagesNsfw,
        f.ImagesGeneral, f.ImagesAnime, f.ImagesGraphicsUi, f.ImagesNsfwReal, f.ImagesNsfwAnime,
        f.ImagesReview, f.Videos, f.Audio, f.Documents, f.Archives, f.Installers, f.AiModels, f.Torrents, f.Other
    ];

    return raw
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(s => s.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)[0])
        .Distinct(StringComparer.Ordinal);
}

static int RunBench(List<string> positional, SiftConfig config, string? runsOpt)
{
    if (positional.Count == 0)
    {
        Console.Error.WriteLine(ConsoleUi.Red("Usage: sift bench <file-or-directory> [--runs 15]"));
        return 1;
    }

    int runs = int.TryParse(runsOpt, out var n) ? Math.Clamp(n, 1, 500) : 15;
    var target = Path.GetFullPath(positional[0]);
    var files = PathSecurity.IsRegularFile(target)
        ? [target]
        : Directory.Exists(target)
            ? Directory.EnumerateFiles(target, "*", SearchOption.TopDirectoryOnly).Where(PathSecurity.IsRegularFile).ToList()
            : [];

    if (files.Count == 0)
    {
        Console.Error.WriteLine(ConsoleUi.Red($"No files found at {target}"));
        return 1;
    }

    static double GetRssMb() => Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);

    using var pipeline = new FileClassifierPipeline(config);
    double idleStartRss = GetRssMb();

    // Warmup pass
    foreach (var f in files) pipeline.Classify(f);
    double activeRss = GetRssMb();
    int loadedCount = pipeline.LoadedOnnxSessions;

    var times = new List<double>(runs * files.Count);
    var totalSw = Stopwatch.StartNew();
    for (int r = 0; r < runs; r++)
    {
        foreach (var f in files)
        {
            var res = pipeline.Classify(f);
            times.Add(res.ElapsedMs);
        }
    }
    totalSw.Stop();

    times.Sort();
    double p50 = times[times.Count / 2];
    double p95 = times[(int)Math.Min(times.Count - 1, Math.Ceiling(times.Count * 0.95) - 1)];
    double throughput = times.Count / totalSw.Elapsed.TotalSeconds;

    int unloaded = pipeline.UnloadIdleModelsNow();
    double postUnloadRss = GetRssMb();

    Console.WriteLine(ConsoleUi.Bold("Sift Benchmark Report (.NET 11 + Stripped ONNX)"));
    Console.WriteLine($"  Files x Runs      : {files.Count} x {runs} ({times.Count} classifications)");
    Console.WriteLine($"  Latency p50 / p95 : {ConsoleUi.Green($"{p50:F2} ms")} / {p95:F2} ms");
    Console.WriteLine($"  Throughput        : {ConsoleUi.Cyan($"{throughput:F1} files/sec")}");
    Console.WriteLine($"  Startup Idle RSS  : {idleStartRss:F1} MB (0 ONNX sessions)");
    Console.WriteLine($"  Active RSS        : {activeRss:F1} MB ({loadedCount} ONNX sessions loaded)");
    Console.WriteLine($"  Post-Unload RSS   : {ConsoleUi.Green($"{postUnloadRss:F1} MB")} ({unloaded} sessions unloaded -> {pipeline.LoadedOnnxSessions} loaded)");
    return 0;
}

static int RunInstallService(List<string> positional, SiftConfig config, string? configPath, string? destOverride, bool zeroIdle, string? exitAfterIdleOpt)
{
    if (!OperatingSystem.IsLinux())
    {
        Console.Error.WriteLine(ConsoleUi.Red("install-service currently supports Linux systemd --user."));
        return 1;
    }

    var targets = ResolveWatchTargets(positional, config, destOverride);
    if (targets.Count == 0)
    {
        Console.Error.WriteLine(ConsoleUi.Red("Usage: sift install-service [dir1 dir2 ...] [--dest <dir>] [--config <path>] [--zero-idle|--persistent] [--exit-after-idle 30]"));
        return 1;
    }

    var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "sift");
    var safeExeArg = PathSecurity.EscapeSystemdExecArg(exePath);
    var safeWorkDir = PathSecurity.EscapeSystemdValue(AppContext.BaseDirectory);
    var cfgArg = !string.IsNullOrWhiteSpace(configPath)
        ? $" --config {PathSecurity.EscapeSystemdExecArg(Path.GetFullPath(configPath))}"
        : "";
    var cliDirArgs = positional.Count > 0
        ? " " + string.Join(' ', targets.Select(t => PathSecurity.EscapeSystemdExecArg(t.Source))) +
          (!string.IsNullOrWhiteSpace(destOverride)
              ? $" --dest {PathSecurity.EscapeSystemdExecArg(Path.GetFullPath(SiftConfig.ExpandPath(destOverride)))}"
              : "")
        : "";
    int idleExit = int.TryParse(exitAfterIdleOpt, out var s) && s > 0 ? s : 30;

    var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    var configRoot = !string.IsNullOrWhiteSpace(xdgConfig)
        ? xdgConfig
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
    var serviceDir = Path.Combine(configRoot, "systemd", "user");
    Directory.CreateDirectory(serviceDir);
    var servicePath = Path.Combine(serviceDir, "sift.service");

    if (zeroIdle)
    {
        var pathUnitPath = Path.Combine(serviceDir, "sift.path");
        var pathLines = string.Join(Environment.NewLine, targets.Select(t => $"PathChanged={PathSecurity.EscapeSystemdValue(t.Source)}"));

        var pathUnit = $"""
            [Unit]
            Description=Watch {targets.Count} folder(s) for Sift (0.0 MB RAM in idle)

            [Path]
            {pathLines}
            TriggerLimitIntervalSec=10s
            TriggerLimitBurst=5

            [Install]
            WantedBy=default.target
            """;

        var serviceUnit = $"""
            [Unit]
            Description=Sift local file organizer (ephemeral burst mode)
            After=default.target

            [Service]
            Type=oneshot
            ExecStart={safeExeArg} watch{cliDirArgs}{cfgArg} --exit-after-idle {idleExit} --exit-if-empty
            WorkingDirectory={safeWorkDir}
            Nice=10
            IOSchedulingClass=idle
            MemoryHigh=256M
            NoNewPrivileges=yes
            """;

        File.WriteAllText(pathUnitPath, pathUnit + Environment.NewLine);
        File.WriteAllText(servicePath, serviceUnit + Environment.NewLine);
        PathSecurity.SetOwnerOnlyFilePermissions(pathUnitPath);
        PathSecurity.SetOwnerOnlyFilePermissions(servicePath);

        Console.WriteLine($"{ConsoleUi.Green($"Wrote zero-idle systemd units ({targets.Count} watched folder(s)):")}");
        Console.WriteLine($"  {pathUnitPath}");
        Console.WriteLine($"  {servicePath}");
        Console.WriteLine(ConsoleUi.Dim("Enable & start with: systemctl --user daemon-reload && systemctl --user enable --now sift.path"));
        return 0;
    }

    var unit = $"""
        [Unit]
        Description=Sift local file organizer (persistent watcher + isolated ONNX worker)
        After=default.target

        [Service]
        Type=simple
        ExecStart={safeExeArg} watch{cliDirArgs}{cfgArg}
        WorkingDirectory={safeWorkDir}
        Nice=10
        IOSchedulingClass=idle
        MemoryHigh=256M
        NoNewPrivileges=yes
        Restart=on-failure
        RestartSec=5

        [Install]
        WantedBy=default.target
        """;

    File.WriteAllText(servicePath, unit + Environment.NewLine);
    PathSecurity.SetOwnerOnlyFilePermissions(servicePath);
    Console.WriteLine($"{ConsoleUi.Green($"Wrote persistent systemd unit ({targets.Count} watched folder(s)):")} {servicePath}");
    Console.WriteLine(ConsoleUi.Dim("Enable & start with: systemctl --user daemon-reload && systemctl --user enable --now sift.service"));
    return 0;
}
