using System.Collections.Frozen;
using Sift.Core.Config;
using Sift.Core.Pipeline;

namespace Sift.Core.Rules;

public sealed class DeterministicClassifier(SiftConfig config)
{
    private static readonly FrozenSet<string> ImageExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".avif", ".heic", ".heif", ".jxl", ".ico"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> VideoExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".webm", ".avi", ".mov", ".m4v", ".wmv", ".flv", ".ts", ".m2ts", ".ogv", ".3gp"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AudioExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".flac", ".wav", ".ogg", ".opus", ".m4a", ".aac", ".wma", ".aiff", ".alac", ".mid", ".midi"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> DocumentExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".epub", ".mobi", ".azw3", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
            ".odt", ".ods", ".odp", ".txt", ".md", ".rtf", ".csv", ".tsv", ".tex", ".djvu",
            ".html", ".htm", ".mhtml"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> VectorOrGraphicExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".svg", ".svgz", ".ai", ".eps", ".psd", ".xcf", ".kra", ".clip", ".fig"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AiModelExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".gguf", ".ggml", ".safetensors", ".onnx", ".pt", ".pth", ".ckpt", ".mlpackage", ".tflite"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> TorrentExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".torrent", ".magnet"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> InstallerExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".deb", ".rpm", ".appimage", ".flatpak", ".snap", ".apk", ".apkm", ".xapk",
            ".exe", ".msi", ".dmg", ".pkg", ".run", ".sh"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ArchiveExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz4"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ComicArchiveExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cbz", ".cbr", ".cb7", ".cbt"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public enum NextAction
    {
        Resolved,
        NeedsVisualClassification,
        NeedsMangaArchiveSampling,
        Ignored
    }

    public readonly record struct StepOutcome(
        NextAction Action,
        ClassificationResult? Result,
        SniffedKind SniffedKind);

