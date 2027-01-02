using System.Reflection.PortableExecutable;

namespace MQVirtualDesktop;

// 管理器的快捷启动和自启动记录。MCP 显式启动不依赖这些记录。
internal static partial class AllowedApps
{
    internal sealed partial record Item(string Exe, bool Auto = false)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal string? BlockName { get; init; }
    }

    internal static Item Registered(string exe)
    {
        var item = AppLists.Read().Allow.SingleOrDefault(i => string.Equals(i.Exe, exe, StringComparison.OrdinalIgnoreCase));
        return item ?? throw new InvalidOperationException(L.Get("AppMissing"));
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

    internal static void Validate(string exe)
    {
        using var file = OpenValidated(exe);
    }

    // 创建进程时保持文件只读打开，避免校验后被改写。
    internal static FileStream OpenValidated(string exe) => OpenValidated(exe, out _);

    internal static FileStream OpenValidated(string exe, out bool console)
    {
        // 在任何文件读取前排除 UNC、设备路径和映射网络盘。
        var root = Path.GetPathRoot(exe);
        if (!Path.IsPathFullyQualified(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            exe.Contains('"') || root is not { Length: 3 } ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom) ||
            exe.AsSpan(2).Contains(':')) throw new ArgumentException(L.Get("InvalidExe"));
        try
        {
            Local(Path.GetDirectoryName(exe.Replace('/', '\\'))!);
            if ((File.GetAttributes(exe) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new ArgumentException();
            var file = File.OpenRead(exe);
            try
            {
                using (var reader = new PEReader(file, PEStreamOptions.LeaveOpen))
                {
                    var headers = reader.PEHeaders;
                    if (headers.IsDll || !headers.IsExe || headers.PEHeader?.Subsystem is not (Subsystem.WindowsGui or Subsystem.WindowsCui))
                        throw new BadImageFormatException();
                    console = headers.PEHeader.Subsystem == Subsystem.WindowsCui;
                }
                file.Position = 0;
                return file;
            }
            catch { file.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ArgumentException(L.Get("InvalidExe"), ex);
        }
    }
}
