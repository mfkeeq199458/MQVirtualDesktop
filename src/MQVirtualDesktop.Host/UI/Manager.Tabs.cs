using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;

namespace MQVirtualDesktop;

sealed partial class Manager
{
    sealed record Card(string Key, string Title, string Status, Brush Color, string Queue, string Time,
        ImageSource? Image, string Hint);
    readonly HashSet<string> hidden = [];
    readonly Dictionary<string, (PreviewImage Frame, ImageSource Image, int Failures)> thumbnails = [];
    readonly Dictionary<string, string> thumbnailStates = [];
    bool overview, previewSuspended;
    string? activate, activeDesktop, rememberedSelection, workspaceLaunch;
    readonly HashSet<AgentClient> readingCards = [];
    readonly Dictionary<string, Picture> pictures = [];
    readonly Dictionary<(string Key, bool Pinned), Rectangle> pictureBounds = [];

    internal bool OverviewSelected => overview;
    internal int OpenCount => Tasks.Items.Cast<Row>().Count(row => !row.Hidden);
    internal bool Hidden(string key) => hidden.Contains(key);
    internal string? PendingDesktop => activate;
    bool BlockedByOperator(string key) => rotation && Tasks.Items.Cast<Row>().Any(r => r.Manual && r.Key != key);

    void ForgetImages(bool closePicture = true)
    {
        desktopView?.Close();
        StopPreview();
        thumbnails.Clear();
        thumbnailStates.Clear();
        OverviewCards.Items.Clear();
        if (!closePicture) return;
        foreach (var view in pictures.Values.ToArray()) view.Close();
        pictureBounds.Clear();
    }

    void ShowPage()
    {
        OverviewTab.Visibility = overview || Tasks.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        OverviewPanel.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        DetailsPanel.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;
        OverviewTab.Background = (Brush)Resources[overview ? "Blue" : "BlueTint"];
        OverviewTab.Foreground = overview ? System.Windows.Media.Brushes.White : (Brush)Resources["Blue"];
        if (overview) UpdateCards();
        else OverviewCards.Items.Clear();
    }

    internal void OverviewClick(object sender, RoutedEventArgs e)
    {
        if (changing || Tasks.Items.Count == 0) return;
        overview = true;
        rememberedSelection = null;
        Tasks.SelectedIndex = -1;
        StopPreview();
        ShowPage();
        RefreshNow();
    }

