using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sift.Core.Rules;

public sealed record ImageMetadataInfo(
    bool IsCameraPhoto,
    bool IsScreenshot,
    string? CameraModel,
    DateTime? DateTaken,
    string? Reason);

/// <summary>
/// Ultra-fast, zero-reflection, NativeAOT-safe EXIF &amp; PNG/WebP metadata inspector.
/// Reads at most a 64 KB pooled header buffer (no full-file parsing, no external dependency).
/// Supports JPEG APP1, PNG eXIf/tEXt/iTXt, WebP EXIF chunk, TIFF/RAW, and HEIC/AVIF EXIF.
/// </summary>
public static partial class ExifInspector
{
    private const int HeaderProbeSize = 64 * 1024;

    private static readonly FrozenSet<string> CameraRawExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".arw", ".cr2", ".cr3", ".nef", ".nrw", ".dng", ".raf", ".orf", ".rw2", ".pef", ".srw", ".iiq", ".3fr"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ScreenshotSoftwareHints =
    [
        "screenshot", "spectacle", "flameshot", "gnome-screenshot", "grim", "sharex",
        "greenshot", "snagit", "screencapture", "lightshot", "kazam", "shutter",
        "snipping", "capture", "xfce4-screenshooter", "hyprshot"
    ];

    [GeneratedRegex(@"^(screenshot|captura|screen[-_ ]?shot|scr[-_ ]?\d|snip|grim[-_ ]|spectacle|flameshot|sharex|bildschirmfoto|capture[-_ ]?\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ScreenshotNameRegex();

    public static bool IsCameraRawExtension(string extension) =>
        !string.IsNullOrEmpty(extension) && CameraRawExtensions.Contains(extension);

    public static ImageMetadataInfo Inspect(string filePath, IReadOnlyList<string> cameraAllowlist)
    {
        var ext = Path.GetExtension(filePath);
        var fileName = Path.GetFileName(filePath);

        // 1. Camera RAW files are unconditionally camera photos
        if (IsCameraRawExtension(ext))
        {
            var rawMeta = ParseHeaderMetadata(filePath);
            var label = !string.IsNullOrWhiteSpace(rawMeta.CameraFullName)
                ? rawMeta.CameraFullName
                : ext.TrimStart('.').ToUpperInvariant() + " RAW";
            return new ImageMetadataInfo(true, false, label, rawMeta.DateTaken, $"Camera RAW ({label})");
        }

        // 2. Fast filename pattern check for screenshots (zero I/O!)
        if (ScreenshotNameRegex().IsMatch(fileName))
        {
            return new ImageMetadataInfo(false, true, null, null, "Screenshot filename pattern");
        }

        // 3. Fast header metadata parse (reads <= 64 KB using ArrayPool<byte>)
        var parsed = ParseHeaderMetadata(filePath);

        if (!string.IsNullOrEmpty(parsed.Software) &&
            ScreenshotSoftwareHints.Any(h => parsed.Software.Contains(h, StringComparison.OrdinalIgnoreCase)))
        {
            return new ImageMetadataInfo(false, true, null, parsed.DateTaken, $"Screenshot metadata ({parsed.Software})");
        }

        var fullCameraName = parsed.CameraFullName;
        if (!string.IsNullOrWhiteSpace(fullCameraName) && (parsed.HasCameraExposure || !string.IsNullOrWhiteSpace(parsed.Model)))
        {
            if (cameraAllowlist.Count == 0 ||
                cameraAllowlist.Any(allowed => fullCameraName.Contains(allowed, StringComparison.OrdinalIgnoreCase)))
            {
                return new ImageMetadataInfo(true, false, fullCameraName, parsed.DateTaken, $"Camera EXIF ({fullCameraName})");
            }
        }

        return new ImageMetadataInfo(false, false, null, parsed.DateTaken, null);
    }

    private struct ParsedExif
    {
        public string? Make;
        public string? Model;
        public string? Software;
        public DateTime? DateTaken;
        public bool HasCameraExposure;

        public readonly string CameraFullName =>
            string.IsNullOrWhiteSpace(Make) ? (Model ?? "") :
            string.IsNullOrWhiteSpace(Model) ? Make :
            Model.StartsWith(Make, StringComparison.OrdinalIgnoreCase) ? Model : $"{Make} {Model}";
    }

    private static ParsedExif ParseHeaderMetadata(string filePath)
    {
        var result = new ParsedExif();
        byte[] rented = ArrayPool<byte>.Shared.Rent(HeaderProbeSize);
        try
        {
            int read;
            using (var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan))
            {
                read = fs.Read(rented, 0, HeaderProbeSize);
            }

            if (read < 12) return result;
            ReadOnlySpan<byte> data = rented.AsSpan(0, read);

            // JPEG: FF D8
            if (data[0] == 0xFF && data[1] == 0xD8)
            {
                ParseJpeg(data, ref result);
            }
            // PNG: 89 50 4E 47 0D 0A 1A 0A
            else if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                ParsePng(data, ref result);
            }
            // WebP: RIFF....WEBP
            else if (data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
            {
                ParseWebP(data, ref result);
            }
            // Direct TIFF / RAW (II*\0 or MM\0*)
            else if (IsTiffHeader(data))
            {
                ParseTiff(data, ref result);
            }
            // Fallback scan for embedded "Exif\0\0" (e.g. HEIC/AVIF/CR3)
            else
            {
                int exifIdx = data.IndexOf("Exif\0\0"u8);
                if (exifIdx >= 0 && exifIdx + 14 < data.Length)
                {
                    ParseTiff(data[(exifIdx + 6)..], ref result);
                }
            }
        }
        catch
        {
            // Corrupt/truncated header — fall back gracefully to vision
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }

        return result;
    }

    private static void ParseJpeg(ReadOnlySpan<byte> data, ref ParsedExif result)
    {
        int pos = 2;
        while (pos + 4 <= data.Length)
        {
            if (data[pos] != 0xFF) break;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;

            byte marker = data[pos++];
            if (marker is 0xD9 or 0xDA) break; // EOI or SOS (image scan data starts)
            if (marker is >= 0xD0 and <= 0xD8 or 0x01) continue; // standalone markers

            if (pos + 2 > data.Length) break;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length) break;

            var payload = data.Slice(pos + 2, segLen - 2);
            if (marker == 0xE1 && payload.Length >= 14 && payload[..6].SequenceEqual("Exif\0\0"u8))
            {
                ParseTiff(payload[6..], ref result);
                return;
            }

            pos += segLen;
        }
    }

