using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>复用真实零任务、身份和窗口枚举路径。验收探针只记录是否会提交，永远不调用系统注销。</summary>
sealed class ShutdownTrial
{
    readonly string stage;
    int scans, issued, created;

    internal ShutdownTrial(string? stage)
    {
        if (!Common.Testing || stage is not ("first" or "second" or "enumeration" or "late_enumeration" or "veto" or "rejected"))
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        this.stage = stage;
    }

    internal bool EnumerationFailed => stage == "enumeration" || stage == "late_enumeration" && scans == 2;

    internal IDisposable? BeforeScan()
    {
        scans++;
        if (stage == "first" && scans == 1 || stage == "second" && scans == 2)
        {
            var window = new Blocker();
            created++;
            return window;
        }
        return null;
    }

    internal bool Submit()
    {
        issued++;
        if (stage == "rejected") return false;
        SessionShutdown.Cancelled();
        return true;
    }

    internal JsonObject Report()
    {
        var status = SessionShutdown.Snapshot();
        return new()
        {
            ["scans"] = scans, ["created"] = created, ["issued"] = issued, ["shutdown"] = status.Phase,
            ["shutdownAttempt"] = status.Attempt, ["shutdownReason"] = status.Reason
        };
    }

    sealed class Blocker : IDisposable
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern nint CreateWindowEx(uint ex, string name, string text, uint style, int x, int y,
            int width, int height, nint owner, nint menu, nint instance, nint param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(nint window);

        readonly nint handle;
        public Blocker()
        {
            handle = CreateWindowEx(0x08000080, "STATIC", "", 0x90000000, 120, 120, 60, 45, 0, 0, 0, 0);
            if (handle == 0) throw new InvalidOperationException(L.Get("CreateFailed"));
        }
        public void Dispose() => DestroyWindow(handle);
    }
}
