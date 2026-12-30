using Microsoft.Win32;

namespace MQVirtualDesktop;

/// <summary>从计算机级应用路径核对已安装的本地程序，不按 PATH 搜索。</summary>
static class InstalledApplications
{
    static string Registered(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.Get("InvalidExe"));
        using var entry = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name);
        string file = (entry?.GetValue("") as string ?? "").Trim('"');
        if (!Path.IsPathFullyQualified(file) || Path.GetPathRoot(file) is not { Length: 3 } ||
            !char.IsAsciiLetter(file[0]) || file[1] != ':' || new DriveInfo(file[..3]).DriveType is not
                (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom) || !File.Exists(file))
            throw new InvalidOperationException(name + " " + L.Get("InvalidExe"));
        return Path.GetFullPath(file);
    }

    // 一体化 WPS 会把两个组件的 App Paths 都注册成 wpsoffice.exe。
    // 只允许这个已知映射及同目录的实际组件，不读取并执行任意文件关联命令。
    internal static string Component(string name, string registration)
    {
        string file = Path.GetFileName(registration);
        if (file.Equals(name, StringComparison.OrdinalIgnoreCase)) return registration;
        if (name is "wps.exe" or "et.exe" && file.Equals("wpsoffice.exe", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Path.GetDirectoryName(registration)!, name);
        throw new InvalidOperationException(name + " " + L.Get("InvalidExe"));
    }

    public static string Executable(string name)
    {
        string path = Registered(name);
        _ = Component(name, path);
        return path;
    }

    public static bool WpsProcess(string? path, string name)
    {
        if (name is not ("wps.exe" or "et.exe") || string.IsNullOrEmpty(path)) return false;
        try
        {
            string registration = Registered(name);
            var module = Component(name, registration);
            return registration.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                module.Equals(path, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
