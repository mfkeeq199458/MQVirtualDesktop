using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Drawing.Point;

namespace MQVirtualDesktop;

/// <summary>只向持有接管权的管道发送人工输入。关闭窗口释放接管权，默认继续暂停。</summary>
sealed partial class Takeover : DeskWindow, IDisposable
{
    AgentClient pipe;
    readonly string? launchId;
    readonly int connection;
    internal int? ControlVersion { get; private set; }
    readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromMilliseconds(750) };
    bool checkingControl;
    readonly PreviewRate rate = new(33);
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly string key;
    readonly int session;
    readonly bool canResume, privateView;
    readonly string? requestId;
    const int AcquireTimeoutMs = 5000;
    Task frame = Task.CompletedTask;
    bool active, sending, exitRequested;
    volatile bool closed;

    public Takeover(string key, int session, string label, string? request, bool canResume, string? requestId = null,
        bool privateView = false, string? launchId = null, int connection = 0)
    {
        this.launchId = launchId;
        this.connection = connection;
        pipe = new(launchId, connection);
        this.requestId = requestId;
        this.privateView = privateView;
        this.key = key;
        this.session = session;
        this.canResume = canResume;
        InitializeComponent();
        Title = L.Get(privateView ? "PrivateControl" : "Takeover") + "  ·  " + label;
        Entry.MaxLength = ToolLimits.TypeCharacters;
        if (request != null)
        {
            Help.Visibility = Visibility.Visible;
            Request.Text = L.Format("RequestText", request);
        }
        if (!canResume) ReturnTask.Visibility = Visibility.Collapsed;
        View.LostMouseCapture += (_, _) => { if (gesture != null) ForgetGesture(); };
        clickTimer.Tick += (_, _) => FlushClick();
        Deactivated += (_, _) => ForgetGesture();
        monitor.Tick += CheckControl;
        timer.Tick += (_, _) => { if (!sending && gesture == null && pendingClick == null && frame.IsCompleted) frame = UpdateView(); };
        ContentRendered += (_, _) => frame = UpdateView();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Confirmation.Cancel();
                ReleaseControl();
            }
        };
        Closing += (_, e) =>
        {
            if (sending)
            {
                e.Cancel = true;
                exitRequested = true;
                Confirmation.Cancel();
                ReleaseControl();
            }
        };
        Closed += (_, _) => Dispose();
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        ReleaseControl();
    }

    internal static bool SameSession(JsonObject status, int session) =>
        (bool?)status["ok"] == true && (bool?)status["available"] == true && (int?)status["session"] == session;

    internal static bool StillOwned(JsonObject status, string key, int session, int version, bool privateView)
    {
        var row = status["tasks"]?.AsArray().FirstOrDefault(t => (string?)t?["key"] == key);
        return SameSession(status, session) && (int?)row?["version"] == version && (bool?)row["paused"] == true &&
            (bool?)row["manual"] == true && (bool?)row["private"] == privateView;
    }

    // 拖动尚未松手、等待交还确认或提交输入时会暂停刷新，不让旧画面一直留在已失去接管权的窗口。
    async void CheckControl(object? sender, EventArgs e)
    {
        if (closed || !active || checkingControl || ControlVersion is not int version ||
            !sending && gesture == null && pendingClick == null && frame.IsCompleted) return;
        checkingControl = true;
        int current = generation;
        try
        {
            using var client = new AgentClient(launchId, connection);
            var status = await Task.Run(() => client.Call(new() { ["op"] = "ping" }, 500, 1500));
            if (!StillOwned(status, key, session, version, privateView)) throw new IOException();
        }
        catch
        {
            if (!closed && current == generation) ReleaseControl();
        }
        finally { checkingControl = false; }
    }

    internal static Point? ToPixel(System.Windows.Size box, System.Windows.Size image, System.Windows.Point click)
    {
        if (box.Width <= 0 || box.Height <= 0 || image.Width <= 0 || image.Height <= 0) return null;
        double scale = Math.Min(box.Width / image.Width, box.Height / image.Height);
        double x = (click.X - (box.Width - image.Width * scale) / 2) / scale;
        double y = (click.Y - (box.Height - image.Height * scale) / 2) / scale;
        return x >= 0 && x < image.Width && y >= 0 && y < image.Height ? new Point((int)x, (int)y) : null;
    }

    void PasswordChanged(object sender, RoutedEventArgs e)
    {
        using var password = Entry.SecurePassword;
        Send.IsEnabled = password.Length > 0;
        Placeholder.Visibility = password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void EntryKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        SendText(sender, e);
    }

    void SendText(object sender, RoutedEventArgs e)
    {
        if (!active || sending || !Send.IsEnabled) return;
        var text = Entry.Password;
        Entry.Clear();
        Submit(new() { ["op"] = "type", ["text"] = text });
    }

    void SendKey(object sender, RoutedEventArgs e) =>
        Submit(new() { ["op"] = "key", ["keys"] = (string)((Button)sender).Tag });

    // 正在读图时允许一个明确的输入等待当前帧。读图失败、退出或失去接管权即丢弃，不重放。
    async void Submit(JsonObject command)
    {
        if (!active || sending || closed || WindowState == WindowState.Minimized) return;
        ForgetGesture();
        sending = true;
        Status.Text = L.Get("SendingInput");
        Inputs.IsEnabled = ReturnTask.IsEnabled = false;
        timer.Stop();
        await frame;
        if (active && !closed && !exitRequested) await UpdateView(command);
        sending = false;
        if (exitRequested) Close();
        else if (active && WindowState != WindowState.Minimized)
        {
            Status.Text = L.Get("PauseNote");
            Inputs.IsEnabled = ReturnTask.IsEnabled = true;
            if ((string?)command["op"] == "type") Entry.Focus();
            timer.Start();
        }
    }

    async void Finish(object sender, RoutedEventArgs e)
    {
        if (sending || !canResume || !active) return;
        int current = generation;
        ForgetGesture();
        timer.Stop();
        sending = true;
        Inputs.IsEnabled = ReturnTask.IsEnabled = false;
        await frame;
        if (active && !exitRequested && await Confirmation.Ask(MainView, Title, L.Get(privateView ? "ConfirmPrivateReturn" : "ConfirmResume"), L.Get("ResumeHere"))
            && active && current == generation && !exitRequested && !closed)
        {
            sending = false;
            DialogResult = true;
            return;
        }
        sending = false;
        if (exitRequested) Close();
        else if (active && WindowState != WindowState.Minimized)
        {
            Inputs.IsEnabled = ReturnTask.IsEnabled = true;
            timer.Start();
        }
    }

    void RetryControl(object sender, RoutedEventArgs e)
    {
        if (closed || active || sending || !frame.IsCompleted) return;
        Retry.Visibility = Visibility.Collapsed;
        pipe.Dispose();
        pipe = new(launchId, connection);
        Note.Text = Status.Text = L.Get("ControlPending");
        frame = UpdateView();
    }

    internal void ShowFrame(System.Windows.Media.ImageSource image)
    {
        if (!sending) Status.Text = L.Get("PauseNote");
        View.Source = image;
        Prompt.Visibility = Visibility.Collapsed;
        Inputs.IsEnabled = ReturnTask.IsEnabled = !sending;
    }

    // 任务执行中先请求一次暂停。只等待同一任务交还输入权，期间不重复发暂停或接管命令。
    internal static int Acquire(string key, int session, Func<string, int, JsonObject> send, Func<long>? clock = null)
    {
        clock ??= static () => Environment.TickCount64;
        long deadline = clock() + AcquireTimeoutMs;
        // 每次管道读写只使用剩余预算。最终授权也可能迟到，此时由调用方断开原管道，保持任务暂停。
        JsonObject Request(string op)
        {
            long left = deadline - clock();
            if (left <= 0) throw new TimeoutException(L.Get("TakeWaitExpired"));
            var reply = send(op, (int)left);
            if (clock() >= deadline) throw new TimeoutException(L.Get("TakeWaitExpired"));
            return reply;
        }
        int? waiting = null;
        while (true)
        {
            var status = Request("ping");
            if (!SameSession(status, session)) throw new IOException(L.Get("AgentInvalid"));
            var task = status["tasks"]?.AsArray().FirstOrDefault(t => (string?)t?["key"] == key);
            if ((bool?)task?["manual"] != false || (int?)task["version"] is not int current || (bool?)task["busy"] is not bool busy ||
                waiting != null && ((bool?)task["paused"] != true || waiting != current))
                throw new InvalidOperationException(L.Get("Unavailable"));
            if (!busy) return (int?)Request("takeover")["version"] ?? throw new IOException(L.Get("StaleApproval"));
            waiting ??= (bool?)task["paused"] == true ? current :
                (int?)Request("pause")["version"] ?? throw new IOException(L.Get("StaleApproval"));
            Thread.Sleep((int)Math.Clamp(deadline - clock(), 0, 80));
        }
    }

    async Task UpdateView(JsonObject? input = null)
    {
        if (closed || WindowState == WindowState.Minimized) return;
        timer.Stop();
        int current = Volatile.Read(ref generation);
        var client = pipe;
        long started = Environment.TickCount64;
        var previous = visibleFrame;
        bool acquire = !active;
        try
        {
            var image = await Task.Run(() =>
            {
                int? version = null;
                JsonObject SendRequest(string op, JsonObject? data = null, int? remaining = null)
                {
                    if (closed || Volatile.Read(ref generation) != current) throw new OperationCanceledException();
                    var request = new JsonObject { ["op"] = op, ["key"] = key, ["input"] = data,
                        ["private"] = privateView, ["requestId"] = requestId };
                    if (op is "pause" or "takeover") request["version"] = version;
                    if (op == "manual_input") request["version"] = ControlVersion;
                    if (op == "ping" && remaining > AgentClient.PingTimeoutMs) remaining = AgentClient.PingTimeoutMs;
                    var r = client.Call(request, responseTimeoutMs: remaining);
                    if ((bool?)r["ok"] != true) throw new IOException((string?)r["error"]);
                    if (op == "ping") version = (int?)r["tasks"]?.AsArray().FirstOrDefault(row => (string?)row?["key"] == key)?["version"];
                    return r;
                }
                int? grant = acquire ? Acquire(key, session, (op, left) => SendRequest(op, remaining: left)) : ControlVersion;
                if (input != null) SendRequest("manual_input", input);
                if (closed || Volatile.Read(ref generation) != current) throw new OperationCanceledException();
                var read = PreviewImage.Read(client, key, "control", previous);
                if (read.Frame?.Observation == null) throw new IOException(L.Get("WaitingPreview"));
                if (grant is not int versionGranted || read.Frame.Version != versionGranted ||
                    !StillOwned(SendRequest("ping"), key, session, versionGranted, privateView))
                    throw new IOException(L.Get("StaleApproval"));
                return read.Frame;
            });
            if (closed || current != generation || WindowState == WindowState.Minimized) return;
            ControlVersion = image.Version;
            active = true;
            monitor.Start();
            if (gesture == null && pendingClick == null)
            {
                bool changed = previous?.Id != image.Id || previous.Cursor != image.Cursor;
                timer.Interval = rate.Next(changed || input != null, Environment.TickCount64 - started);
                visibleFrame = image;
                ShowFrame(image.WithPointer());
            }
            if (!sending) timer.Start();
        }
        catch (Exception ex)
        {
            if (closed || current != generation) return;
            ReleaseControl();
            Status.Text = L.Get("Unavailable");
            Note.Text = ex.Message + L.Get("NoReplay");
        }
        finally { if (closed || current != generation) client.Dispose(); }
    }
}
