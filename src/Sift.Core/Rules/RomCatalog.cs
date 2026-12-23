using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;

namespace Sift.Core.Rules;

public enum IsoKind
{
    Unknown,
    ConsoleRom,
    OsInstaller
}

public readonly record struct IsoInspection(IsoKind Kind, string? Console, string Reason);

public static class RomCatalog
{
    private static readonly FrozenDictionary<string, string> ExtensionToConsole =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Nintendo Switch
            [".nsp"] = "Switch",
            [".xci"] = "Switch",
            [".nsz"] = "Switch",
            [".xcz"] = "Switch",
            [".nro"] = "Switch",

            // Nintendo 3DS
            [".3ds"] = "3DS",
            [".cia"] = "3DS",
            [".cci"] = "3DS",
            [".cxi"] = "3DS",
            [".3dsx"] = "3DS",

            // Nintendo DS / DSi
            [".nds"] = "NDS",
            [".dsi"] = "NDS",

            // Game Boy / Advance
            [".gba"] = "GBA",
            [".gb"] = "GB-GBC",
            [".gbc"] = "GB-GBC",

            // NES / SNES / N64
            [".nes"] = "NES",
            [".fds"] = "NES",
            [".sfc"] = "SNES",
            [".smc"] = "SNES",
            [".n64"] = "N64",
            [".z64"] = "N64",
            [".v64"] = "N64",

            // GameCube / Wii / Wii U
            [".rvz"] = "GameCube-Wii",
            [".wbfs"] = "GameCube-Wii",
            [".gcm"] = "GameCube-Wii",
            [".gcz"] = "GameCube-Wii",
            [".wia"] = "GameCube-Wii",
            [".wad"] = "GameCube-Wii",
            [".wux"] = "WiiU",
            [".wud"] = "WiiU",
            [".wua"] = "WiiU",

            // PlayStation / PSP / Vita
            [".chd"] = "Disc-CHD",
            [".cso"] = "PSP",
            [".pbp"] = "PSP-PSX",
            [".vpk"] = "PSVita",

            // Sega
            [".md"] = "MegaDrive",
            [".gen"] = "MegaDrive",
            [".smd"] = "MegaDrive",
            [".sms"] = "MasterSystem",
            [".gg"] = "GameGear",
            [".32x"] = "Sega32X",
            [".gdi"] = "Dreamcast",
            [".cdi"] = "Dreamcast",

