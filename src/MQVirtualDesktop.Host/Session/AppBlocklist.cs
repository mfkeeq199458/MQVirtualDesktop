using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MQVirtualDesktop;

static class AppBlocklist
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    internal static bool Matches(HashSet<string> names, int parent, int child, int session, string name) =>
        child > 0 && child != parent && session == child && names.Contains(name);

    internal static void Enforce(HashSet<string> names, int parent, int child, int pid, Func<bool> sameLogin)
    {
        try
        {
            // 只申请查询和结束权限。复核期间持有同一个句柄，避免 PID 被复用。
            const uint queryLimitedInformation = 0x1000, terminate = 0x0001;
            using var handle = OpenProcess(queryLimitedInformation | terminate, false, pid);
            if (handle.IsInvalid || !IsProcessCritical(handle, out bool critical))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (critical) return;
            using var app = Process.GetProcessById(pid);
            string name = app.ProcessName;
            if (!Matches(names, parent, child, app.SessionId, name) || !sameLogin()) return;
            if (!TerminateProcess(handle, 1))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            SessionLog.Write("blocked-stop-requested", child, name, pid);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            SessionLog.Write("blocked-stop-failed", child, pid: pid);
        }
    }
}