    public StepOutcome Evaluate(string filePath, double startElapsedMs)
    {
        var fileName = Path.GetFileName(filePath);
        var ext = Path.GetExtension(fileName);

        // 0. Ignore active browser/torrent download partials, hidden files, symlinks, and non-regular files (FIFOs/devices)
        if (fileName.StartsWith('.') ||
            config.Rules.IgnoreExtensions.Any(ig => ext.Equals(ig, StringComparison.OrdinalIgnoreCase)) ||
            !PathSecurity.IsRegularFile(filePath))
        {
            return new StepOutcome(
                NextAction.Ignored,
                new ClassificationResult(filePath, "", "Ignored", $"Temporary, hidden, or non-regular file ({ext})", FileDecisionStage.Ignored, 1f, startElapsedMs),
                SniffedKind.Unknown);
        }

        // 1. Zero-alloc magic byte sniff
        var sniffed = MagicSniffer.SniffFile(filePath);

        // 1.5. Binary ISO inspection (PSP / PS1 / PS2 / GameCube / Wii vs El Torito Windows/Linux OS installer)
        if (ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
        {
            var iso = RomCatalog.InspectIsoFile(filePath);
            if (iso.Kind == IsoKind.ConsoleRom)
            {
                var consoleName = iso.Console ?? "Disc-ISO";
                var folder = config.Rules.GroupRomsByConsole
                    ? Path.Combine(config.Folders.Roms, consoleName)
                    : config.Folders.Roms;
                return new StepOutcome(
                    NextAction.Resolved,
                    new ClassificationResult(filePath, folder, $"ROM/{consoleName}", iso.Reason, FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                    sniffed);
            }

            if (iso.Kind == IsoKind.OsInstaller)
            {
                return new StepOutcome(
                    NextAction.Resolved,
                    new ClassificationResult(filePath, config.Folders.Installers, "Installer/ISO", iso.Reason, FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                    sniffed);
            }
        }

        // 2. Direct ROM by extension or binary ROM magic header
        if (RomCatalog.TryGetConsole(fileName, out var console))
        {
            var folder = config.Rules.GroupRomsByConsole
                ? Path.Combine(config.Folders.Roms, console)
                : config.Folders.Roms;
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, folder, $"ROM/{console}", $"ROM extension ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        if (sniffed == SniffedKind.Rom)
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Roms, "ROM", "ROM binary header", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 2.5. AI Models, Torrents, Vector/Design graphics
        if (AiModelExtensions.Contains(ext))
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.AiModels, "AI-Model", $"AI model ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        if (TorrentExtensions.Contains(ext))
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Torrents, "Torrent", $"Torrent ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        if (VectorOrGraphicExtensions.Contains(ext))
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.ImagesGraphicsUi, "Graphic/Vector", $"Vector/design file ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 3. Installers (including OS ISOs, APK/AppImage/deb/exe)
        if (InstallerExtensions.Contains(ext) || RomCatalog.IsOsInstallerIso(fileName))
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Installers, "Installer", $"Installer ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 4. Documents (check before ZIP because .docx/.xlsx/.epub have PK zip magic!)
        if (DocumentExtensions.Contains(ext))
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Documents, "Document", $"Document ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 5. Comic/Manga archives (.cbz/.cbr) & smart archive inspection (.zip/.7z/.rar)
        if (ComicArchiveExtensions.Contains(ext) ||
            ArchiveExtensions.Contains(ext) ||
            sniffed is SniffedKind.ArchiveZip or SniffedKind.Archive7z or SniffedKind.ArchiveRar or SniffedKind.ArchiveOther)
        {
            if (config.Rules.InspectArchives)
            {
                var arch = ArchiveInspector.Inspect(filePath, sniffed);
                if (arch.Kind == ArchiveContentKind.RomArchive)
                {
                    var folder = config.Rules.GroupRomsByConsole && !string.IsNullOrEmpty(arch.DetectedConsole)
                        ? Path.Combine(config.Folders.Roms, arch.DetectedConsole)
                        : config.Folders.Roms;
                    return new StepOutcome(
                        NextAction.Resolved,
                        new ClassificationResult(filePath, folder, $"ROM/{arch.DetectedConsole}", arch.Reason, FileDecisionStage.ArchiveInspection, 1f, startElapsedMs),
                        sniffed);
                }

                if (arch.Kind == ArchiveContentKind.MangaOrComicArchive)
                {
                    if (config.Vision.Enabled && config.Rules.SampleMangaArchivePages > 0)
                    {
                        return new StepOutcome(NextAction.NeedsMangaArchiveSampling, null, sniffed);
                    }

                    return new StepOutcome(
                        NextAction.Resolved,
                        new ClassificationResult(filePath, config.Folders.Mangas, "Manga", arch.Reason, FileDecisionStage.ArchiveInspection, 0.95f, startElapsedMs),
                        sniffed);
                }
            }

            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Archives, "Archive", $"Archive ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 6. Camera RAW & Images (EXIF + Screenshot fast path before ONNX)
        if (ExifInspector.IsCameraRawExtension(ext) ||
            sniffed is SniffedKind.CameraRaw or SniffedKind.Image ||
            ImageExtensions.Contains(ext))
        {
            var meta = ExifInspector.Inspect(filePath, config.Rules.CameraModelAllowlist);

            if (meta.IsCameraPhoto && (!config.Rules.CheckNsfwOnCameraPhotos || !config.Vision.Enabled || ExifInspector.IsCameraRawExtension(ext)))
            {
                var folder = config.Folders.CameraPhotos;
                if (config.Rules.GroupCameraByYearMonth && meta.DateTaken is DateTime dt)
                {
                    folder = Path.Combine(folder, dt.ToString("yyyy"), dt.ToString("MM"));
                }

                return new StepOutcome(
                    NextAction.Resolved,
                    new ClassificationResult(filePath, folder, "CameraPhoto", meta.Reason ?? "Camera EXIF", FileDecisionStage.ExifMetadata, 1f, startElapsedMs),
                    sniffed);
            }

            if (meta.IsScreenshot && (!config.Rules.CheckNsfwOnScreenshots || !config.Vision.Enabled))
            {
                return new StepOutcome(
                    NextAction.Resolved,
                    new ClassificationResult(filePath, config.Folders.Screenshots, "Screenshot", meta.Reason ?? "Screenshot", FileDecisionStage.ExifMetadata, 0.98f, startElapsedMs),
                    sniffed);
            }

            if (config.Vision.Enabled)
            {
                return new StepOutcome(NextAction.NeedsVisualClassification, null, sniffed);
            }

            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.ImagesGeneral, "Image", "Image (vision disabled)", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 7. Video & Audio
        if (VideoExtensions.Contains(ext) || sniffed == SniffedKind.Video)
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Videos, "Video", $"Video ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        if (AudioExtensions.Contains(ext) || sniffed == SniffedKind.Audio)
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Audio, "Audio", $"Audio ({ext})", FileDecisionStage.DeterministicRule, 1f, startElapsedMs),
                sniffed);
        }

        // 8. Sniffed PDF/binary fallback for extensionless downloads
        if (sniffed == SniffedKind.Document)
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Documents, "Document", "Sniffed PDF/Document header", FileDecisionStage.DeterministicRule, 0.95f, startElapsedMs),
                sniffed);
        }

        if (sniffed == SniffedKind.Installer)
        {
            return new StepOutcome(
                NextAction.Resolved,
                new ClassificationResult(filePath, config.Folders.Installers, "Installer", "Sniffed executable header", FileDecisionStage.DeterministicRule, 0.9f, startElapsedMs),
                sniffed);
        }

        return new StepOutcome(
            NextAction.Resolved,
            new ClassificationResult(filePath, config.Folders.Other, "Other", $"Unmatched ({ext})", FileDecisionStage.Fallback, 0.5f, startElapsedMs),
            sniffed);
    }
}
