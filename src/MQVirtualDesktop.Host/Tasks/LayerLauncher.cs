using System.Runtime.InteropServices;
using System.Text;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>将新进程以挂起状态加入区域作业，再恢复执行。只认领作业内的窗口。</summary>
static class LayerLauncher
{
    const uint CreateSuspended = 0x4, CreateNewConsole = 0x10;

    internal static string ProfileArguments(string name, string key, string root, string args) =>
        $"--user-data-dir=\"{Path.Combine(root, "profiles", $"{name}-{key}")}\" --no-first-run {args}";

    // 启动画面可能在最后一次轮询后消失，甚至由同句柄的新窗口接替。
    // 只有响应探测前后都属于原实例，才能报告窗口已经出现或可响应。
    internal static string? ProbeWindow(Guid instance, Func<Guid?> current, Func<bool> responsive)
    {
        if (current() != instance) return null;
        bool ready = responsive();
        if (current() != instance) return null;
        return ready ? "responsive" : "appeared";
    }

    public static (int Pid, string? Note, string State, uint? Active) Launch(Layer layer, string exe, string args, Action guard, Action<int>? launched)
    {
        // 申请区域到执行之间文件可能已变化，启动前再次核对。
        using var verified = LaunchTarget.OpenValidated(exe, out bool console);
        var name = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        if ((name is "chrome" or "msedge" or "brave" or "chromium" or "vivaldi" || IsElectron(exe)) && !LaunchTarget.HasProfileArgument(args))
            args = ProfileArguments(name, layer.Key,
                Common.Testing ? TestSamples.Root(SessionLink.LaunchId) : Common.DataDir, args);

        var before = AppWindows(layer).Select(Containment.Instance).ToHashSet();
        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"WinSta0\Default",
            dwX = layer.Tile.X + 40, dwY = layer.Tile.Y + 40, dwFlags = 0x4 // STARTF_USEPOSITION
        };
        var commandLine = new StringBuilder($"\"{exe}\" {args}".TrimEnd());
        // 默认终端可能把窗口转交给作业外的 Windows Terminal。先将系统控制台宿主加入作业，
        // 再由它直接创建目标进程，保留原参数且不经过命令解释器。
        var application = exe;
        if (console && !name.Equals("conhost", StringComparison.OrdinalIgnoreCase))
        {
            application = Path.Combine(Environment.SystemDirectory, "conhost.exe");
            commandLine.Insert(0, $"\"{application}\" ");
        }
        guard();
        if (!Common.Testing && !LocalSession.Unlocked(SessionLink.Parent))
            throw new InvalidOperationException(L.Get("Unavailable"));
        layer.Actions.Sending();
        if (!CreateProcess(application, commandLine, 0, 0, false, CreateSuspended | CreateNewConsole, 0, null, ref si, out var pi))
            throw new InvalidOperationException(L.Format("LaunchFailed", Path.GetFileName(exe), Marshal.GetLastWin32Error()));

        try
        {
            try
            {
                if (!AssignProcessToJobObject(layer.Job, pi.hProcess)) throw new InvalidOperationException(L.Get("JobBindFailed"));
                // 创建期间可能已强制结束。先加入作业，再检查许可，不能恢复已撤销的启动。
                guard();
                if (ResumeThread(pi.hThread) == uint.MaxValue) throw new InvalidOperationException(L.Get("JobBindFailed"));
            }
            catch
            {
                TerminateProcess(pi.hProcess, 1);
                if (WaitForSingleObject(pi.hProcess, 1000) != 0) layer.ProcessCreated = true;
                throw;
            }

            layer.ProcessCreated = true;
            launched?.Invoke(pi.dwProcessId);
            layer.Actions.Acknowledged();
            // 等待主窗口取代启动画面。只调整本任务的 Z 序，等真正取得输入权再切换焦点。
            long start = Environment.TickCount64, until = start + 6000;
            (nint Handle, Guid Instance) latest = default;
            while (Environment.TickCount64 < until)
            {
                guard();
                var windows = AppWindows(layer);
                var fresh = windows.Select(h => (Handle: h, Instance: Containment.Instance(h)))
                    .FirstOrDefault(w => !before.Contains(w.Instance));
                if (fresh.Handle != 0 && fresh != latest)
                {
                    until = Math.Min(start + 8000, Environment.TickCount64 + 800);
                    if (windows[0] != fresh.Handle && Layers.StartedByLayer(layer, fresh.Handle) &&
                        Containment.Instance(fresh.Handle) == fresh.Instance)
                        SetWindowPos(fresh.Handle, 0, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x4000);
                }
                if (fresh.Handle == 0 && Environment.TickCount64 - start > 3500 && WaitForSingleObject(pi.hProcess, 0) == 0 &&
                    layer.ActiveProcesses == 0)
                    return (pi.dwProcessId, $"{Path.GetFileName(exe)} {L.Get("ExitedNoWindow")}", "exited_or_forwarded", 0);
                latest = fresh;
                Thread.Sleep(200);
            }
            guard();
            var window = latest.Handle == 0 ? null : ProbeWindow(latest.Instance,
                () => AppWindows(layer).Contains(latest.Handle) ? Containment.Instance(latest.Handle) : null,
                () => WindowAccess.Responsive(latest.Handle));
            guard();
            var process = WaitForSingleObject(pi.hProcess, 0);
            var active = layer.ActiveProcesses;
            if (window != null && active > 0)
            {
                layer.PendingFocus = latest;
                return (pi.dwProcessId, null, window, active);
            }
            var state = (process, active) switch
            {
                (0, 0) => "exited_or_forwarded",
                (0, > 0) => "child_running",
                (258, > 0) => "process_started", // WAIT_TIMEOUT，启动进程仍在运行。
                _ => "unknown"
            };
            return (pi.dwProcessId, $"{Path.GetFileName(exe)} {L.Get("NoOwnedWindow")}", state, active);
        }
        finally
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    // Electron 程序的资源可能位于版本子目录中。
    static bool IsElectron(string exe)
    {
        var home = Path.GetDirectoryName(exe) ?? "";
        try
        {
            return Directory.EnumerateDirectories(home, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                .Prepend(home).Select(d => Path.Combine(d, "resources"))
                .Any(r => File.Exists(Path.Combine(r, "app.asar")) || Directory.Exists(Path.Combine(r, "app")));
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string? app, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string? cwd,
        ref STARTUPINFO startup, out PROCESS_INFORMATION info);

    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, int code);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr thread);
}
