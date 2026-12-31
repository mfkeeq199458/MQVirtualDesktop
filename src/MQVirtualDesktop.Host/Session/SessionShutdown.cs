using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>在任务已清空的前提下复核注销目标。用于自动验收和旧协议，人工注销独立执行。</summary>
static class SessionShutdown
{
    static readonly Lock Transitions = new();
    static volatile string state = "idle";
    static volatile string? reason;
    static int attempt;
    internal static (string Phase, int Attempt, string? Reason, bool Awaiting) Snapshot()
    {
        lock (Transitions) return (State, attempt, state == "cancelled" ? reason : null, AwaitingResult);
    }

    // 后台复查失败只传递固定原因。外窗名称只在人工检查的直接应答中出现，不写入状态文件。
    internal static string Notice(string? code) => L.Get(code switch
    {
        "window" => "EndNewWindow", "enumeration" => "CannotEnumerate", "ownership" => "EndOwnership",
        "system" => "EndRejected", "veto" => "EndVeto", _ => "EndCancelled"
    });

    internal static bool IsNotice(string? message) => message != null &&
        (message == L.Get("EndCancelled") || message == L.Get("EndNewWindow") || message == L.Get("CannotEnumerate") ||
        message == L.Get("EndOwnership") || message == L.Get("EndRejected") || message == L.Get("EndVeto"));

    sealed class Blocked(string code, string message) : InvalidOperationException(message)
    {
        public string Code { get; } = code;
    }
    static volatile bool submitted;
    static long requestedAt;
    internal static bool AwaitingResult => state == "checking" || submitted;
    public static string State
    {
        get
        {
            var phase = state;
            return phase == "requested" && Environment.TickCount64 - Interlocked.Read(ref requestedAt) >= 15000 ? "unknown" : phase;
        }
    }

    // 本地回执未知时不能再发一次注销。只在尚未发出或系统明确取消后允许恢复分配。
    internal static bool MayReopen(bool issued, bool verified) => !issued && verified;
    public static void Revalidate()
    {
        lock (Transitions) if (state == "unknown" && !submitted) Cancel(reason);
    }
    static bool Owns(int parent, int session, int host)
    {
        using var self = Process.GetCurrentProcess();
        var owner = Common.State.Read();
        return session == self.SessionId && session != parent && HostState.IsAlive(owner) &&
            (int?)owner?["childSession"] == session && (int?)owner?["parentSession"] == parent &&
            (int?)owner?["pid"] == host && host == SessionLink.HostPid &&
            (long?)owner?["started"] == SessionLink.HostStarted && (string?)owner?["launchId"] == SessionLink.LaunchId &&
            (int?)owner?["agentPid"] == self.Id && (long?)owner?["agentStarted"] == self.StartTime.ToUniversalTime().Ticks &&
            (int?)owner?["connection"] == SessionLink.Connection && SessionLink.Available;
    }

    static bool Current(int parent, int generation) =>
        generation == SessionLink.Connection && Owns(parent, SessionLink.Session, SessionLink.HostPid) &&
        generation == SessionLink.Connection;

    static void RequireOwner(JsonObject q, int parent, int generation)
    {
        if ((int?)q["expectedSession"] != SessionLink.Session || (int?)q["hostPid"] != SessionLink.HostPid ||
            !Current(parent, generation))
            throw new Blocked("ownership", L.Get("OwnershipUnknown"));
    }

    // 只检查当前目标，不切换或移除桌面，也不提交系统请求。检查结果不充当注销授权。
    public static JsonObject Review(JsonObject q, int parent, int generation)
    {
        RequireOwner(q, parent, generation);
        EnsureIdle(false);
        RequireOwner(q, parent, generation);
        return new() { ["idle"] = true, ["pendingDesktops"] = VirtualWorkspace.PendingCount };
    }

    // 由 Router 在零任务状态下先关闭分配。枚举和系统注销不持有任务表锁。
    public static JsonObject Request(JsonObject q, int parentSession, int generation, ShutdownTrial? trial = null)
    {
        void CheckIdle()
        {
            using var window = trial?.BeforeScan();
            EnsureIdle(trial?.EnumerationFailed == true);
        }
        try
        {
            RequireOwner(q, parentSession, generation);
            CheckIdle();
            VirtualWorkspace.Recheck(generation);
            if (VirtualWorkspace.PendingCount != 0) throw new InvalidOperationException(L.Get("PendingDesktops"));
            int request;
            lock (Transitions)
            {
                reason = null;
                state = "checking";
                request = ++attempt;
            }
            void Submit()
            {
                try
                {
                    Thread.Sleep(180);
                    CheckIdle();
                    if (!LocalSession.Unlocked(parentSession) || !Current(parentSession, generation)) { Cancel("ownership"); return; }
                    lock (Transitions)
                    {
                        Interlocked.Exchange(ref requestedAt, Environment.TickCount64);
                        submitted = true;
                        state = "requested";
                    }
                    if (!(trial?.Submit() ?? ExitWindowsEx(0, 0))) Cancelled("system");
                }
                catch (Blocked refusal) { Cancel(refusal.Code); }
                catch { Cancel(); }
            }
            if (trial != null)
            {
                Submit();
                return trial.Report();
            }
            new Thread(Submit) { IsBackground = true }.Start();
            return new JsonObject { ["shutdown"] = "checking", ["shutdownAttempt"] = request };
        }
        catch
        {
            // 首次检查的具体错误由当前管理管道直接报告。
            Cancel();
            throw;
        }
    }

