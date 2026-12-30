using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Drawing.Point;

namespace MQVirtualDesktop;

sealed partial class Takeover
{
    sealed record Gesture(string Id, string Button, string Modifiers, int Count, List<Point> Path);
    readonly DispatcherTimer clickTimer = new() { Interval = TimeSpan.FromMilliseconds(SystemInformation.DoubleClickTime) };
    PreviewImage? visibleFrame;
    Gesture? gesture;
    JsonObject? pendingClick;
    int generation;

    Point? Pixel(MouseEventArgs e) => visibleFrame == null ? null :
        ToPixel(View.RenderSize, new(visibleFrame.Pixels.PixelWidth, visibleFrame.Pixels.PixelHeight), e.GetPosition(View));

    static string Held(ModifierKeys keys) => string.Join("+",
        new[] { (ModifierKeys.Control, "ctrl"), (ModifierKeys.Shift, "shift"), (ModifierKeys.Alt, "alt") }
            .Where(k => (keys & k.Item1) != 0).Select(k => k.Item2));

    void ForgetGesture()
    {
        clickTimer.Stop();
        gesture = null;
        pendingClick = null;
        if (View.IsMouseCaptured) View.ReleaseMouseCapture();
    }

    void FlushClick()
    {
        var command = pendingClick;
        ForgetGesture();
        if (command != null) Submit(command);
    }

    void PointAt(object sender, MouseEventArgs e)
    {
        if (!active || sending || gesture != null || visibleFrame?.Observation is not { } id || Pixel(e) is not Point p ||
            (Keyboard.Modifiers & ModifierKeys.Windows) != 0) return;
        e.Handled = true;
        if (e is MouseWheelEventArgs { Delta: not 0 } wheel)
        {
            if (pendingClick != null) { FlushClick(); return; }
            bool horizontal = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            Submit(new() { ["op"] = "scroll", ["observation"] = id, ["x"] = p.X, ["y"] = p.Y,
                ["direction"] = horizontal ? wheel.Delta > 0 ? "left" : "right" : wheel.Delta > 0 ? "up" : "down",
                ["amount"] = Math.Clamp(Math.Abs(wheel.Delta) / SystemInformation.MouseWheelScrollDelta, 1, 30) });
        }
        else if (e is MouseButtonEventArgs { ChangedButton: MouseButton.Left or MouseButton.Right or MouseButton.Middle } button)
        {
            string which = button.ChangedButton.ToString().ToLowerInvariant();
            bool twice = button.ClickCount == 2 && (string?)pendingClick?["button"] == which &&
                (string?)pendingClick?["observation"] == id;
            if (pendingClick != null && !twice) { FlushClick(); return; }
            ForgetGesture();
            View.Focus();
            if (!View.CaptureMouse()) return;
            gesture = new(id, which, Held(Keyboard.Modifiers), twice ? 2 : 1, [p]);
        }
    }

    void TracePointer(object sender, MouseEventArgs e)
    {
        if (gesture is not { } current) return;
        if (Pixel(e) is not Point p) { ForgetGesture(); return; }
        var path = current.Path;
        if (Math.Abs(path[^1].X - p.X) < 4 && Math.Abs(path[^1].Y - p.Y) < 4) return;
        // 超长轨迹保留起点与末端，在发送前按原始顺序等距抽样。
        if (path.Count >= ToolLimits.DragPoints)
            for (int i = path.Count - 1; i > 0; i -= 2) path.RemoveAt(i);
        path.Add(p);
    }

    void EndPointer(object sender, MouseButtonEventArgs e)
    {
        if (gesture is not { } current || !current.Button.Equals(e.ChangedButton.ToString(), StringComparison.OrdinalIgnoreCase)) return;
        e.Handled = true;
        TracePointer(sender, e);
        if (gesture == null) return;
        var last = Pixel(e);
        ForgetGesture();
        if (last == null || !active || sending) return;
        var command = new JsonObject { ["observation"] = current.Id, ["button"] = current.Button, ["modifiers"] = current.Modifiers };
        if (current.Path.Count > 1)
        {
            current.Path[^1] = last.Value;
            command["op"] = "drag";
            command["path"] = new JsonArray(current.Path.Select(p => (JsonNode)new JsonArray(p.X, p.Y)).ToArray());
            Submit(command);
            return;
        }
        command["op"] = "click";
        command["x"] = current.Path[0].X;
        command["y"] = current.Path[0].Y;
        command["count"] = current.Count;
        if (current.Count == 2) Submit(command);
        else
        {
            // 等系统双击窗口结束后才发单击，避免双击被执行成三次。
            pendingClick = command;
            clickTimer.Start();
        }
    }

    // 只有用户点中接管图片后才转发这些组合；密码输入框、主桌面和系统快捷键不受影响。
    internal static string? Chord(Key key, ModifierKeys modifiers)
    {
        if (modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift) &&
            key is Key.A or Key.C or Key.X or Key.V or Key.Z or Key.Y or Key.S or Key.F or
                Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
            return Held(modifiers) + "+" + key.ToString().ToLowerInvariant();
        if (modifiers == ModifierKeys.Shift && key == Key.Tab) return "shift+tab";
        return null;
    }

    void PictureKey(object sender, KeyEventArgs e)
    {
        if (Chord(e.Key, Keyboard.Modifiers) is not string keys) return;
        e.Handled = true;
        if (!e.IsRepeat && gesture == null && pendingClick == null) Submit(new() { ["op"] = "key", ["keys"] = keys });
    }

    void ReleaseControl()
    {
        Interlocked.Increment(ref generation);
        monitor.Stop();
        timer.Stop();
        Confirmation.Cancel();
        ForgetGesture();
        active = false;
        pipe.Dispose();
        visibleFrame = null;
        View.Source = null;
        Entry.Clear();
        Request.Text = "";
        Help.Visibility = Visibility.Collapsed;
        Status.Text = L.Get("Unavailable");
        Inputs.IsEnabled = ReturnTask.IsEnabled = false;
        Prompt.Visibility = Retry.Visibility = Visibility.Visible;
        Note.Text = L.Get("LeavePaused");
    }
}
