using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>独立 Win32 Desktop 对照，只在零任务的自建测试子会话内创建和切换本轮桌面。</summary>
static class DesktopProbe
{
    static readonly Color Marker = Color.FromArgb(38, 153, 119), Overlay = Color.FromArgb(209, 121, 65);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint CreateDesktop(string name, nint device, nint mode, int flags, uint access, nint security);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] static extern bool SwitchDesktop(nint desktop);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool PrintWindow(nint window, nint dc, uint flags);

    public static string SampleRdp(nint control, int width, int height)
    {
        var candidates = new List<nint> { control };
        EnumChildWindows(control, (h, _) =>
        {
            if (GetWindowThreadProcessId(h, out int pid) != 0 && pid == Environment.ProcessId &&
                IsWindowVisible(h) && FrameOf(h).Width >= 600) candidates.Add(h);
            return true;
        }, 0);
        var results = new HashSet<string>();
        foreach (var h in candidates.Take(10))
        {
            using var sample = Render(h);
            var state = sample == null ? "missing" : CompareRdp(sample, width, height);
            if (state == "marker") return state;
            results.Add(state);
        }
        return string.Join(",", results.Order());
    }

    internal static string CompareRdp(Bitmap sample, int width, int height)
    {
        if (width <= 300 || height <= 220) return "missing";
        string main = Compare(sample, new(sample.Width / 2, sample.Height / 2), Marker);
        if (main != "marker") return main;
        var popup = new Point(180 * sample.Width / width, 150 * sample.Height / height);
        return Compare(sample, popup, Overlay) == "marker" ? "marker" : "partial";
    }

    // 只检查自建纯色测试窗口和宿主自己的 RDP 控件；图像不保存、不传出。
    static Bitmap? Render(nint window)
    {
        var rect = FrameOf(window);
        if (rect.Width <= 0 || rect.Height <= 0 || rect.Width > 4096 || rect.Height > 4096) return null;
        var picture = new Bitmap(rect.Width, rect.Height);
        try
        {
            bool printed;
            using (var g = Graphics.FromImage(picture))
            {
                var dc = g.GetHdc();
                try { printed = PrintWindow(window, dc, 2); }
                finally { g.ReleaseHdc(dc); }
            }
            if (printed && FrameOf(window) == rect) return picture;
            picture.Dispose();
            return null;
        }
        catch { picture.Dispose(); throw; }
    }

    internal static string Compare(Bitmap sample, Point at, Color expected)
    {
        var color = sample.GetPixel(at.X, at.Y);
        if (Math.Abs(color.R - expected.R) + Math.Abs(color.G - expected.G) + Math.Abs(color.B - expected.B) < 15)
            return "marker";
        return color.R + color.G + color.B < 10 ? "blank" : "different";
    }

    // 异步打印只触碰单窗临时位图。超时后丢弃迟到结果，不能覆盖合成图中的其他窗口。
    internal static string Composite(Bitmap image, Rectangle bounds, Color expected, Task<Bitmap?> print, int timeout = 650)
    {
        bool ready;
        try { ready = print.Wait(timeout); }
        catch (AggregateException) { return "missing"; }
        if (!ready)
        {
            _ = print.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result?.Dispose();
                else _ = t.Exception;
            }, TaskScheduler.Default);
            return "timeout";
        }
        using var sample = print.Result;
        if (sample == null || sample.Size != bounds.Size ||
            !new Rectangle(Point.Empty, image.Size).Contains(bounds)) return "missing";
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.DrawImageUnscaled(sample, bounds.Location);
        }
        return Compare(sample, new(sample.Width / 2, sample.Height / 2), expected);
    }

    public static int Run(string launch)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected || !Agent.InAgentSession() || !Common.Testing ||
            (string?)Common.State.Read()?["launchId"] != launch || Layers.InputDesktopName() != "Default") return 2;
        var original = GetThreadDesktop(GetCurrentThreadId());
        if (DesktopName(original) != "Default") return 2;
        string label = "MQProbe-" + Guid.NewGuid().ToString("N");
        var desk = CreateDesktop(label, 0, 0, 0, 0x1ff, 0);
        if (desk == 0) return 3;
        var ready = new TaskCompletionSource<(nint Main, nint Popup)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            if (!SetThreadDesktop(desk) || DesktopName(GetThreadDesktop(GetCurrentThreadId())) != label) { ready.SetResult(default); return; }
            using var window = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Marker,
                StartPosition = FormStartPosition.Manual, Bounds = Screen.PrimaryScreen!.Bounds, ShowInTaskbar = false };
            using var popup = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Overlay,
                StartPosition = FormStartPosition.Manual, Bounds = new(60, 80, 240, 140), ShowInTaskbar = false };
            using var timer = new System.Windows.Forms.Timer { Interval = 40 };
            timer.Tick += (_, _) => { if (stop.IsSet) window.Close(); };
            window.Shown += (_, _) =>
            {
                window.Refresh();
                popup.Show(window);
                popup.Refresh();
                ready.SetResult((window.Handle, popup.Handle));
                timer.Start();
            };
            Application.Run(window);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        bool switched = false;
        try
        {
            if (!ready.Task.Wait(1800)) return 4;
            var (hwnd, popup) = ready.Task.Result;
            if (hwnd == 0 || popup == 0 || GetWindow(popup, 4) != hwnd) return 4;
            var tid = GetWindowThreadProcessId(hwnd, out int pid);
            if (pid != Environment.ProcessId || DesktopName(GetThreadDesktop(tid)) != label || Layers.InputDesktopName() != "Default")
                return 5;
            // 仅合成本轮创建的窗口。每窗单独限时，明确报告缺失、黑帧和超时。
            Thread.Sleep(150);
            var windows = new JsonArray();
            var screen = Screen.PrimaryScreen!.Bounds;
            using var composite = new Bitmap(screen.Width, screen.Height);
            var centers = new List<(Point Center, Color Expected)>();
            foreach (var (owned, expected) in new[] { (hwnd, Marker), (popup, Overlay) })
            {
                bool Mine() => GetWindowThreadProcessId(owned, out int owner) == tid && owner == Environment.ProcessId;
                if (!Mine()) return 5;
                var bounds = FrameOf(owned);
                if (!screen.Contains(bounds) || bounds.Width <= 0 || bounds.Height <= 0) return 5;
                var print = Task.Run(() => Mine() && FrameOf(owned) == bounds ? Render(owned) : null);
                windows.Add(Composite(composite, bounds, expected, print));
                centers.Add((new(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), expected));
            }
            var combined = new JsonArray(centers.Select(c => (JsonNode)Compare(composite, c.Center, c.Expected)).ToArray());
            if (GetWindow(popup, 4) != hwnd || GetWindowThreadProcessId(popup, out var owner) != tid ||
                owner != Environment.ProcessId) return 5;
            if (Layers.InputDesktopName() != "Default" || !SwitchDesktop(desk)) return 6;
            switched = true;
            if (Layers.InputDesktopName() != label || DesktopName(GetThreadDesktop(tid)) != label) return 7;
            Console.WriteLine(new JsonObject { ["desktop"] = label, ["hidden"] = windows, ["composite"] = combined, ["threadMatched"] = true, ["physicalInput"] = false,
                ["inputMatched"] = true }.ToJsonString());
            Console.Out.Flush();
            // 管道失联也必须恢复原输入桌面。绝不在未识别的安全桌面上强制切换。
            Task.Run(Console.ReadLine).Wait(2600);
        }
        finally
        {
            if (switched && Layers.InputDesktopName() == label) SwitchDesktop(original);
            stop.Set();
            thread.Join(750);
            CloseDesktop(desk);
        }
        return Layers.InputDesktopName() == "Default" ? 0 : 8;
    }

    static Process? probe;
    static string? probeDesktop;
    public static JsonObject Begin()
    {
        if (!Common.Testing || probe != null) throw new InvalidOperationException(L.Get("Unavailable"));
        Layers.BeginEnd();
        try
        {
            probe = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "desktop-probe " + SessionLink.LaunchId)
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
            })!;
            var line = probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            var report = JsonNode.Parse(line ?? throw new IOException(L.Get("WorkerSilent")))!.AsObject();
            probeDesktop = (string)report["desktop"]!;
            report.Remove("desktop");
            return report;
        }
        catch { if (probe == null) Layers.CancelEnd(); else Finish(); throw; }
    }

    public static bool Finish()
    {
        if (!Common.Testing || probe == null) return false;
        try
        {
            bool confirmed = !probe.HasExited && probeDesktop != null && Layers.InputDesktopName() == probeDesktop;
            probe.StandardInput.Close();
            if (!probe.WaitForExit(3800) || Layers.InputDesktopName() != "Default") return false;
            Layers.CancelEnd();
            return confirmed && probe.ExitCode == 0;
        }
        finally { probe.Dispose(); probe = null; probeDesktop = null; }
    }
}
