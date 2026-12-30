using System.Security.Cryptography;
using System.Text.Json;

namespace MQVirtualDesktop;

// 客户端在登录前检查目标，代理在创建进程前独立复查。
internal static partial class AllowedApps
{
    internal sealed partial record Item(string Exe, string Hash, bool Auto = false);

    static string FileName => Path.Combine(Common.DataDir, "allowed-apps.json");

    internal static Item[] Read()
    {
        if (!File.Exists(FileName)) return [];
        if (new FileInfo(FileName).Length > 65536) throw new InvalidDataException(L.Get("AppChanged"));
        Item[]? items;
        try { items = JsonSerializer.Deserialize<Item[]>(File.ReadAllBytes(FileName)); }
        catch (JsonException e) { throw new InvalidDataException(L.Get("AppChanged"), e); }
        if (items == null || items.Any(i => i == null || string.IsNullOrWhiteSpace(i.Exe) || string.IsNullOrWhiteSpace(i.Hash)))
            throw new InvalidDataException(L.Get("AppChanged"));
        return items;
    }

    internal static Item Registered(string exe)
    {
        var item = Read().SingleOrDefault(i => string.Equals(i.Exe, exe, StringComparison.OrdinalIgnoreCase));
        return item ?? throw new InvalidOperationException(L.Get("AppMissing"));
    }

    internal static void CheckHash(Item item, FileStream file)
    {
        if (Convert.ToHexString(SHA256.HashData(file)) != item.Hash)
            throw new InvalidOperationException(L.Get("AppChanged"));
    }
}

static class LaunchTarget
{
    internal static string Local(string path, string? within = null)
    {
        // 先拒绝设备、UNC 和网络盘。逐段核验，不能先穿过目录联接再检查最后一级。
        string? Resolve()
        {
            if (path.Length is < 3 or > ToolLimits.FolderCharacters || !char.IsAsciiLetter(path[0]) ||
                path[1] != ':' || path[2] != '\\' || path.AsSpan(2).IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                path.AsSpan(2).Contains(':')) return null;
            if (within != null && Path.TrimEndingDirectorySeparator(path) != within &&
                !path.StartsWith(Path.EndsInDirectorySeparator(within) ? within : within + "\\", StringComparison.Ordinal))
                return null;
            var part = path[..3];
            if (new DriveInfo(part).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom))
                return null;
            foreach (var name in path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name.EndsWith(' ') || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return null;
                part = Path.Combine(part, name);
                if ((File.GetAttributes(part) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return null;
            }
            // Windows 临时目录常含 8.3 短名。逐段排除链接和相对分量后再展开，避免与 Shell 的长路径不一致。
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(part));
            if (full.Length > ToolLimits.FolderCharacters || within != null && full != within &&
                !full.StartsWith(Path.EndsInDirectorySeparator(within) ? within : within + "\\", StringComparison.Ordinal))
                return null;
            return Directory.Exists(full) ? full : null;
        }
        try { if (Resolve() is string full) return full; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        throw new ArgumentException(L.Get("InvalidFolder"));
    }

    internal static void Validate(string exe, string? args)
    {
        // 在任何文件读取前排除 UNC、设备路径和映射网络盘。
        var root = Path.GetPathRoot(exe);
        if (!Path.IsPathFullyQualified(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            exe.Contains('"') || HasProfileArgument(args) || root is not { Length: 3 } ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom) ||
            !File.Exists(exe))
            throw new ArgumentException(L.Get("InvalidExe"));
        if (!IsGuiProgram(exe)) throw new ArgumentException(L.Get("GuiOnly"));
    }

    internal static bool HasProfileArgument(string? args)
    {
        var plain = (args ?? "").Replace("\"", "", StringComparison.Ordinal);
        return System.Text.RegularExpressions.Regex.IsMatch(plain, @"(?:^|\s)(?:--?|/)user-data-dir(?:[=:\s]|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    /// <summary>只接受能确认是 Windows GUI 子系统的程序。文件损坏或读取失败时拒绝启动。</summary>
    internal static bool IsGuiProgram(string exe)
    {
        try
        {
            using var file = File.OpenRead(exe);
            using var reader = new System.Reflection.PortableExecutable.PEReader(file);
            return reader.PEHeaders.PEHeader?.Subsystem == System.Reflection.PortableExecutable.Subsystem.WindowsGui &&
                !reader.PEHeaders.IsDll;
        }
        catch { return false; }
    }
}