            // Retro / Handheld / Patches
            [".pce"] = "PCEngine",
            [".ws"] = "WonderSwan",
            [".wsc"] = "WonderSwan",
            [".ngp"] = "NeoGeoPocket",
            [".ngc"] = "NeoGeoPocket",
            [".a26"] = "Atari",
            [".a78"] = "Atari",
            [".lnx"] = "Atari",
            [".rom"] = "Retro",
            [".ips"] = "Patches",
            [".bps"] = "Patches",
            [".xdelta"] = "Patches",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] OsIsoKeywords =
    [
        "ubuntu", "debian", "fedora", "archlinux", "cachyos", "manjaro", "mint", "nixos",
        "opensuse", "kali", "proxmox", "truenas", "windows", "win10", "win11", "win-xp", "winxp",
        "grtmpvol", "sp2", "sp3", "ventoy", "memtest", "gparted", "clonezilla", "systemrescue",
        "tails", "pop-os", "bazzite"
    ];

    /// <summary>
    /// Fast binary ISO header inspection reading only small fixed sectors (0x0000, 0x8000, 0x8800).
    /// Identifies GameCube, Wii, PS1/PS2, PSP, and El Torito bootable OS installers without relying on filename.
    /// </summary>
    public static IsoInspection InspectIsoFile(string filePath)
    {
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.RandomAccess);

            Span<byte> buf = stackalloc byte[64];
            if (fs.Read(buf) >= 32)
            {
                // Wii magic at 0x18: 5D 1C 9E A3
                if (BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(0x18, 4)) == 0x5D1C9EA3u)
                    return new IsoInspection(IsoKind.ConsoleRom, "GameCube-Wii", "Wii ISO header");

                // GameCube magic at 0x1C: C2 33 9F 3D
                if (BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(0x1C, 4)) == 0xC2339F3Du)
                    return new IsoInspection(IsoKind.ConsoleRom, "GameCube-Wii", "GameCube ISO header");
            }

            // ISO9660 Primary Volume Descriptor at sector 16 (0x8000)
            if (fs.Length >= 0x8800)
            {
                Span<byte> pvd = stackalloc byte[2048];
                fs.Position = 0x8000;
                if (fs.Read(pvd) == 2048 && pvd[0] == 1 && pvd.Slice(1, 5).SequenceEqual("CD001"u8))
                {
                    var sysId = Encoding.ASCII.GetString(pvd.Slice(8, 32)).Trim();
                    var volId = Encoding.ASCII.GetString(pvd.Slice(40, 32)).Trim();
                    var pubId = Encoding.ASCII.GetString(pvd.Slice(318, 128)).Trim();
                    var appId = Encoding.ASCII.GetString(pvd.Slice(574, 128)).Trim();

                    if (sysId.Contains("PSP GAME", StringComparison.OrdinalIgnoreCase))
                        return new IsoInspection(IsoKind.ConsoleRom, "PSP", "PSP ISO9660 header");

                    if (sysId.Contains("PLAYSTATION", StringComparison.OrdinalIgnoreCase))
                        return new IsoInspection(IsoKind.ConsoleRom, "PlayStation", "PlayStation ISO9660 header");

                    if (sysId.Contains("SEGA", StringComparison.OrdinalIgnoreCase) ||
                        volId.Contains("DREAMCAST", StringComparison.OrdinalIgnoreCase))
                        return new IsoInspection(IsoKind.ConsoleRom, "Sega", "Sega ISO9660 header");

                    var combinedMeta = $"{sysId} {volId} {pubId} {appId}";
                    if (combinedMeta.Contains("MICROSOFT", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("CDIMAGE", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("OSCDIMG", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("LINUX", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("ISOLINUX", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("GRUB", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("UBUNTU", StringComparison.OrdinalIgnoreCase) ||
                        combinedMeta.Contains("DEBIAN", StringComparison.OrdinalIgnoreCase))
                    {
                        return new IsoInspection(IsoKind.OsInstaller, null, $"OS ISO header ({volId})");
                    }

                    // Check sector 17 (0x8800) for El Torito PC boot record (Windows/Linux installer ISOs)
                    if (fs.Length >= 0x9000)
                    {
                        Span<byte> boot = stackalloc byte[128];
                        fs.Position = 0x8800;
                        if (fs.Read(boot) >= 64 && boot[0] == 0 && boot.Slice(1, 5).SequenceEqual("CD001"u8))
                        {
                            var bootSys = Encoding.ASCII.GetString(boot.Slice(7, 32));
                            if (bootSys.Contains("EL TORITO", StringComparison.OrdinalIgnoreCase))
                                return new IsoInspection(IsoKind.OsInstaller, null, $"El Torito bootable OS ISO ({volId})");
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall back to filename heuristics
        }

        if (IsOsInstallerIso(filePath))
            return new IsoInspection(IsoKind.OsInstaller, null, "OS installer ISO filename");

        if (TryGetConsole(filePath, out var console))
            return new IsoInspection(IsoKind.ConsoleRom, console, $"ROM ISO filename ({console})");

        return new IsoInspection(IsoKind.Unknown, null, "Unrecognized ISO");
    }

    public static bool TryGetConsole(string fileNameOrPath, out string console)
    {
        var ext = Path.GetExtension(fileNameOrPath);
        if (string.IsNullOrEmpty(ext))
        {
            console = "";
            return false;
        }

        // Guard against README.md being mistaken for MegaDrive (.md)
        if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            console = "";
            return false;
        }

        if (ExtensionToConsole.TryGetValue(ext, out var found))
        {
            console = found;
            return true;
        }

        // .iso is ambiguous: OS installer ISO vs console disc image
        if (ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
        {
            var nameLower = Path.GetFileNameWithoutExtension(fileNameOrPath).ToLowerInvariant();
            foreach (var kw in OsIsoKeywords)
            {
                if (nameLower.Contains(kw, StringComparison.Ordinal))
                {
                    console = "";
                    return false;
                }
            }

            // Common ROM naming conventions (No-Intro / Redump region tags)
            if (nameLower.Contains("(usa)", StringComparison.Ordinal) ||
                nameLower.Contains("(europe)", StringComparison.Ordinal) ||
                nameLower.Contains("(japan)", StringComparison.Ordinal) ||
                nameLower.Contains("(world)", StringComparison.Ordinal) ||
                nameLower.Contains("(en,", StringComparison.Ordinal) ||
                nameLower.Contains("ps2", StringComparison.Ordinal) ||
                nameLower.Contains("psp", StringComparison.Ordinal) ||
                nameLower.Contains("wii", StringComparison.Ordinal) ||
                nameLower.Contains("gamecube", StringComparison.Ordinal))
            {
                console = "Disc-ISO";
                return true;
            }
        }

        console = "";
        return false;
    }

    public static bool IsOsInstallerIso(string fileNameOrPath)
    {
        if (!Path.GetExtension(fileNameOrPath).Equals(".iso", StringComparison.OrdinalIgnoreCase))
            return false;

        var nameLower = Path.GetFileNameWithoutExtension(fileNameOrPath).ToLowerInvariant();
        foreach (var kw in OsIsoKeywords)
        {
            if (nameLower.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
