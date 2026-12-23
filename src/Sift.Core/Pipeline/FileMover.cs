using System.Security.Cryptography;
using Sift.Core.Rules;

namespace Sift.Core.Pipeline;

public sealed record MoveOutcome(
    bool Moved,
    string SourcePath,
    string DestinationPath,
    string? SkippedReason = null);

public static class FileMover
{
    public static MoveOutcome Move(
        string sourcePath,
        string destinationRoot,
        string relativeTargetFolder,
        bool dryRun,
        bool skipExactDuplicates = true)
    {
        if (!PathSecurity.IsRegularFile(sourcePath))
            return new MoveOutcome(false, sourcePath, "", "Skipped non-regular file or symlink");

        // Enforce strict confinement within destinationRoot (blocks ../ and rooted path traversal)
        var targetDir = PathSecurity.ResolveConfinedDirectory(destinationRoot, relativeTargetFolder);
        var fileName = Path.GetFileName(sourcePath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
            return new MoveOutcome(false, sourcePath, "", "Invalid file name");

        var sourceFull = Path.GetFullPath(sourcePath);
        var sourceDir = Path.GetDirectoryName(sourceFull);

        if (string.Equals(sourceDir, targetDir, StringComparison.Ordinal))
            return new MoveOutcome(false, sourceFull, sourceFull, "Already in target folder");

        var directCandidate = Path.Combine(targetDir, fileName);
        if (skipExactDuplicates && PathSecurity.IsRegularFile(directCandidate) && AreFilesIdentical(sourceFull, directCandidate))
        {
            return new MoveOutcome(false, sourceFull, directCandidate, "Exact duplicate already in target");
        }

        if (dryRun)
        {
            var previewPath = ResolveUniqueDestination(targetDir, fileName);
            return new MoveOutcome(true, sourceFull, previewPath);
        }

        Directory.CreateDirectory(targetDir);

        // Retry loop handles concurrent workers colliding on the same destination name safely
        for (int attempt = 0; attempt < 16; attempt++)
        {
            var targetPath = ResolveUniqueDestination(targetDir, fileName);
            try
            {
                File.Move(sourceFull, targetPath, overwrite: false);
                return new MoveOutcome(true, sourceFull, targetPath);
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                // Lost a race to another worker writing the same filename; pick next unique suffix
                continue;
            }
            catch (IOException)
            {
                // Cross-device/volume move fallback: copy to unique temp in targetDir, then atomic rename + delete source
                var tmpDest = Path.Combine(targetDir, $".sift-{Guid.NewGuid():N}.tmp");
                try
                {
                    File.Copy(sourceFull, tmpDest, overwrite: false);
                    File.Move(tmpDest, targetPath, overwrite: false);
                    File.Delete(sourceFull);
                    return new MoveOutcome(true, sourceFull, targetPath);
                }
                catch (IOException) when (File.Exists(targetPath))
                {
                    if (File.Exists(tmpDest))
                        try { File.Delete(tmpDest); } catch { /* ignore */ }
                    continue;
                }
                catch
                {
                    if (File.Exists(tmpDest))
                        try { File.Delete(tmpDest); } catch { /* ignore */ }
                    throw;
                }
            }
        }

        throw new IOException($"Unable to find unique destination for {fileName} after 16 concurrent retries.");
    }

    public static bool AreFilesIdentical(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (infoA.Length != infoB.Length)
                return false;

            Span<byte> hashA = stackalloc byte[32];
            Span<byte> hashB = stackalloc byte[32];

            using (var fsA = File.OpenRead(pathA))
                SHA256.HashData(fsA, hashA);
            using (var fsB = File.OpenRead(pathB))
                SHA256.HashData(fsB, hashB);

            return hashA.SequenceEqual(hashB);
        }
        catch
        {
            return false;
        }
    }

    public static string ResolveUniqueDestination(string targetDir, string fileName)
    {
        var candidate = Path.Combine(targetDir, fileName);
        if (!File.Exists(candidate))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);

        for (int i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(targetDir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(targetDir, $"{stem}-{Guid.NewGuid():N}{ext}");
    }
}