    static void Cancel(string? code = null)
    {
        lock (Transitions)
        {
            reason = code;
            try
            {
                if (MayReopen(submitted, Owns(SessionLink.Parent, SessionLink.Session, SessionLink.HostPid)))
                {
                    state = "cancelled";
                    Layers.CancelEnd();
                    return;
                }
            }
            catch { }
            state = "unknown";
        }
    }

    internal static void Cancelled(string code = "veto")
    {
        lock (Transitions)
        {
            if (state != "requested" || !submitted) return;
            submitted = false;
            Cancel(code);
        }
    }

    sealed class ShutdownWindow : NativeWindow
    {
        public ShutdownWindow() => CreateHandle(new CreateParams());
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0016 && m.WParam == 0) Cancelled();
            base.WndProc(ref m);
        }
    }

    public static void Listen()
    {
        var thread = new Thread(() =>
        {
            var listener = new ShutdownWindow();
            Application.Run();
            GC.KeepAlive(listener);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    // 无标题的可见窗口同样可能包含工作。只有系统目录中已知的外壳窗口可放行。
    internal static string? SignOutBlocker(nint h, bool shrinking = false)
    {
        if (!IsWindowVisible(h)) return null;
        int pid = RequirePid(h);
        var cls = ClassOf(h);
        if (cls.Length == 0 || RequirePid(h) != pid) throw new InvalidOperationException(L.Get("CannotEnumerate"));
        using var p = Process.GetProcessById(pid);
        bool shell = p.ProcessName switch
        {
            "explorer" => cls is "Shell_TrayWnd" or "Progman" or "WorkerW" or "Button"
                or "DummyDWMListenerWindow" or "EdgeUiInputTopWndClass" ||
                cls == "ApplicationFrameWindow" && (shrinking ? VirtualWorkspace.CurrentShellFrame(h) : VirtualWorkspace.EmptyCurrentShellFrame(h)),
            "TextInputHost" or "SearchApp" or "StartMenuExperienceHost" or "ShellExperienceHost" => cls == "Windows.UI.Core.CoreWindow",
            "ctfmon" => cls is "CiceroUIWndFrame" or "IME",
            _ => false
        };
        if (shell && p.MainModule?.FileName is string path &&
            ShellPath(p.ProcessName, path, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return null;
        return p.ProcessName + " / " + cls;
    }

    internal static bool ShellPath(string name, string path, string windows)
    {
        if (string.IsNullOrEmpty(windows)) return false;
        string file = Path.GetFullPath(path);
        const StringComparison ignore = StringComparison.OrdinalIgnoreCase;
        return name switch
        {
            "explorer" => file.Equals(Path.Combine(windows, "explorer.exe"), ignore),
            "ctfmon" => file.Equals(Path.Combine(windows, "System32", "ctfmon.exe"), ignore),
            "ShellExperienceHost" => file.Equals(Path.Combine(windows, "SystemApps",
                "ShellExperienceHost_cw5n1h2txyewy", "ShellExperienceHost.exe"), ignore),
            "TextInputHost" or "SearchApp" or "StartMenuExperienceHost" =>
                file.StartsWith(Path.Combine(windows, "SystemApps") + Path.DirectorySeparatorChar, ignore) &&
                Path.GetFileName(file).Equals(name + ".exe", ignore),
            _ => false
        };
    }

    internal static bool ClearForShrink()
    {
        try { EnsureIdle(false, shrinking: true); return true; }
        catch { return false; }
    }

    static void EnsureIdle(bool enumerationFailed, bool shrinking = false)
    {
        var blockers = new HashSet<string>();
        bool clear = EnumWindows((h, _) =>
        {
            try
            {
                if (SignOutBlocker(h, shrinking) is string blocker) blockers.Add(blocker);
                return true;
            }
            catch { return false; }
        }, 0);
        if (!clear || enumerationFailed) throw new Blocked("enumeration", L.Get("CannotEnumerate"));
        if (blockers.Count > 0) throw new Blocked("window", L.Get("NotIdle") + string.Join(", ", blockers));
    }

    [DllImport("user32.dll")] static extern bool ExitWindowsEx(uint flags, uint reason);
}
