using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>仅接受本机 Codex 启动的 stdio，通过宿主元数据绑定对话。模型参数不得指定所有者。</summary>
sealed class CodexBinding
{
    Guid? pinned;

    public string Require(JsonObject parameters)
    {
        if (!string.Equals(ParentName(), "codex", StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact((string?)parameters["_meta"]?["threadId"], "D", out var id)
            || id == Guid.Empty || pinned.HasValue && pinned.Value != id)
            throw new InvalidOperationException(L.Get("ThreadRequired"));
        pinned = id;
        return id.ToString("N");
    }

    // PROCESS_BASIC_INFORMATION 最后一个指针为父进程 ID。拒绝已退出或 PID 已复用的父进程。
    internal static string? ParentName()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var info = new IntPtr[6];
            if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
                NtQueryInformationProcess(self.Handle, 0, info, IntPtr.Size * info.Length, out _) != 0) return null;
            using var parent = Process.GetProcessById(info[5].ToInt32());
            return parent.SessionId == self.SessionId && parent.StartTime <= self.StartTime ? parent.ProcessName : null;
        }
        catch { return null; }
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int kind, [Out] IntPtr[] info, int size, out int returned);
}
