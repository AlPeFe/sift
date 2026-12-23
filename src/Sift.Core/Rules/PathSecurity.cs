using System.Runtime.InteropServices;
using System.Text;

namespace Sift.Core.Rules;

/// <summary>
/// Central security helpers: regular-file validation (anti-symlink/FIFO),
/// path traversal confinement, owner-only Unix permissions, terminal ANSI sanitization,
/// and systemd unit escaping.
/// </summary>
public static partial class PathSecurity
{
    private const uint S_IFMT = 0xF000;
    private const uint S_IFREG = 0x8000;

    /// <summary>
    /// Returns true ONLY if <paramref name="path"/> is an existing regular file
    /// (explicitly rejects symlinks, directories, FIFOs, sockets, and block/char devices).
    /// </summary>
    public static bool IsRegularFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            return false;

        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
                return false;

            var attrs = info.Attributes;
            if ((int)attrs == -1)
                return false;

            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return false;

            if (OperatingSystem.IsLinux())
            {
                // Verify via lstat that st_mode is strictly S_IFREG (blocks FIFOs and Unix sockets which can hang File.OpenRead!)
                if (TryGetLinuxFileMode(path, out uint mode))
                {
                    return (mode & S_IFMT) == S_IFREG;
                }
            }

            return info.Exists;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Ensures <paramref name="relativeTargetFolder"/> stays strictly confined within <paramref name="rootDirectory"/>.
    /// Rejects path traversal (..), rooted escapes, and NUL characters.
    /// </summary>
    public static string ResolveConfinedDirectory(string rootDirectory, string relativeTargetFolder)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || rootDirectory.Contains('\0'))
            throw new ArgumentException("Invalid root directory.", nameof(rootDirectory));

        if (relativeTargetFolder.Contains('\0'))
            throw new UnauthorizedAccessException("Target folder contains NUL character.");

        if (Path.IsPathRooted(relativeTargetFolder))
            throw new UnauthorizedAccessException($"Target folder must be relative, got: {relativeTargetFolder}");

        var rootFull = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(rootFull, relativeTargetFolder))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!string.Equals(combined, rootFull, StringComparison.Ordinal) &&
            !combined.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Path traversal blocked: '{relativeTargetFolder}' escapes root '{rootFull}'.");
        }

        // Also ensure no existing subdirectory segment between rootFull and combined is a symlink
        if (!string.Equals(combined, rootFull, StringComparison.Ordinal))
        {
            var rel = Path.GetRelativePath(rootFull, combined);
            var walk = rootFull;
            foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                walk = Path.Combine(walk, part);
                if (Directory.Exists(walk) || File.Exists(walk))
                {
                    var di = new DirectoryInfo(walk);
                    if (di.LinkTarget is not null || (di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new UnauthorizedAccessException(
                            $"Symlink directory escape blocked at '{walk}'.");
                    }
                }
            }
        }

        return combined;
    }

    public static void SetOwnerOnlyFilePermissions(string filePath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        try
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Ignore on filesystems that don't support POSIX modes (e.g. FAT32/exFAT)
        }
    }

    public static void SetOwnerOnlyDirectoryPermissions(string dirPath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        try
        {
            File.SetUnixFileMode(dirPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // Ignore on non-POSIX filesystems
        }
    }

    /// <summary>
    /// Strips ASCII/C1 control characters (including ANSI ESC sequences and CR/LF)
    /// to prevent terminal escape injection from untrusted filenames.
    /// </summary>
    public static string SanitizeForTerminal(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        bool needsClean = false;
        foreach (char c in text)
        {
            if (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F))
            {
                needsClean = true;
                break;
            }
        }

        if (!needsClean) return text;

        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F))
                sb.Append('?');
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Escapes a path for systemd unit directives (PathChanged=, WorkingDirectory=, ExecStart=).
    /// Rejects CR/LF/NUL injection and escapes specifiers (%) and quotes.
    /// </summary>
    public static string EscapeSystemdValue(string value)
    {
        if (value.Contains('\n') || value.Contains('\r') || value.Contains('\0'))
            throw new ArgumentException("Path contains illegal newline or NUL character for systemd unit.");

        return value.Replace("%", "%%", StringComparison.Ordinal);
    }

    public static string EscapeSystemdExecArg(string arg)
    {
        var safe = EscapeSystemdValue(arg)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{safe}\"";
    }

    // Minimal Linux x86_64 statx wrapper (portable across modern glibc >= 2.28 without struct stat ABI mismatch)
    private const int AT_FDCWD = -100;
    private const int AT_SYMLINK_NOFOLLOW = 0x100;
    private const uint STATX_TYPE = 0x0001u;

    [StructLayout(LayoutKind.Sequential)]
    private struct StatxTimestamp
    {
        public long tv_sec;
        public uint tv_nsec;
        public int __reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct StatxBuf
    {
        public uint stx_mask;
        public uint stx_blksize;
        public ulong stx_attributes;
        public uint stx_nlink;
        public uint stx_uid;
        public uint stx_gid;
        public ushort stx_mode;
        public ushort __spare0;
        public ulong stx_ino;
        public ulong stx_size;
        public ulong stx_blocks;
        public ulong stx_attributes_mask;
        public StatxTimestamp stx_atime;
        public StatxTimestamp stx_btime;
        public StatxTimestamp stx_ctime;
        public StatxTimestamp stx_mtime;
        public uint stx_rdev_major;
        public uint stx_rdev_minor;
        public uint stx_dev_major;
        public uint stx_dev_minor;
        public ulong stx_mnt_id;
        public uint stx_dio_mem_align;
        public uint stx_dio_offset_align;
        public fixed ulong __spare3[12];
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int Statx(int dirfd, string pathname, int flags, uint mask, StatxBuf* statxbuf);

    private static unsafe bool TryGetLinuxFileMode(string path, out uint mode)
    {
        mode = 0;
        try
        {
            StatxBuf buf = default;
            if (Statx(AT_FDCWD, path, AT_SYMLINK_NOFOLLOW, STATX_TYPE, &buf) == 0)
            {
                mode = buf.stx_mode;
                return true;
            }
        }
        catch
        {
            // Fallback to managed checks if statx is unavailable
        }
        return false;
    }
}
