using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>只有首轮宿主可续期或开启新一代连接。输入锁内只读代次，不回调任务表。</summary>
static class SessionLink
{
    static readonly Lock Gate = new();
    static int current;
    static long until, silenceUntil;
    static string? frozenKeys;
    static volatile bool initialized;
    static readonly System.Threading.Timer Watchdog = new(_ => CheckLease());
    public static string LaunchId { get; private set; } = "";
    public static int HostPid { get; private set; }
    public static long HostStarted { get; private set; }
    public static int Session { get; private set; }
    public static int Parent { get; private set; }
    public static bool CleanupOnly { get; private set; }
    public static int Connection => Volatile.Read(ref current);
    static volatile SessionFence fence = new();
    static bool Leased => Environment.TickCount64 < Interlocked.Read(ref until);
    public static bool Available => !initialized || fence.Open && Leased;
    static long firstFrame, started;
    public static long FirstFrame => Interlocked.Read(ref firstFrame);
    public static void SawFrame()
    {
        Interlocked.CompareExchange(ref firstFrame, Math.Max(1, Environment.TickCount64 - started), 0);
    }

    const int LeaseMs = 6000;
    internal const int BeatTimeoutMs = 2000;

    // 宿主与代理位于同机，共用系统单调时钟。排队和检查耗时都不能计入新的可操作时间。
    internal static long Renew(long expires, long observed, long now)
    {
        if (now >= expires) throw new InvalidOperationException(L.Get("ConnectionChanged"));
        return Math.Max(expires, Expiration(observed, now));
    }

    static long Expiration(long observed, long now)
    {
        if (observed <= 0 || observed > now || now - observed >= BeatTimeoutMs)
            throw new InvalidOperationException(L.Get("ConnectionChanged"));
        return checked(observed + LeaseMs);
    }

    public static void Initialize(string launch, int host, long start, int parent, int session)
    {
        LaunchId = launch;
        HostPid = host;
        HostStarted = start;
        Parent = parent;
        Session = session;
        started = Environment.TickCount64;
        initialized = true;
        Watchdog.Change(500, 500);
    }

    public static void Require(int generation)
    {
        var permit = fence;
        if (initialized && generation == Connection && Leased && !permit.Observe(LocalSession.Snapshot(Parent).State))
            throw new InvalidOperationException(L.Get("ParentLocked"));
        if (!Available || permit != fence || generation != Connection) throw new InvalidOperationException(L.Get("ConnectionChanged"));
    }

    static void CheckLease()
    {
        lock (Gate)
        {
            if (until == 0) return;
            if (Leased && HostStillAlive()) return;
            Freeze();
        }
    }

    static bool HostStillAlive()
    {
        try
        {
            using var host = Process.GetProcessById(HostPid);
            return !host.HasExited && host.SessionId == Parent && host.StartTime.ToUniversalTime().Ticks == HostStarted;
        }
        catch { return false; }
    }

    static string Keys() => string.Join(",", Layers.List().Select(x => (string)x!).Order(StringComparer.Ordinal));

    static void Freeze(bool forLock = false)
    {
        long prior = Interlocked.Exchange(ref until, 0);
        if (prior != 0) Router.PauseAll(forLock && (fence.Open || fence.LockOnly) && prior > Environment.TickCount64);
        Layers.SetDesktopControl(false);
        frozenKeys ??= Router.FrozenKeys();
    }

    public static void CheckDesktop()
    {
        if (Layers.InputDesktopName() != "Default") throw new InvalidOperationException(L.Get("DesktopBusy"));
        using var probe = new Bitmap(8, 8);
        using var g = Graphics.FromImage(probe);
        g.CopyFromScreen(0, 0, 0, 0, probe.Size);
        Layers.VerifyDisplay();
    }

