using System.Collections.Frozen;
using System.IO.Compression;
using SharpCompress.Archives;

namespace Sift.Core.Rules;

public enum ArchiveContentKind
{
    GeneralArchive,
    RomArchive,
    MangaOrComicArchive
}

public sealed record ArchiveInspectionResult(
    ArchiveContentKind Kind,
    string? DetectedConsole,
    int ImageCount,
    int TotalFiles,
    string Reason);

public static class ArchiveInspector
{
    public const int MaxDecompressedEntryBytes = 25 * 1024 * 1024; // 25 MB hard cap per sampled image (anti zip-bomb)
    public const int MaxTotalSampledBytes = 50 * 1024 * 1024;      // 50 MB hard cap across all sampled pages

    private static readonly FrozenSet<string> ImageExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".avif", ".tif", ".tiff"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static ArchiveInspectionResult Inspect(string filePath, SniffedKind sniffed)
    {
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cbr", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cb7", StringComparison.OrdinalIgnoreCase))
        {
            return new ArchiveInspectionResult(ArchiveContentKind.MangaOrComicArchive, null, 0, 0, $"Comic archive ({ext})");
        }

        try
        {
            if (sniffed == SniffedKind.ArchiveZip || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(filePath);
                return AnalyzeEntryNames(zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName));
            }

            if (sniffed is SniffedKind.Archive7z or SniffedKind.ArchiveRar ||
                ext.Equals(".7z", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".rar", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = ArchiveFactory.Open(filePath);
                return AnalyzeEntryNames(archive.Entries.Where(e => !e.IsDirectory && e.Key is not null).Select(e => e.Key!));
            }
        }
        catch
        {
            // Encrypted or corrupt archive -> fall back safely to general archive
        }

        return new ArchiveInspectionResult(ArchiveContentKind.GeneralArchive, null, 0, 0, "Standard archive");
    }

    /// <summary>
    /// Extracts up to <paramref name="maxSamples"/> representative image entries directly into MemoryStreams
    /// (cover + evenly spaced interior pages) without writing anything to disk.
    /// </summary>
    public static List<MemoryStream> SampleImagesInMemory(string filePath, SniffedKind sniffed, int maxSamples)
    {
        var results = new List<MemoryStream>(maxSamples);
        if (maxSamples <= 0) return results;

        var ext = Path.GetExtension(filePath);
        try
        {
            if (sniffed == SniffedKind.ArchiveZip ||
                ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(filePath);
                var imgEntries = zip.Entries
                    .Take(2000)
                    .Where(e => !string.IsNullOrEmpty(e.Name) &&
                                !e.FullName.StartsWith("__MACOSX", StringComparison.OrdinalIgnoreCase) &&
                                ImageExtensions.Contains(Path.GetExtension(e.Name)) &&
                                e.Length is > 1024 and < 30 * 1024 * 1024)
                    .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                long totalRead = 0;
                foreach (var idx in PickSampleIndices(imgEntries.Count, maxSamples))
                {
                    var entry = imgEntries[idx];
                    int remainingBudget = (int)Math.Min(MaxDecompressedEntryBytes, MaxTotalSampledBytes - totalRead);
                    if (remainingBudget <= 0) break;

                    using var es = entry.Open();
                    var ms = CopyBounded(es, remainingBudget, (int)Math.Min(entry.Length, 4 * 1024 * 1024));
                    if (ms is not null)
                    {
                        totalRead += ms.Length;
                        results.Add(ms);
                    }
                }

                return results;
            }

            if (sniffed is SniffedKind.Archive7z or SniffedKind.ArchiveRar ||
                ext.Equals(".7z", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".rar", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cbr", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cb7", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = ArchiveFactory.Open(filePath);
                var imgEntries = archive.Entries
                    .Take(2000)
                    .Where(e => !e.IsDirectory && e.Key is not null &&
                                ImageExtensions.Contains(Path.GetExtension(e.Key)) &&
                                e.Size is > 1024 and < 30 * 1024 * 1024)
                    .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                long totalRead = 0;
                foreach (var idx in PickSampleIndices(imgEntries.Count, maxSamples))
                {
                    var entry = imgEntries[idx];
                    int remainingBudget = (int)Math.Min(MaxDecompressedEntryBytes, MaxTotalSampledBytes - totalRead);
                    if (remainingBudget <= 0) break;

                    using var es = entry.OpenEntryStream();
                    var ms = CopyBounded(es, remainingBudget, (int)Math.Min(entry.Size, 4 * 1024 * 1024));
                    if (ms is not null)
                    {
                        totalRead += ms.Length;
                        results.Add(ms);
                    }
                }
            }
        }
        catch
        {
            foreach (var ms in results) ms.Dispose();
            results.Clear();
        }

        return results;
    }

    private static ArchiveInspectionResult AnalyzeEntryNames(IEnumerable<string> entryNames)
    {
        int total = 0;
        int images = 0;
        string? romConsole = null;
        string? romSample = null;

        foreach (var rawName in entryNames)
        {
            if (rawName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                continue;

            total++;
            var ext = Path.GetExtension(rawName);
            if (ImageExtensions.Contains(ext))
            {
                images++;
            }
            else if (romConsole is null && RomCatalog.TryGetConsole(rawName, out var console))
            {
                romConsole = console;
                romSample = Path.GetFileName(rawName);
            }

            // Cap scan for huge archives (e.g. source tarballs/datasets)
            if (total >= 2000) break;
        }

        if (romConsole is not null)
        {
            return new ArchiveInspectionResult(
                ArchiveContentKind.RomArchive,
                romConsole,
                images,
                total,
                $"Archive contains {romConsole} ROM ({romSample})");
        }

        if (images >= 4 && total > 0 && (double)images / total >= 0.75)
        {
            return new ArchiveInspectionResult(
                ArchiveContentKind.MangaOrComicArchive,
                null,
                images,
                total,
                $"Image archive ({images}/{total} images)");
        }

        return new ArchiveInspectionResult(ArchiveContentKind.GeneralArchive, null, images, total, "Standard archive");
    }

    /// <summary>
    /// Decompresses at most <paramref name="maxBytes"/> bytes from an untrusted archive stream.
    /// Returns null (and disposes the buffer) if the entry exceeds the limit (anti zip-bomb).
    /// </summary>
    internal static MemoryStream? CopyBounded(Stream source, int maxBytes, int initialCapacityHint = 65536)
    {
        var ms = new MemoryStream(Math.Clamp(initialCapacityHint, 4096, Math.Min(maxBytes, 4 * 1024 * 1024)));
        byte[] chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int read;
            while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    ms.Dispose();
                    return null;
                }
                ms.Write(chunk, 0, read);
            }
            ms.Position = 0;
            return ms;
        }
        catch
        {
            ms.Dispose();
            return null;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk, clearArray: false);
        }
    }

    private static IEnumerable<int> PickSampleIndices(int count, int maxSamples)
    {
        if (count == 0) yield break;
        if (count <= maxSamples)
        {
            for (int i = 0; i < count; i++) yield return i;
            yield break;
        }

        // Cover (0), ~35%, ~70% to catch interior content even if cover is SFW
        yield return 0;
        if (maxSamples == 1) yield break;

        for (int s = 1; s < maxSamples; s++)
        {
            int idx = (int)Math.Round(s * (count - 1) / (double)maxSamples);
            if (idx > 0 && idx < count) yield return idx;
        }
    }
}
