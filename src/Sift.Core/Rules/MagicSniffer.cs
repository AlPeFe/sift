using System.Buffers.Binary;

namespace Sift.Core.Rules;

public enum SniffedKind
{
    Unknown,
    Image,
    CameraRaw,
    Video,
    Audio,
    Document,
    ArchiveZip,
    Archive7z,
    ArchiveRar,
    ArchiveOther,
    Rom,
    Installer
}

public static class MagicSniffer
{
    /// <summary>
    /// Zero-allocation magic-byte sniffer reading at most 64 bytes from the file header.
    /// </summary>
    public static SniffedKind SniffFile(string filePath)
    {
        Span<byte> header = stackalloc byte[64];
        int bytesRead;
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64,
                FileOptions.SequentialScan);
            bytesRead = fs.Read(header);
        }
        catch
        {
            return SniffedKind.Unknown;
        }

        return SniffBytes(header[..bytesRead], Path.GetExtension(filePath));
    }

    public static SniffedKind SniffBytes(ReadOnlySpan<byte> b, string extension)
    {
        if (b.Length >= 8)
        {
            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
                b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A)
                return SniffedKind.Image;

            // 7z: 37 7A BC AF 27 1C
            if (b[0] == 0x37 && b[1] == 0x7A && b[2] == 0xBC && b[3] == 0xAF && b[4] == 0x27 && b[5] == 0x1C)
                return SniffedKind.Archive7z;

            // RAR4 / RAR5: 52 61 72 21 1A 07
            if (b[0] == 0x52 && b[1] == 0x61 && b[2] == 0x72 && b[3] == 0x21 && b[4] == 0x1A && b[5] == 0x07)
                return SniffedKind.ArchiveRar;

            // Fujifilm RAW: "FUJIFILMCCD-RAW"
            if (b.Length >= 15 && b[..15].SequenceEqual("FUJIFILMCCD-RAW"u8))
                return SniffedKind.CameraRaw;

            // MAME/PSX/Dreamcast CHD: "MComprHD"
            if (b[..8].SequenceEqual("MComprHD"u8))
                return SniffedKind.Rom;

            // Debian .deb: "!<arch>\n"
            if (b[..8].SequenceEqual("!<arch>\n"u8) && extension.Equals(".deb", StringComparison.OrdinalIgnoreCase))
                return SniffedKind.Installer;
        }

        if (b.Length >= 12)
        {
            // RIFF container: WebP, AVI, WAV
            if (b[..4].SequenceEqual("RIFF"u8))
            {
                var fourCc = b.Slice(8, 4);
                if (fourCc.SequenceEqual("WEBP"u8)) return SniffedKind.Image;
                if (fourCc.SequenceEqual("AVI "u8)) return SniffedKind.Video;
                if (fourCc.SequenceEqual("WAVE"u8)) return SniffedKind.Audio;
            }

            // ISO BMFF (ftyp): HEIC/AVIF/CR3 vs MP4/MOV/M4A
            if (b.Slice(4, 4).SequenceEqual("ftyp"u8))
            {
                var brand = b.Slice(8, 4);
                if (brand.SequenceEqual("crx "u8)) return SniffedKind.CameraRaw;
                if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) ||
                    brand.SequenceEqual("hevc"u8) || brand.SequenceEqual("mif1"u8) ||
                    brand.SequenceEqual("msf1"u8) || brand.SequenceEqual("avif"u8) ||
                    brand.SequenceEqual("avis"u8))
                    return SniffedKind.Image;
                if (brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("M4B "u8))
                    return SniffedKind.Audio;
                return SniffedKind.Video;
            }
        }

        if (b.Length >= 4)
        {
            // JPEG: FF D8 FF
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
                return SniffedKind.Image;

            // GIF87a / GIF89a
            if (b[..4].SequenceEqual("GIF8"u8))
                return SniffedKind.Image;

            // PDF: %PDF
            if (b[..4].SequenceEqual("%PDF"u8))
                return SniffedKind.Document;

            // ZIP / CBZ / EPUB / APK / DOCX: PK\x03\x04 or empty PK\x05\x06
            if (b[0] == 0x50 && b[1] == 0x4B && (b[2] == 0x03 || b[2] == 0x05))
                return SniffedKind.ArchiveZip;

            // MKV / WebM (EBML): 1A 45 DF A3
            if (b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3)
                return SniffedKind.Video;

            // FLAC: fLaC
            if (b[..4].SequenceEqual("fLaC"u8))
                return SniffedKind.Audio;

            // OGG: OggS
            if (b[..4].SequenceEqual("OggS"u8))
                return extension.Equals(".ogv", StringComparison.OrdinalIgnoreCase)
                    ? SniffedKind.Video
                    : SniffedKind.Audio;

            // ROM magic headers: NES, N64, Switch NSP (PFS0), RVZ, WBFS, CISO
            if (b[..4].SequenceEqual("NES\x1A"u8) ||
                b[..4].SequenceEqual("PFS0"u8) ||
                b[..4].SequenceEqual("RVZ\x01"u8) ||
                b[..4].SequenceEqual("WBFS"u8) ||
                b[..4].SequenceEqual("CISO"u8))
                return SniffedKind.Rom;

            uint be32 = BinaryPrimitives.ReadUInt32BigEndian(b[..4]);
            if (be32 is 0x80371240u or 0x37804012u or 0x40123780u) // N64 z64/v64/n64
                return SniffedKind.Rom;

            // TIFF (also base for CR2/NEF/ARW/DNG)
            if ((b[0] == 0x49 && b[1] == 0x49 && b[2] == 0x2A && b[3] == 0x00) ||
                (b[0] == 0x4D && b[1] == 0x4D && b[2] == 0x00 && b[3] == 0x2A))
            {
                return ExifInspector.IsCameraRawExtension(extension)
                    ? SniffedKind.CameraRaw
                    : SniffedKind.Image;
            }

            // ELF binary / AppImage
            if (b[0] == 0x7F && b[1] == (byte)'E' && b[2] == (byte)'L' && b[3] == (byte)'F')
                return SniffedKind.Installer;

            // RPM
            if (b[0] == 0xED && b[1] == 0xAB && b[2] == 0xEE && b[3] == 0xDB)
                return SniffedKind.Installer;

            // Zstandard / XZ / GZIP / BZIP2
            if (be32 == 0x28B52FDDU || (b[0] == 0xFD && b[1] == 0x37 && b[2] == 0x7A && b[3] == 0x58))
                return SniffedKind.ArchiveOther;
        }

        if (b.Length >= 3)
        {
            // MP3 ID3 or MPEG frame sync
            if (b[..3].SequenceEqual("ID3"u8))
                return SniffedKind.Audio;

            // GZIP
            if (b[0] == 0x1F && b[1] == 0x8B)
                return SniffedKind.ArchiveOther;

            // BZIP2
            if (b[0] == 0x42 && b[1] == 0x5A && b[2] == 0x68)
                return SniffedKind.ArchiveOther;

            // BMP
            if (b[0] == 0x42 && b[1] == 0x4D)
                return SniffedKind.Image;

            // Windows PE (MZ)
            if (b[0] == 0x4D && b[1] == 0x5A &&
                (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".msi", StringComparison.OrdinalIgnoreCase)))
                return SniffedKind.Installer;
        }

        return SniffedKind.Unknown;
    }
}
