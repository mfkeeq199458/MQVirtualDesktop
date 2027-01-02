using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace MQVirtualDesktop;

sealed partial class Manager
{
    bool requestingDisplay, pendingDesktops, measureOnly;
    Window? desktopView;
    bool controlling;
    int blankFrames;
    long lastChange;
    string? lastPixels;

    async Task OpenControl(JsonObject host)
    {
        var reply = await HostControl.Send(host, "control");
        var window = (nint)((long?)reply["window"] ?? 0);
        if ((bool?)reply["accepted"] != true || window == 0 ||
            DesktopWindows.GetWindowThreadProcessId(window, out int pid) == 0 || pid != (int?)host["pid"] ||
            !DesktopWindows.IsWindowVisible(window))
            throw new IOException(L.Get("ControlNotVisible"));
        // 仅从仍在前台的管理器交给本轮宿主，用户已切换到其他软件时不抢焦点。
        if (IsActive) DesktopWindows.SetForegroundWindow(window);
    }

    async void ControlClick(object sender, RoutedEventArgs e)
    {
        if (changing || displayedHost is not { } host) return;
        desktopView?.Close();
        ControlDesktop.IsEnabled = false;
        try
        {
            if (!controlling) await OpenControl(host);
            else if ((bool?)(await HostControl.Send(host, "release"))["accepted"] != true)
                throw new IOException(L.Get("HostLost"));
        }
        catch (Exception ex) { if (!closed) Notify(ex.Message); }
        finally { ControlDesktop.IsEnabled = true; RefreshNow(); }
    }

