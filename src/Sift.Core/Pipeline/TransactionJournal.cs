using System.Text.Json;
using Sift.Core.Config;
using Sift.Core.Rules;

namespace Sift.Core.Pipeline;

public sealed record UndoSummary(string BatchId, int Restored, int Skipped, List<string> Warnings);

public sealed class TransactionJournal(string journalPath)
{
    private readonly Lock _writeLock = new();

    public void Append(JournalEntry entry)
    {
        var line = JsonSerializer.Serialize(entry, SiftJournalJsonContext.Default.JournalEntry);
        lock (_writeLock)
        {
            var fullPath = Path.GetFullPath(SiftConfig.ExpandPath(journalPath));
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            bool existed = File.Exists(fullPath);
            File.AppendAllText(fullPath, line + Environment.NewLine);
            if (!existed)
                PathSecurity.SetOwnerOnlyFilePermissions(fullPath);
        }
    }

    public List<JournalEntry> ReadAll()
    {
        var fullPath = Path.GetFullPath(SiftConfig.ExpandPath(journalPath));
        if (!PathSecurity.IsRegularFile(fullPath))
            return [];

        var entries = new List<JournalEntry>();
        foreach (var line in File.ReadLines(fullPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize(line, SiftJournalJsonContext.Default.JournalEntry);
                if (entry is not null)
                    entries.Add(entry);
            }
            catch
            {
                // Skip malformed line
            }
        }
        return entries;
    }

    public UndoSummary UndoBatch(string? batchId, bool dryRun)
    {
        var fullPath = Path.GetFullPath(SiftConfig.ExpandPath(journalPath));
        var all = ReadAll();
        if (all.Count == 0)
            return new UndoSummary(batchId ?? "(none)", 0, 0, ["Journal is empty or not found."]);

        var targetBatchId = string.IsNullOrWhiteSpace(batchId) ? all[^1].BatchId : batchId;
        var matching = all.Where(e => string.Equals(e.BatchId, targetBatchId, StringComparison.Ordinal)).ToList();
        if (matching.Count == 0)
            return new UndoSummary(targetBatchId, 0, 0, [$"Batch '{targetBatchId}' not found in journal."]);

        int restored = 0;
        int skipped = 0;
        var warnings = new List<string>();
        var restoredSet = new HashSet<JournalEntry>();

        try
        {
            // Reverse LIFO order
            for (int i = matching.Count - 1; i >= 0; i--)
            {
                var item = matching[i];
                if (!PathSecurity.IsRegularFile(item.DestinationPath))
                {
                    skipped++;
                    warnings.Add($"Missing or non-regular moved file: {item.DestinationPath}");
                    continue;
                }

                var restoreDir = Path.GetDirectoryName(item.SourcePath);
                var restorePath = File.Exists(item.SourcePath) && restoreDir is not null
                    ? FileMover.ResolveUniqueDestination(restoreDir, Path.GetFileName(item.SourcePath))
                    : item.SourcePath;

                if (!dryRun)
                {
                    if (!string.IsNullOrEmpty(restoreDir))
                        Directory.CreateDirectory(restoreDir);
                    MoveWithCrossDeviceFallback(item.DestinationPath, restorePath);
                }

                restoredSet.Add(item);
                restored++;
            }
        }
        finally
        {
            // Persist updated journal even if an error occurred partway through restoring
            if (!dryRun && restoredSet.Count > 0)
            {
                var remaining = all.Where(e => !restoredSet.Contains(e));
                var dir = Path.GetDirectoryName(fullPath) ?? ".";
                var tmp = Path.Combine(dir, $".sift-journal-{Guid.NewGuid():N}.tmp");
                File.WriteAllLines(tmp, remaining.Select(e => JsonSerializer.Serialize(e, SiftJournalJsonContext.Default.JournalEntry)));
                PathSecurity.SetOwnerOnlyFilePermissions(tmp);
                File.Move(tmp, fullPath, overwrite: true);
            }
        }

        return new UndoSummary(targetBatchId, restored, skipped, warnings);
    }

    private static void MoveWithCrossDeviceFallback(string sourcePath, string destPath)
    {
        try
        {
            File.Move(sourcePath, destPath, overwrite: false);
        }
        catch (IOException) when (!File.Exists(destPath))
        {
            var destDir = Path.GetDirectoryName(destPath) ?? ".";
            var tmp = Path.Combine(destDir, $".sift-undo-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(sourcePath, tmp, overwrite: false);
                File.Move(tmp, destPath, overwrite: false);
                File.Delete(sourcePath);
            }
            catch
            {
                if (File.Exists(tmp))
                    try { File.Delete(tmp); } catch { /* ignore */ }
                throw;
            }
        }
    }
}
