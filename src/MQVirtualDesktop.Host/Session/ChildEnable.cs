using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace MQVirtualDesktop;

internal static class ChildEnable
{
    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSEnableChildSessions(bool enable);

    internal static int Run(Func<string> state, Func<bool> valid, Func<bool> ask, Func<int> apply)
    {
        if (!valid() || state() != "ChildSessionsDisabled" || !valid()) return 1;
        if (!ask()) return 2;
        if (!valid() || state() != "ChildSessionsDisabled" || !valid()) return 1;
        int result = apply();
        if (result != 0) return result;
        return valid() && state() == "Available" && valid() ? 0 : 1;
    }

    static bool Confirm()
    {
        var allow = new TaskDialogButton(L.Get("EnableAllow"));
        var cancel = TaskDialogButton.Cancel;
        return TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = "MQ Virtual Desktop", Text = L.Get("EnablePrompt"),
            Buttons = { allow, cancel }, DefaultButton = cancel, AllowCancel = true
        }) == allow;
    }

    internal static int Exclusive(string name, Func<int> request)
    {
        using var gate = new Mutex(true, name, out bool first);
        if (!first) return 1;
        try { return request(); }
        finally { gate.ReleaseMutex(); }
    }

    internal static int Request() => Exclusive(@"Local\MQVirtualDesktop.Enable", () =>
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            using var identity = WindowsIdentity.GetCurrent();
            int session = self.SessionId;
            long stamp = LocalSession.Snapshot(session).Logon;
            string token = Guid.NewGuid().ToString("N");
            using var cancelled = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\MQEnable-" + token);
            int Apply()
            {
                if (WTSEnableChildSessions(true)) return 0;
                if (Marshal.GetLastWin32Error() is not (5 or 1314) ||
                    new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
                if (cancelled.WaitOne(0) || LocalSession.Snapshot(session) != (LocalSession.Phase.Unlocked, stamp)) return 1;
                using var elevated = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                    $"enable-elevated {identity.User!.Value} {session} {stamp} {token}")
                    { UseShellExecute = true, Verb = "runas" });
                if (elevated == null) return 1;
                elevated.WaitForExit();
                return elevated.ExitCode;
            }
            return Attempt(session, stamp, cancelled, Apply);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 2; }
        catch { return 1; }
    });

    // 单独入口同样要求本机确认。命令行参数只能缩小范围，不能代替同意。
    internal static int Elevated(string user, string session, string stamp, string token)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            using var identity = WindowsIdentity.GetCurrent();
            if (!Guid.TryParseExact(token, "N", out _) || user != identity.User?.Value ||
                self.SessionId.ToString() != session || !long.TryParse(stamp, out long logon)) return 1;
            using var cancelled = EventWaitHandle.OpenExisting(@"Local\MQEnable-" + token);
            L.UseHostLanguage(DesktopOptions.Read()?.Language);
            return Attempt(self.SessionId, logon, cancelled, () => WTSEnableChildSessions(true) ? 0 : 1);
        }
        catch { return 1; }
    }

    static int Attempt(int session, long stamp, EventWaitHandle cancelled, Func<int> apply)
    {
        bool Valid() => stamp > 0 && LocalSession.Snapshot(session) == (LocalSession.Phase.Unlocked, stamp)
            && !cancelled.WaitOne(0);
        void Changed(object sender, SessionSwitchEventArgs e)
        {
            try { cancelled.Set(); } catch (ObjectDisposedException) { }
        }
        // 模态确认及 UAC 等待期间，UI 上下文可能延后分发 SessionSwitch。
        using var watcher = new System.Threading.Timer(_ =>
        {
            if (LocalSession.Snapshot(session) != (LocalSession.Phase.Unlocked, stamp))
                try { cancelled.Set(); } catch (ObjectDisposedException) { }
        }, null, 100, 100);
        SystemEvents.SessionSwitch += Changed;
        try { return Run(() => Doctor.Check().State, Valid, Confirm, apply); }
        finally { SystemEvents.SessionSwitch -= Changed; }
    }
}