    void OpenDesktop(object sender, RoutedEventArgs e)
    {
        if (connection is not { } current || changing || !ViewDesktop.IsVisible) return;
        if (desktopView != null)
        {
            if (desktopView.WindowState == WindowState.Minimized) desktopView.WindowState = WindowState.Normal;
            desktopView.Activate();
            return;
        }
        var view = new Window
        {
            Owner = this, Icon = Icon, Title = L.Format("DesktopViewTitle", current.Session),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(1100, SystemParameters.WorkArea.Width * .85),
            Height = Math.Min(790, SystemParameters.WorkArea.Height * .85),
            Background = (System.Windows.Media.Brush)Resources["Ink"],
            Content = new TextBlock
            {
                Text = L.Get("WaitingPreview"), Foreground = System.Windows.Media.Brushes.White,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        desktopView = view;
        view.Closed += (_, _) =>
        {
            view.Content = null;
            desktopView = null;
            lastPixels = null;
            blankFrames = 0;
            timer.Interval = StatusInterval;
        };
        view.WindowStyle = WindowStyle.None;
        view.WindowState = WindowState.Maximized;
        view.PreviewKeyDown += (_, key) =>
        {
            if (key.Key is System.Windows.Input.Key.Escape or System.Windows.Input.Key.F11) view.Close();
        };
        view.MouseDoubleClick += (_, _) => view.Close();
        view.Show();
        RefreshNow();
    }

    async Task ReadDesktop(AgentClient client, Window? view)
    {
        try
        {
            var (frame, pixels, blank) = await Task.Run(() =>
            {
                var reply = client.Call(new() { ["op"] = "idle_desktop" }, responseTimeoutMs: 3500);
                if ((bool?)reply["ok"] != true || (string?)reply["jpeg"] is not { } data)
                    throw new IOException(L.Get("DesktopViewError"));
                var image = DecodeFrame(data);
                return (image, data, BlankDesktop(image));
            });
            if (desktopView != view || view?.WindowState == WindowState.Minimized || !ViewDesktop.IsVisible) return;
            blankFrames = blank ? blankFrames + 1 : 0;
            if (blankFrames == 3) SessionLog.Write("preview-blank", connection?.Session);
            if (pixels != lastPixels) lastChange = Environment.TickCount64;
            lastPixels = pixels;
            if (view == null)
            {
                DesktopImage.Source = blankFrames >= 3 ? null : frame;
                DesktopHint.Text = L.Get("BlankFrame");
                DesktopHint.Visibility = blankFrames >= 3 ? Visibility.Visible : Visibility.Collapsed;
                timer.Interval = IdleInterval;
                return;
            }
            view.Title = L.Format("DesktopViewTitle", connection?.Session ?? 0) + "   " + DateTime.Now.ToString("HH:mm:ss") +
                (blankFrames >= 3 ? L.Get("BlankFrame") : Environment.TickCount64 - lastChange >= 15000 ? L.Get("StillFrame") : "");
            if (blankFrames >= 3)
            {
                view.Content = new TextBlock { Text = L.Get("BlankFrame"), Foreground = System.Windows.Media.Brushes.White,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                return;
            }
            if (view.Content is not System.Windows.Controls.Image image)
                view.Content = image = new System.Windows.Controls.Image { Stretch = System.Windows.Media.Stretch.Uniform };
            image.Source = frame;
            timer.Interval = IdleInterval;
        }
        catch
        {
            if (desktopView != view) return;
            SessionLog.Write("preview-failed", connection?.Session);
            if (view == null)
            {
                DesktopImage.Source = null;
                DesktopHint.Text = L.Get("DesktopViewError");
                DesktopHint.Visibility = Visibility.Visible;
                timer.Interval = StatusInterval;
            }
            else { view.Close(); Notify(L.Get("DesktopViewError")); }
        }
    }

    internal static bool BlankDesktop(System.Windows.Media.Imaging.BitmapSource image)
    {
        var sample = new System.Windows.Media.Imaging.TransformedBitmap(image,
            new System.Windows.Media.ScaleTransform(32d / image.PixelWidth, 18d / image.PixelHeight));
        var gray = new System.Windows.Media.Imaging.FormatConvertedBitmap(sample, System.Windows.Media.PixelFormats.Gray8, null, 0);
        var pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);
        return pixels.All(p => p <= 5) || pixels.All(p => p >= 250);
    }

    internal void ConfigureDisplay(JsonObject? state, JsonObject? reply, string status)
    {
        bool cleanup = (bool?)state?["cleanupOnly"] == true || (bool?)reply?["cleanupOnly"] == true;
        bool idle = !cleanup && reply?["tasks"] is JsonArray { Count: 0 };
        pendingDesktops = (int?)reply?["pendingDesktops"] > 0;
        measureOnly = (bool?)reply?["resizing"] == true;
        measuredCanvas = null;
        if (reply != null && state != null)
        {
            if (reply["workWidth"] != null)
            {
                measuredCanvas = L.Format("MeasuredDisplay", state["width"], state["height"], reply["width"], reply["height"],
                    reply["workWidth"], reply["workHeight"], (int)Math.Round(((int?)reply["dpi"] ?? 96) * 100d / 96), reply["capacity"]);
                if (measureOnly) measuredCanvas = L.Get("Measuring");
                else if ((int?)state["width"] != (int?)reply["width"] || (int?)state["height"] != (int?)reply["height"])
                    measuredCanvas += "\n" + L.Get("DisplayApplied");
            }
        }
        if (idle && pendingDesktops) measuredCanvas = L.Get("PendingDesktops");
        DisplayAction.Visibility = idle && pendingDesktops || (status == "DisplayLost" || !cleanup && status is "Connecting" or "SigningIn") && state?["launchId"] != null
            ? Visibility.Visible : Visibility.Collapsed;
        DisplayAction.Content = L.Get(idle && pendingDesktops ? "ReviewDesktops" : status == "DisplayLost" ? "Reconnect" : "CancelLogin");
        ResizeCanvas.Visibility = idle && measureOnly && !pendingDesktops && (bool?)reply?["scaling"] != true ? Visibility.Visible : Visibility.Collapsed;
        ResizeCanvas.IsEnabled = !changing && !requestingDisplay;
    }

    // 每次故障仅自动尝试一次，仍由宿主复核原会话。不会重新登录或重发任务。
    (string Launch, string Operation)? attemptedRecovery;
    void RecoverDisplay()
    {
        if (!IsVisible || changing || requestingDisplay || signingOut || OptionsDrawer.IsVisible ||
            displayedHost is not { } host || (bool?)host["testing"] == true || (bool?)host["cleanupOnly"] == true ||
            (string?)host["launchId"] is not string launch || !HostState.IsAlive(host)) return;
        string? op = pendingDesktops && DisplayAction.IsVisible && Tasks.Items.Count == 0 ? "review" :
            ResizeCanvas.IsVisible && Tasks.Items.Count == 0 ? "measure" : null;
        if (op == null)
        {
            if ((string?)host["state"] == "logged-in" && !measureOnly && !pendingDesktops) attemptedRecovery = null;
            return;
        }
        if (attemptedRecovery == (launch, op)) return;
        attemptedRecovery = (launch, op);
        DisplayCommand(op == "measure" ? ResizeCanvas : DisplayAction, new());
    }

    async void DisplayCommand(object sender, RoutedEventArgs e)
    {
        if (changing || requestingDisplay || displayedHost is not { } host) return;
        if (pendingDesktops && sender == DisplayAction) { Perform("review_desktops"); return; }
        requestingDisplay = true;
        ResizeCanvas.IsEnabled = DisplayAction.IsEnabled = false;
        try
        {
            string op = sender == ResizeCanvas ? "measure" : (string?)host["state"] == "disconnected" ? "reconnect" : "cancel";
            var result = await HostControl.Send(host, op);
            if ((bool?)result["accepted"] != true) throw new IOException(L.Get("HostLost"));
            if (op == "cancel") startingUntil = 0;
            if (op == "measure" && !closed) HeroDetail.Text = L.Get("Measuring");
        }
        catch (Exception ex) { if (!closed) Notify(ex.Message); }
        finally
        {
            requestingDisplay = false;
            ResizeCanvas.IsEnabled = DisplayAction.IsEnabled = true;
            RefreshNow();
        }
    }
}