    static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T result) return result;
            if (Descendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    void ScrollTabs(object sender, MouseWheelEventArgs e)
    {
        if (Descendant<ScrollViewer>(Tasks) is not { ScrollableWidth: > 0 } scroll) return;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - Math.Sign(e.Delta) * 170);
        e.Handled = true;
    }

    void OpenCard(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Card card }) ChooseTask(card.Key);
    }

    internal void ChooseTask(string key)
    {
        if (changing) return;
        if (BlockedByOperator(key)) { Notify(L.Get("TakeoverLocked")); return; }
        var row = Tasks.Items.Cast<Row>().FirstOrDefault(r => r.Key == key);
        if (row == null) return;
        if (hidden.Remove(key))
        {
            updatingList = true;
            int index = Tasks.Items.IndexOf(row);
            row = row with { Hidden = false };
            try { Tasks.Items[index] = row; }
            finally { updatingList = false; }
        }
        if ((Tasks.SelectedItem as Row)?.Key == row.Key) RequestDesktop(row);
        else Tasks.SelectedItem = row;
        Tasks.ScrollIntoView(row);
        (Tasks.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();
    }

    internal void CycleTask(bool reverse)
    {
        if (Tasks.Items.Count == 0 || changing) return;
        var order = Tasks.Items.Cast<Row>().Where(r => !r.Hidden && !BlockedByOperator(r.Key))
            .Select(r => (string?)r.Key).Prepend(null).ToList();
        int index = order.IndexOf((Tasks.SelectedItem as Row)?.Key);
        string? next = order[(Math.Max(0, index) + (reverse ? order.Count - 1 : 1)) % order.Count];
        if (next == null) OverviewClick(this, new()); else ChooseTask(next);
    }

    void HideTask(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Row row }) HideTab(row.Key);
        e.Handled = true;
    }

    internal void HideTab(string key)
    {
        if (changing || Tasks.Items.Cast<Row>().FirstOrDefault(r => r.Key == key) is not { } row) return;
        bool current = (Tasks.SelectedItem as Row)?.Key == row.Key;
        hidden.Add(key);
        updatingList = true;
        try { Tasks.Items[Tasks.Items.IndexOf(row)] = row with { Hidden = true }; }
        finally { updatingList = false; }
        if (!current) return;
        var next = Tasks.Items.Cast<Row>().FirstOrDefault(r => !r.Hidden && !BlockedByOperator(r.Key));
        if (next == null) OverviewClick(this, new()); else ChooseTask(next.Key);
    }

    void ClickSelectedTab(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { IsSelected: true, DataContext: Row row } || activeDesktop == row.Key) return;
        for (var node = e.OriginalSource as DependencyObject; node != null && node != sender; node =
            node is FrameworkContentElement text ? text.Parent : VisualTreeHelper.GetParent(node))
            if (node is Button) return;
        RequestDesktop(row);
    }

    void ActivateTask(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is Row row) RequestDesktop(row);
    }

    void RequestDesktop(Row row)
    {
        if (!rotation || row.Ending || row.Private || row.Manual || changing || BlockedByOperator(row.Key)) return;
        if (row.Busy && activeDesktop == row.Key)
        {
            activate = null;
            RefreshFrame();
            return;
        }
        activate = row.Key;
        if (FrameImage.Source == null) PreviewHint.Text = L.Get("Switching");
        else UpdateFrameDetail(row, "Switching");
        RefreshSelection();
    }

    void PopulateTabs(List<Row> rows, string? selected, JsonObject? state)
    {
        bool connected = connection != null;
        var launch = (string?)state?["launchId"];
        if (launch != null && workspaceLaunch != null && launch != workspaceLaunch)
        {
            hidden.Clear();
            overview = false;
            selected = rememberedSelection = null;
            ForgetImages();
        }
        if (launch != null) workspaceLaunch = launch;
        if (connected)
        {
            if (selected == null && !overview) selected = rememberedSelection;
            hidden.RemoveWhere(k => rows.All(r => r.Key != k));
            if (rows.Count == 1 && !hidden.Contains(rows[0].Key)) { overview = false; selected = rows[0].Key; }
            else if (rows.Count == 0) { overview = false; rememberedSelection = null; }
            else if (selected != null && rows.All(r => r.Key != selected)) overview = true;
        }
        foreach (var view in pictures.Values.ToArray())
        {
            var row = rows.FirstOrDefault(r => r.Key == view.Key);
            if (row == null || row.Ending || row.Private || row.Manual) view.Close();
            else view.Observe(row.Caption, row.Version, previewSuspended, row.Busy);
        }
        foreach (var id in pictureBounds.Keys.ToArray())
            if (!rows.Any(r => r.Key == id.Key)) pictureBounds.Remove(id);
        foreach (var key in thumbnails.Keys.ToArray())
            if (!rows.Any(r => r.Key == key && !r.Ending && !r.Private && !r.Manual && r.Version == thumbnails[key].Frame.Version))
                thumbnails.Remove(key);
        foreach (var key in thumbnailStates.Keys.Except(rows.Select(r => r.Key)).ToArray()) thumbnailStates.Remove(key);
        updatingList = true;
        try
        {
            while (Tasks.Items.Count > rows.Count) Tasks.Items.RemoveAt(Tasks.Items.Count - 1);
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i] with { Hidden = hidden.Contains(rows[i].Key) };
                if (i == Tasks.Items.Count) Tasks.Items.Add(row);
                else if (!row.Equals(Tasks.Items[i])) Tasks.Items[i] = row;
            }
            int index = rows.FindIndex(r => r.Key == selected && !hidden.Contains(r.Key));
            if (index < 0) index = rows.FindIndex(r => r.RequestId != null && !hidden.Contains(r.Key));
            if (index < 0) index = rows.FindIndex(r => r.Request != null && !hidden.Contains(r.Key));
            if (index < 0) index = rows.FindIndex(r => !hidden.Contains(r.Key));
            Tasks.SelectedIndex = overview ? -1 : index;
        }
        finally { updatingList = false; }
        ShowPage();
        SelectTask();
    }

    void ExpandTask() => OpenPreview(ExpandPreview);

    void PinTask(object sender, RoutedEventArgs e) => OpenPreview(sender);

    void OpenPreview(object sender)
    {
        if (Tasks.SelectedItem is not Row { Private: false, Manual: false } row ||
            connection is not { Launch: string launch } source || changing || previewKey != row.Key ||
            Confirmation.IsVisible || Activity.IsVisible || OptionsDrawer.IsVisible) return;
        string? monitor = null;
        if (sender == Full || sender == ExpandPreview)
        {
            var here = Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            monitor = sender == ExpandPreview ? here.DeviceName :
                Screen.AllScreens.FirstOrDefault(s => s.DeviceName != here.DeviceName)?.DeviceName;
            if (monitor == null) return;
        }
        if (pictures.TryGetValue(row.Key, out var existing))
        {
            if (monitor != null && existing.WindowState != WindowState.Minimized)
            {
                existing.Expand(monitor, activate: sender == ExpandPreview);
                return;
            }
            existing.Close();
        }
        var id = (row.Key, Pinned: sender == Pin);
        var view = new Picture(row.Key, row.Caption, launch, source.Generation, monitor,
            pinned: sender == Pin || sender == Full, slot: row.Slot, saved: pictureBounds.GetValueOrDefault(id),
            initialZoom: sender == ExpandPreview ? previewZoom.Current : null);
        view.Observe(row.Caption, row.Version, previewSuspended, row.Busy);
        pictures.Add(row.Key, view);
        view.Closed += (_, _) =>
        {
            pictures.Remove(row.Key);
            if (monitor == null && !view.SavedBounds.IsEmpty) pictureBounds[id] = view.SavedBounds;
        };
        view.Show();
    }

    internal static string At(PreviewImage? image) => image == null ? "—" :
        DateTimeOffset.FromUnixTimeMilliseconds(image.Captured).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    void UpdateCards()
    {
        var rows = Tasks.Items.Cast<Row>().ToArray();
        OverviewTitle.Text = L.Format("OverviewCount", rows.Length, rows.Count(r => (r.RequestId != null || r.Request != null) && !r.Manual));
        while (OverviewCards.Items.Count > rows.Length) OverviewCards.Items.RemoveAt(OverviewCards.Items.Count - 1);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var (frame, image, _) = thumbnails.GetValueOrDefault(row.Key);
            var state = row.Ending ? row.State : row.Private ? L.Get("PrivateTask") : row.Manual ? L.Get("ManualActive") :
                row.Busy ? L.Get("Running") : rotation && row.Key != activeDesktop ? L.Get("Inactive") :
                thumbnailStates.GetValueOrDefault(row.Key) ?? L.Get("WaitingPreview");
            var item = new Card(row.Key, row.Caption, row.TabState, row.Color, row.QueueText,
                frame == null ? "—" : state + "  ·  " + At(frame), image, image == null ? state : "");
            if (OverviewCards.Items.Count <= i) OverviewCards.Items.Add(item);
            else if (!item.Equals(OverviewCards.Items[i])) OverviewCards.Items[i] = item;
        }
    }

    async Task ReadOverview(AgentClient observer, JsonObject state)
    {
        int revision = frameVersion;
        string launch = (string)state["launchId"]!;
        int generation = (int)state["connection"]!;
        bool Current() => revision == frameVersion && overview && !previewSuspended && !closed && IsVisible &&
            WindowState != WindowState.Minimized && connection?.Launch == launch && connection?.Generation == generation;
        async Task<(Row Row, PreviewImage? Frame, string Kind)> Read(Row row)
        {
            var previous = thumbnails.GetValueOrDefault(row.Key);
            using var client = new AgentClient(launch, generation);
            readingCards.Add(client);
            try
            {
                var (frame, kind) = await Task.Run(() => PreviewImage.Read(client, row.Key, "thumb", previous.Frame));
                return (row, frame, kind);
            }
            catch { return (row, null, "failed"); }
            finally { readingCards.Remove(client); }
        }
        var tasks = Tasks.Items.Cast<Row>().Where(row => !row.Ending && !row.Manual && !row.Private &&
            (!rotation || activeDesktop == row.Key)).Select(Read).ToArray();
        var frames = await Task.WhenAll(tasks);
        if (!Current()) return;
        frameTimer.Interval = TimeSpan.FromMilliseconds(300);
        if (frames.Length == 0) return;

        // 首张图读完后，慢窗口可能仍在取图。整组收齐再复核，避免早到图像越过隐私、暂停或接管。
        var latest = await Task.Run(() => observer.Call(new() { ["op"] = "ping" }));
        if (!Current()) return;
        if ((bool?)latest["ok"] != true || (bool?)latest["available"] != true ||
            (int?)latest["session"] != (int?)state["childSession"] || (string?)latest["launchId"] != launch ||
            (int?)latest["connection"] != generation) throw new IOException(L.Get("AgentInvalid"));
        if ((bool?)latest["scaling"] == true || (bool?)latest["resizing"] == true)
        {
            thumbnails.Clear();
            thumbnailStates.Clear();
            UpdateCards();
            return;
        }
        foreach (var (row, frame, kind) in frames)
        {
            if (!Tasks.Items.Cast<Row>().Any(r => r.Key == row.Key && r.Version == row.Version && !r.Private && !r.Manual && !r.Ending) ||
                PreviewImage.PublicVersion(latest, row.Key, launch, generation) != row.Version ||
                frame != null && (frame.Version != row.Version || frame.Connection != generation))
            {
                thumbnails.Remove(row.Key);
                thumbnailStates.Remove(row.Key);
            }
            else if (frame != null)
            {
                var previous = thumbnails.GetValueOrDefault(row.Key);
                thumbnails[row.Key] = (frame, previous.Frame?.Id == frame.Id && previous.Frame.Cursor == frame.Cursor ?
                    previous.Image : frame.WithPointer(), 0);
                thumbnailStates[row.Key] = L.Get(kind == "unchanged" ? "Still" : "ReadOnly");
            }
            else if (kind == "retry" && thumbnails.TryGetValue(row.Key, out var cached) && cached.Failures < PreviewRate.MaxRetries)
            {
                thumbnails[row.Key] = (cached.Frame, cached.Image, cached.Failures + 1);
                thumbnailStates[row.Key] = L.Get("FramePaused");
            }
            else if (kind is "failed" or "retry")
            {
                thumbnails.Remove(row.Key);
                thumbnailStates[row.Key] = L.Get("CaptureFailed");
            }
            else thumbnailStates[row.Key] = L.Get(kind == "inactive" ? "Inactive" : "Running");
        }
        UpdateCards();
    }

    async void PauseEverything(object sender, RoutedEventArgs e)
    {
        if (connection is not { } target) return;
        ForgetImages();
        PauseAllButton.IsEnabled = false;
        try
        {
            using var client = new AgentClient(target.Launch, target.Generation);
            var reply = await Task.Run(() => client.Call(new() { ["op"] = "pause_all" }));
            if ((bool?)reply["ok"] != true) throw new IOException((string?)reply["error"]);
            if (!closed) Notify(PauseNotice(reply));
        }
        catch (Exception ex) { if (!closed) Notify(ex.Message); }
        finally { PauseAllButton.IsEnabled = true; RefreshNow(); }
    }

    internal static string PauseNotice(JsonObject reply)
    {
        var message = L.Format("PausedAll", reply["paused"], reply["inFlight"]);
        foreach (var item in reply["operations"]!.AsArray().OfType<JsonObject>())
            message += "\n" + L.Format("AreaName", item["slot"]) + "  ·  " + item["operation"] + "  ·  " +
                L.Format("ActionReceipt", item["operationId"], Delivery((string?)item["delivery"]));
        return message;
    }

    static string Delivery(string? value) => value switch
    {
        "verified" => L.Get("VerifiedDelivery"), "pending" => L.Get("PendingDelivery"),
        "not_submitted" => L.Get("Unsubmitted"), _ => L.Get("UnknownDelivery")
    };

    static string QueueStatus(JsonObject row)
    {
        var input = row["input"];
        string reason = (string?)input?["reason"] switch
        {
            "menu" => L.Get("WaitingMenu"), "capture" => L.Get("WaitingCapture"), "occupied" => L.Get("WaitingAction"),
            "queue" => L.Get("WaitingQueue"), _ => ""
        };
        return string.IsNullOrEmpty(reason) ? L.Format("QueuePosition", row["queue"] ?? 0) :
            L.Format("QueueWait", row["queue"], input!["waitingMs"], input["holder"]?.ToString() ?? "—", reason);
    }

    static string HistoryOf(JsonObject row)
    {
        var info = QueueStatus(row);
        if (row["input"]?["longestMs"] != null) info += "\n" + L.Format("LongestWait", row["input"]!["longestMs"]);
        if (row["recent"] is JsonArray recent)
            foreach (var item in recent.OfType<JsonObject>().Reverse().Take(8))
                info += "\n" + L.Format("ActivityLine", item["operation"], item["elapsedMs"],
                    (bool?)item["completed"] == true ? L.Get("ActionOk") : L.Get("ActionFailed"));
        if (row["operations"] is JsonArray operations)
            foreach (var item in operations.OfType<JsonObject>().Reverse().Take(8))
                info += "\n\n" + item["operation"] + "  ·  " + Delivery((string?)item["delivery"]) + "\n" + item["operationId"];
        return info;
    }

    void ReviewActivity(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is not Row row) return;
        StopPreview();
        ActivityText.Text = row.Caption + "\n" + row.Detail + "\n\n" + row.History;
        Activity.Visibility = Visibility.Visible;
    }
    void HideActivity(object sender, RoutedEventArgs e)
    {
        ActivityText.Text = "";
        Activity.Visibility = Visibility.Collapsed;
        SelectTask();
        RefreshNow();
    }
}
