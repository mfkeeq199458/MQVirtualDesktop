using System.Security.Cryptography;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MQVirtualDesktop;

// 管理器的快捷启动和自启动记录。MCP 显式启动不依赖这些记录。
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
                file.Position = 0; // 自启动校验必须散列完整文件。
                return file;
            }
            catch { file.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ArgumentException(L.Get("InvalidExe"), ex);
        }
    }

    internal static bool HasProfileArgument(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        // argv[0] 的引号规则与后续参数不同，补上程序名后按 Windows 规则拆分。
        nint argv = CommandLineToArgvW("app.exe " + args, out int count);
        if (argv == 0) throw new ArgumentException(L.Get("InvalidToolArgs"));
        try
        {
            bool found = false;
            for (int i = 1; i < count; i++)
            {
                string arg = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
                if (arg == "--") break;
                var match = System.Text.RegularExpressions.Regex.Match(arg, @"\A(?:--?|/)user-data-dir(?=[=:]|\z)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                if (!match.Success) continue;
                if (arg.Length <= match.Length || arg[match.Length] != '=' || string.IsNullOrWhiteSpace(arg[(match.Length + 1)..]))
                    throw new ArgumentException(L.Get("InvalidToolArgs"));
                found = true;
            }
            return found;
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern nint CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);
}
