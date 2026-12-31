using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

static class Program
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    static int Main(string[] args)
    {
        // 采用 Per-Monitor V2，坐标统一为子会话物理像素。
        SetProcessDpiAwarenessContext(new IntPtr(-4));

        Application.EnableVisualStyles();
        if (args is ["enable-child-sessions"])
        {
            L.UseHostLanguage(DesktopOptions.Read()?.Language);
            return ChildEnable.Request();
        }
        if (args is ["enable-elevated", var user, var session, var stamp, var token])
            return ChildEnable.Elevated(user, session, stamp, token);
        bool mcpHost = args is ["mcp-host"];
        if (mcpHost)
        {
            var options = DesktopOptions.Read() ?? new();
            args = options.Rotation && VirtualWorkspace.Supported
                ? ["host", "--skip-startup", "--adaptive", "--rotation"]
                : ["host", "--skip-startup", "--adaptive"];
        }
        if (args.Length == 0 || args[0] is "manage" or "host" or "emergency-signout")
            L.UseHostLanguage(DesktopOptions.Read()?.Language);
        switch (args.FirstOrDefault())
        {
            case "emergency-signout" when args.Length == 1: return EmergencySignOut.Show();
            case "check-layout":
                // 不显示窗口，不触发登录或接管。
                return DeskWindow.CheckLayout();
            case null:
            case "manage":
                var application = new System.Windows.Application();
                var manager = args is [_, var instance, var key, var receipt] &&
                    Guid.TryParseExact(instance, "N", out _) && Guid.TryParseExact(key, "N", out _) &&
                    Guid.TryParseExact(receipt, "N", out _) ? new Manager(instance, key, receipt) :
                    new Manager(entry: args.Length == 0 ? "open" : args.ElementAtOrDefault(1) ?? "restore");
                application.Run(manager);
                return 0;
            case "worker": return AutomationWorker.Run();
            case "reader": return ReadWorker.Run(args is [_, "--preview"]);
            case "folder-view" when args is [_, var instanceId, var task, var folder]:
                return FolderWindow.Run(instanceId, task, folder);
            case "desktop-probe" when args is [_, var launch]: return DesktopProbe.Run(launch);
            case "fixture":
                if (!Agent.InAgentSession() || !Common.Testing) return 2;
                if (args is [_, "launcher"])
                {
                    using var child = System.Diagnostics.Process.Start(Application.ExecutablePath, "fixture delayed");
                    return child == null ? 1 : 0;
                }
                if (args is [_, "delayed"]) Thread.Sleep(7600);
                return TestFixture.Run(args.ElementAtOrDefault(1) == "second", args.ElementAtOrDefault(1) == "rotation");
            case "test-recover" when args is [_, var previous]: return AgentStartup.RecoverTest(previous) ? 0 : 1;
            case "check-test-credential": return SignInStore.CheckTemporaryEntry() ? 0 : 1;
            case "check-login-timeout": return AgentWait.CheckTimeout();
            case "check-guards": return GuardChecks.Run();
            case "test-host":
            case "host":
                Common.Testing = args[0] == "test-host";
                if (AgentStartup.Mode(args, Common.Testing) is not { } startupMode) return 2;
                Common.State.Adaptive = Common.Testing ? args.Contains("--test-adaptive") : args.Contains("--adaptive");
                Canvas canvas;
                if (Common.State.Adaptive)
                {
                    try { canvas = Common.Testing ? (args.Contains("--rotation") ? new Canvas("auto", 3840, 2160) : new Canvas("auto", 1920, 1080)) : (DesktopOptions.Read() ?? new()).Initial(); }
                    catch (InvalidOperationException) { return 2; }
                }
                else canvas = Canvas.For(args.Contains("--single") ? "single" : args.Contains("--dual") ? "dual" : "quad");
                Common.State.StartRotation = args.Contains("--rotation");
                Common.State.StartExclusive = !Common.State.Adaptive && !Common.State.StartRotation && (args.Contains("--exclusive") || canvas.Name == "single");
                if (new AgentStartup().Pending) return 5;
                if (Common.State.StartRotation && !VirtualWorkspace.Supported) return 6;
                if (!LocalSession.CurrentUnlocked()) return 8;
                if (!Common.WTSIsChildSessionsEnabled(out var enabled) || !enabled) return 4;
                using (var single = new Mutex(true, Common.HostMutex, out var first))
                {
                    if (!first) return 3;
                    using var seat = new Mutex(false, Common.SeatMutex);
                    bool owned;
                    try { owned = seat.WaitOne(0); }
                    catch (AbandonedMutexException) { owned = true; }
                    if (!owned || !Common.NoChild() || HostState.IsAlive(Common.State.Read()) || AgentClient.Reachable(150))
                    {
                        if (owned) seat.ReleaseMutex();
                        return 3;
                    }

                    try
                    {
                        using var witnesses = Common.Testing && !args.Contains("--targeted-once") && args.Contains("--cancel-ready")
                            ? new StartupWitness(Common.State.LaunchId, true) : null;
                        using var host = new HostForm(canvas.Width, canvas.Height,
                            Common.Testing ? null : args.ElementAtOrDefault(1), startupMode == AgentStartup.StartupMode.Skip,
                            startupMode == AgentStartup.StartupMode.Select, args.Contains("--targeted-once"),
                            args.FirstOrDefault(a => a is "--cancel-ready" or "--cancel-submitted"), mcpHost: mcpHost);
                        Application.Run(host);
                    }
                    finally { seat.ReleaseMutex(); }
                }
                return 0;
            case "agent" when args is [_, var test, "--test-script" or "--test-run"] && Guid.TryParseExact(test, "N", out _):
                return Agent.Run(test, args[2]);
            case "agent" when args is [_, var id] && Guid.TryParseExact(id, "N", out _):
                return Agent.Run(id);
            default:
                return 2;
        }
    }
}