    private static void ParsePng(ReadOnlySpan<byte> data, ref ParsedExif result)
    {
        int pos = 8;
        while (pos + 12 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            var chunkType = data.Slice(pos + 4, 4);
            pos += 8;

            if (chunkType.SequenceEqual("IDAT"u8) || chunkType.SequenceEqual("IEND"u8))
                break;

            if (len > (uint)(data.Length - pos))
            {
                // Chunk exceeds our 64KB probe; if eXIf starts here, parse available bytes
                if (chunkType.SequenceEqual("eXIf"u8) && data.Length - pos >= 16)
                    ParseTiff(data[pos..], ref result);
                break;
            }

            var chunkData = data.Slice(pos, (int)len);
            if (chunkType.SequenceEqual("eXIf"u8))
            {
                ParseTiff(chunkData, ref result);
            }
            else if (chunkType.SequenceEqual("tEXt"u8) || chunkType.SequenceEqual("iTXt"u8))
            {
                int nul = chunkData.IndexOf((byte)0);
                if (nul > 0 && nul < 32)
                {
                    var key = Encoding.ASCII.GetString(chunkData[..nul]);
                    if (key.Equals("Software", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("Source", StringComparison.OrdinalIgnoreCase))
                    {
                        var valSlice = chunkData[(nul + 1)..];
                        if (chunkType.SequenceEqual("iTXt"u8))
                        {
                            // Skip compression flag, method, language tag\0, translated keyword\0
                            if (valSlice.Length > 4 && valSlice[0] == 0)
                            {
                                valSlice = valSlice[2..];
                                int n1 = valSlice.IndexOf((byte)0);
                                if (n1 >= 0) valSlice = valSlice[(n1 + 1)..];
                                int n2 = valSlice.IndexOf((byte)0);
                                if (n2 >= 0) valSlice = valSlice[(n2 + 1)..];
                            }
                            else
                            {
                                valSlice = default;
                            }
                        }

                        if (!valSlice.IsEmpty)
                        {
                            result.Software ??= Encoding.UTF8.GetString(valSlice).Trim('\0', ' ');
                        }
                    }
                }
            }

            pos += (int)len + 4; // skip payload + CRC
        }
    }

    private static void ParseWebP(ReadOnlySpan<byte> data, ref ParsedExif result)
    {
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            var fourCc = data.Slice(pos, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            pos += 8;

            if (fourCc.SequenceEqual("EXIF"u8))
            {
                int avail = (int)Math.Min(size, (uint)(data.Length - pos));
                if (avail >= 12)
                {
                    var slice = data.Slice(pos, avail);
                    if (slice.Length >= 14 && slice[..6].SequenceEqual("Exif\0\0"u8))
                        slice = slice[6..];
                    ParseTiff(slice, ref result);
                }
                return;
            }

            long next = pos + (long)size + (size & 1);
            if (next <= pos || next >= data.Length) break;
            pos = (int)next;
        }
    }

    private static bool IsTiffHeader(ReadOnlySpan<byte> tiff) =>
        tiff.Length >= 8 &&
        ((tiff[0] == 'I' && tiff[1] == 'I' && tiff[2] == 42 && tiff[3] == 0) ||
         (tiff[0] == 'M' && tiff[1] == 'M' && tiff[2] == 0 && tiff[3] == 42));

    private static void ParseTiff(ReadOnlySpan<byte> tiff, ref ParsedExif result)
    {
        if (!IsTiffHeader(tiff)) return;
        bool littleEndian = tiff[0] == 'I';

        uint ifd0Offset = ReadU32(tiff.Slice(4, 4), littleEndian);
        uint exifSubIfdOffset = 0;

        ParseIfd(tiff, ifd0Offset, littleEndian, isSubIfd: false, ref result, ref exifSubIfdOffset);
        if (exifSubIfdOffset > 0 && exifSubIfdOffset < (uint)tiff.Length)
        {
            uint dummy = 0;
            ParseIfd(tiff, exifSubIfdOffset, littleEndian, isSubIfd: true, ref result, ref dummy);
        }
    }

    private static void ParseIfd(
        ReadOnlySpan<byte> tiff,
        uint offset,
        bool le,
        bool isSubIfd,
        ref ParsedExif result,
        ref uint exifSubIfdOffset)
    {
        if (offset > (uint)tiff.Length - 2) return;
        int pos = (int)offset;
        int count = ReadU16(tiff.Slice(pos, 2), le);
        pos += 2;

        if (count > 256) count = 256; // guard against malformed counts

        for (int i = 0; i < count; i++)
        {
            if (pos + 12 > tiff.Length) break;
            var entry = tiff.Slice(pos, 12);
            pos += 12;

            ushort tag = ReadU16(entry[..2], le);
            ushort type = ReadU16(entry.Slice(2, 2), le);
            uint valCount = ReadU32(entry.Slice(4, 4), le);

            if (!isSubIfd)
            {
                switch (tag)
                {
                    case 0x010F: // Make
                        result.Make ??= ReadAscii(tiff, entry, type, valCount, le);
                        break;
                    case 0x0110: // Model
                        result.Model ??= ReadAscii(tiff, entry, type, valCount, le);
                        break;
                    case 0x0131: // Software
                        result.Software ??= ReadAscii(tiff, entry, type, valCount, le);
                        break;
                    case 0x8769: // ExifOffset (SubIFD)
                        if (type == 4 && valCount == 1)
                            exifSubIfdOffset = ReadU32(entry.Slice(8, 4), le);
                        break;
                }
            }
            else
            {
                switch (tag)
                {
                    case 0x829A: // ExposureTime
                    case 0x829D: // FNumber
                    case 0x8827: // ISOSpeedRatings
                    case 0x920A: // FocalLength
                        result.HasCameraExposure = true;
                        break;
                    case 0x9003: // DateTimeOriginal
                        if (result.DateTaken is null)
                        {
                            var dtStr = ReadAscii(tiff, entry, type, valCount, le);
                            if (!string.IsNullOrEmpty(dtStr) &&
                                DateTime.TryParseExact(dtStr, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                            {
                                result.DateTaken = dt;
                            }
                        }
                        break;
                }
            }
        }
    }

    private static string? ReadAscii(ReadOnlySpan<byte> tiff, ReadOnlySpan<byte> entry, ushort type, uint count, bool le)
    {
        if (type != 2 || count == 0 || count > 256) return null;

        ReadOnlySpan<byte> bytes;
        if (count <= 4)
        {
            bytes = entry.Slice(8, (int)count);
        }
        else
        {
            uint offset = ReadU32(entry.Slice(8, 4), le);
            if (offset >= (uint)tiff.Length || offset + count > (uint)tiff.Length)
                return null;
            bytes = tiff.Slice((int)offset, (int)count);
        }

        int nul = bytes.IndexOf((byte)0);
        if (nul >= 0) bytes = bytes[..nul];
        var str = Encoding.ASCII.GetString(bytes).Trim();
        return str.Length > 0 ? str : null;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> s, bool le) =>
        le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);

    private static uint ReadU32(ReadOnlySpan<byte> s, bool le) =>
        le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
}