    public static JsonObject Handle(string op, int generation, JsonObject q)
    {
        // 只在自建测试会话中令来自原宿主的监测管道失去应答。迟到的心跳绝不能再续期。
        if (Common.Testing && op is "host_beat" or "host_freeze" or "host_check" &&
            Environment.TickCount64 < Interlocked.Read(ref silenceUntil))
        {
            Thread.Sleep(2500);
            throw new TimeoutException();
        }
        lock (Gate)
        {
            if (generation < current || generation < 1 || !HostStillAlive() ||
                (int?)q["hostPid"] != HostPid || (long?)q["hostStarted"] != HostStarted ||
                (int?)q["session"] != Session || (int?)q["parent"] != Parent)
                throw new InvalidOperationException(L.Get("VerifyLink"));
            JsonObject? probe = null;
            bool scaleRejected = false;
            switch (op)
            {
                case "host_freeze":
                    if (generation != current) throw new InvalidOperationException(L.Get("ConnectionChanged"));
                    Freeze((bool?)q["forLock"] == true);
                    break;
                case "host_check":
                    if (current != 0 && frozenKeys == null) Freeze();
                    break;
                case "host_open":
                    if (generation <= current || SessionShutdown.AwaitingResult || current != 0 && (frozenKeys == null ||
                        (string?)q["keys"] != frozenKeys || Router.FrozenKeys() != frozenKeys))
                        throw new InvalidOperationException(L.Get("VerifyLink"));
                    // 取消了登录或清理失败的会话只能核查和注销，重接也不能恢复任务权限。
                    CleanupOnly |= (bool?)q["cleanupOnly"] == true;
                    if (!LocalSession.Unlocked(Parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
                    CheckDesktop();
                    long expires = 0;
                    void ConfirmOpen()
                    {
                        var login = LocalSession.Snapshot(Parent);
                        if (login.State != LocalSession.Phase.Unlocked ||
                            current > 0 && q["restore"] != null && (!fence.Open && !fence.LockOnly ||
                            login.Logon <= 0 || login.Logon != (long?)q["parentLogon"] ||
                            LocalSession.Snapshot(Session) is not { State: LocalSession.Phase.Unlocked, Logon: > 0 } child ||
                            child.Logon != (long?)q["childLogon"]))
                            throw new InvalidOperationException(L.Get("VerifyLink"));
                        expires = Expiration((long?)q["observed"] ?? 0, Environment.TickCount64);
                    }
                    if (q["restore"] is JsonObject uses && !CleanupOnly && current > 0 && generation == current + 1)
                        Router.RestoreLocked(uses, current, ConfirmOpen);
                    else ConfirmOpen();
                    fence = new();
                    Volatile.Write(ref current, generation);
                    frozenKeys = null;
                    Interlocked.Exchange(ref until, expires);
                    break;
                case "host_beat":
                    Require(generation);
                    if (Layers.InputDesktopName() != "Default") throw new InvalidOperationException(L.Get("DesktopBusy"));
                    Layers.VerifyDisplay();
                    Interlocked.Exchange(ref until, Renew(until, (long?)q["observed"] ?? 0, Environment.TickCount64));
                    SessionShutdown.Revalidate();
                    break;
                case "host_test_silence" when Common.Testing:
                    Require(generation);
                    Interlocked.Exchange(ref silenceUntil, Environment.TickCount64 + 8200);
                    break;
                case "host_probe" when Common.Testing:
                    Require(generation);
                    probe = DesktopProbe.Begin();
                    break;
                case "host_probe_end" when Common.Testing:
                    probe = new JsonObject { ["restored"] = DesktopProbe.Finish() };
                    break;
                case "host_control" or "host_release" when !Common.Testing && !CleanupOnly:
                    Require(generation);
                    Layers.SetDesktopControl(op == "host_control");
                    break;
                case "host_scale_sample" or "host_scale_finish" or "host_scale_restore" when !CleanupOnly:
                    Require(generation);
                    scaleRejected = !Layers.CheckAdaptive((int)q["revision"]!, op != "host_scale_sample", op == "host_scale_restore");
                    break;
                case "host_resize" or "host_remeasure" when !CleanupOnly:
                    Require(generation);
                    Layers.BeginResize((int)q["revision"]!, op == "host_remeasure");
                    break;
                case "host_sample" when !CleanupOnly:
                    Require(generation);
                    Layers.SampleResize((int)q["revision"]!);
                    break;
                case "host_measure" when !CleanupOnly:
                    Require(generation);
                    Layers.FinishResize((int)q["revision"]!);
                    break;
                default: throw new InvalidOperationException(L.Get("Unavailable"));
            }
            using var self = Process.GetCurrentProcess();
            var shutdown = SessionShutdown.Snapshot();
            var result = new JsonObject
            {
                ["launchId"] = LaunchId, ["hostPid"] = HostPid, ["hostStarted"] = HostStarted, ["parent"] = Parent,
                ["session"] = Session, ["pid"] = self.Id, ["started"] = self.StartTime.ToUniversalTime().Ticks,
                ["cleanupOnly"] = CleanupOnly, ["connection"] = current, ["keys"] = Available || current == 0 ? Keys() : frozenKeys, ["available"] = Available,
                ["firstFrame"] = FirstFrame, ["shutdown"] = shutdown.Phase, ["awaitingSignOut"] = shutdown.Awaiting,
                ["width"] = Layers.Display.Width, ["height"] = Layers.Display.Height, ["resizing"] = Layers.Resizing
            };
            if (op == "host_beat")
            {
                Layers.OfferChange(result, (bool?)q["scaleIdle"] == true);
                result["requests"] = Router.OpenRequests();
                if (!Common.Testing) result["cleanupState"] = Router.CleanupState();
                result["shutdownReason"] = shutdown.Reason;
                result["shutdownAttempt"] = shutdown.Attempt;
            }
            if (op == "host_check") result["stable"] = frozenKeys != null && frozenKeys == Router.FrozenKeys();
            if (scaleRejected) result["scaleRejected"] = true;
            if (probe != null) result["probe"] = probe;
            return result;
        }
    }
}
