using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MQVirtualDesktop;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Size = System.Windows.Size;

static class UiReview
{
    // 只渲染本进程创建的离屏控件，不启动宿主、读取桌面或查询用户启动项。
    public static void Run(string? output)
    {
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (output != null) Directory.CreateDirectory(output);
        var original = L.Language;
        foreach (var lang in new[] { "zh", "en" })
        {
            L.UseHostLanguage(lang);
            string? copiedConfig = null;
            bool clipboardBusy = false;
            var lists = Directory.CreateTempSubdirectory();
            var home = new Manager
            {
                AppListDirectory = lists.FullName,
                WriteMcpConfig = text =>
                {
                    if (clipboardBusy) throw new System.Runtime.InteropServices.COMException();
                    copiedConfig = text;
                }
            };
            var question = lang == "zh" ? "请确认示例应用中的保存选项。" : "Review the save options in the sample window.";
            using var manual = new Takeover("fixture", 2, L.Format("AreaName", 2), question, true);
            var startup = new StartupDialog([
                new("Notes.lnk", Microsoft.Win32.RegistryValueKind.None, null, "test"),
                new("Mail", Microsoft.Win32.RegistryValueKind.String, "test command", null),
                new("Calendar.lnk", Microsoft.Win32.RegistryValueKind.None, null, "test")
            ]);
            void Check(bool result, string name)
            {
                if (!result) throw new TestFailureException(lang + " " + name);
            }

            void Layout(Window window, string name, bool small = false, double scale = 1)
            {
                var view = (FrameworkElement)window.Content;
                var box = small ? new Size(window.MinWidth, window.MinHeight) : new Size(window.Width, window.Height);
                view.Measure(box);
                view.Arrange(new Rect(box));
                view.UpdateLayout();
                var surface = view.LayoutTransform.TransformBounds(new Rect(view.RenderSize));
                Check(surface.Width <= box.Width + 1 && surface.Height <= box.Height + 1, name + " outer bounds " + surface);
                void Visible(params FrameworkElement[] controls)
                {
                    foreach (var item in controls)
                    {
                        var bounds = item.TransformToAncestor(view).TransformBounds(new Rect(item.RenderSize));
                        Check(item.Visibility == Visibility.Visible && bounds.Width > 1 && bounds.Height > 1 &&
                            new Rect(view.RenderSize).Contains(bounds), name + " " + item.Name + " " + bounds);
                    }
                }
                if (window == home)
                {
                    if (home.OptionsDrawer.Visibility != Visibility.Visible)
                        Visible(home.DesktopMore, home.OptionButton);
                    if (home.OptionsDrawer.Visibility == Visibility.Visible)
                    {
                        if (name == "advanced-login") Visible(home.Done, home.LoginHint, home.ManualButton, home.Saved, home.Fallback);
                        else if (name == "advanced-recovery") Visible(home.Done, home.Diagnosis, home.Restore, home.VersionText);
                        else if (home.GeneralPanel.Visibility == Visibility.Visible) Visible(home.Done, home.AutoOpen, home.Resolution, home.Rotate, home.AppsButton);
                        else if (home.AiPanel.Visibility == Visibility.Visible) Visible(home.CopySkill, home.CopyMcpConfigButton);
                        else if (name == "blocklist") Visible(home.Done, home.AllowedList, home.AddName, home.ProcessNameInput, home.AppRemove, home.AppAdd);
                        else Visible(home.Done, home.AllowedList, home.AppAuto, home.AppStart, home.AppRemove, home.AppAdd);
                    }
                    else if (home.Home.Visibility == Visibility.Visible)
                    {
                        if (home.ViewDesktop.Visibility == Visibility.Visible)
                        {
                            Visible(home.ViewDesktop, home.DesktopFull);
                            Check(home.Hero.Visibility == Visibility.Collapsed, "desktop replaces welcome card");
                        }
                        else
                        {
                            Visible(home.HeroTitle);
                            if (home.LaunchActions.Visibility == Visibility.Visible) Visible(home.StartButton);
                            if (name == "pending-desktops") Visible(home.DisplayAction);
                        }
                    }
                    else if (home.OverviewSelected)
                    {
                        Visible(home.OverviewTab, home.OverviewCards, home.OverviewTitle, home.DesktopMore);
                        Check(home.DetailsPanel.Visibility == Visibility.Collapsed && home.OverviewCards.Items.Count == home.Tasks.Items.Count,
                            "overview and visible tasks");
                    }
                    else
                    {
                        Visible(home.TaskActions, home.PreviewArea, home.ExpandPreview, home.Tasks, home.TaskTitle, home.TaskStatus, home.TaskDetail);
                        var title = home.TaskStatus.TranslatePoint(new(home.TaskStatus.ActualWidth, 0), view);
                        Check(home.TaskActions.TranslatePoint(new(), view).X - title.X >= 8, name + " action overlap");
                        Check(home.PreviewArea.ActualHeight >= 135, name + " preview height");
                        if (home.PreviewHint.Visibility == Visibility.Visible)
                            Check(home.PreviewHint.ActualHeight <= home.PreviewArea.ActualHeight, name + " clipped preview hint");
                    }
                }
                if (window == startup) Visible(startup.Search, startup.Clear, startup.Apply, startup.Count);
                if (window == manual)
                {
                    Visible(manual.Entry, manual.Send, manual.ReturnTask, manual.ViewArea);
                    Check(manual.Leave.Visibility == Visibility.Collapsed, "one exit action");
                    Check(manual.Entry.ActualWidth >= 160 && manual.ViewArea.ActualHeight >= 145 &&
                        (manual.View.Source == null || manual.View.ActualHeight >= 145), name + " takeover");
                }
                var confirmation = window == home ? home.Confirmation : window == manual ? manual.Confirmation : null;
                if (confirmation?.Visibility == Visibility.Visible)
                    Visible(confirmation.Decline, confirmation.Approve, confirmation.Subject, confirmation.Question);
                if (output == null) return;
                var bitmap = new RenderTargetBitmap((int)(box.Width * scale), (int)(box.Height * scale),
                    96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(view);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Open(Path.Combine(output, $"{lang}-{name}.png"), FileMode.CreateNew);
                encoder.Save(stream);
            }

            try
            {
                Check(home.Rotate.IsChecked == VirtualWorkspace.Supported && home.FirstAuto.IsChecked == true &&
                    home.Parallel.IsChecked == !VirtualWorkspace.Supported, "first launch defaults");
                Layout(home, "first-run", true);
                home.Parallel.IsChecked = true;
                Check(home.HostArguments(home.StartButton) == "host --skip-startup --adaptive" &&
                    home.HostArguments(home.ManualButton) == "host --sign-in --skip-startup --adaptive" &&
                    home.HostArguments(home.Saved) == "host --saved --skip-startup --adaptive" &&
                    home.HostArguments(home.Fallback) == "host --fallback --skip-startup --adaptive", "skip ordinary startup by default");
                Layout(home, "home");
                Layout(home, "small", true);
                home.NoticeText.Text = string.Join(" ", Enumerable.Repeat(L.Get("DoctorUnknown"), 5));
                home.Notice.Visibility = Visibility.Visible;
                Layout(home, "login-notice", true);
                home.Notice.Visibility = Visibility.Collapsed;
                Layout(home, "home-hidpi", scale: 1.5);
                Check(home.Parallel.IsChecked == true && home.Workspace.Visibility == Visibility.Collapsed, "initial state");
                home.Rotate.IsChecked = true;
                home.Display(null, null);
                Check(home.ViewDesktop.Visibility == Visibility.Collapsed, "offline desktop hidden");
                using (var desktopSample = new System.Drawing.Bitmap(3240, 2208))
                {
                    using (var graphics = System.Drawing.Graphics.FromImage(desktopSample)) graphics.Clear(System.Drawing.Color.Red);
                    var desktopFrame = DeskWindow.DecodeFrame(ScreenCapture.EncodeDesktop(desktopSample));
                    Check(!Manager.BlankDesktop(desktopFrame), "colored desktop");
                    foreach (var color in new[] { System.Drawing.Color.Black, System.Drawing.Color.White })
                    {
                        using (var graphics = System.Drawing.Graphics.FromImage(desktopSample)) graphics.Clear(color);
                        Check(Manager.BlankDesktop(DeskWindow.DecodeFrame(ScreenCapture.EncodeDesktop(desktopSample))), "blank desktop");
                    }
                    var pixel = new byte[4];
                    new FormatConvertedBitmap(desktopFrame, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(1, 1, 1, 1), pixel, 4, 0);
                    Check(desktopFrame.PixelHeight == 1080 && desktopFrame.PixelWidth == 1584 && pixel[2] > 240 && pixel[0] < 15,
                        "desktop scaled with visible content");
                }
                Check(home.Rotate.IsChecked == true && !home.Parallel.IsChecked!.Value, "initial layout selection");
                home.OptionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Layout(home, "settings");
                Layout(home, "settings-small", true);
                Check(home.PreferencesScroll.ScrollableHeight == 0 &&
                    home.Rotate.TranslatePoint(new(), home.Modes).X < home.Parallel.TranslatePoint(new(), home.Modes).X,
                    "general settings fit in two columns without scrolling");
                home.AdvancedSettings.IsExpanded = true;
                home.PreferencesScroll.UpdateLayout();
                home.PreferencesScroll.ScrollToVerticalOffset(home.AdvancedSettings.TranslatePoint(new(), home.GeneralPanel).Y);
                Layout(home, "advanced-login", true);
                Check(home.LoginHint.Text == L.Get("LoginHint") && home.Fallback.IsEnabled, "offline login options");
                home.PreferencesScroll.ScrollToEnd();
                Layout(home, "advanced-recovery", true);
                home.AdvancedSettings.IsExpanded = false;
                home.PreferencesScroll.ScrollToTop();
                home.SettingsPages.SelectedIndex = 2;
                Layout(home, "mcp", true);
                Check(home.CopyMcpConfigButton.IsEnabled && Equals(home.CopyMcpConfigButton.Content, L.Get("CopyConfig")), "MCP copy button");
                home.CopyMcpConfigButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(copiedConfig != null && home.SettingsNotice.Visibility == Visibility.Visible &&
                    home.SettingsResult.Text == L.Get("Copied"), "MCP copy confirmation");
                var config = JsonNode.Parse(copiedConfig!)!.AsObject();
                Check(config.Count == 2 && (string?)config["command"] == Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe") &&
                    config["args"] is JsonArray { Count: 1 } arguments && (string?)arguments[0] == "mcp", "MCP clipboard JSON");
                home.SettingsNotice.Visibility = Visibility.Collapsed;
                clipboardBusy = true;
                home.CopyMcpConfigButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(home.SettingsNotice.Visibility == Visibility.Visible && home.SettingsResult.Text == L.Get("CopyFailed"), "MCP copy failure");
                home.SettingsNotice.Visibility = Visibility.Collapsed;
                clipboardBusy = false;
                home.Resolution.SelectedIndex = 1;
                home.PixelWidth.Text = "799";
                home.PixelHeight.Text = "600";
                home.Done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(home.SettingsNotice.Visibility == Visibility.Visible && home.OptionsDrawer.Visibility == Visibility.Visible &&
                    home.SettingsResult.Text == L.Get("InvalidSize"), "invalid resolution stays editable");
                home.SettingsPages.SelectedIndex = 0;
                home.PixelWidth.Text = "1920";
                home.PixelHeight.Text = "1080";
                home.SettingsNotice.Visibility = Visibility.Collapsed;
                Layout(home, "custom-size", true);
                Check(home.HostArguments(home.ManualButton) == "host --sign-in --skip-startup --adaptive --rotation",
                    "rotation independent of canvas preset");
                home.Done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(home.OptionsDrawer.Visibility == Visibility.Collapsed, "options close");
                home.OptionsDrawer.Visibility = Visibility.Visible;
                home.SettingsPages.SelectedIndex = 1;
                home.GeneralPanel.Visibility = Visibility.Collapsed;
                home.AllowedList.ItemsSource = new[] { new AllowedApps.Item("Example.exe") };
                home.AllowedList.SelectedIndex = 0;
                Check(home.AppAuto.IsChecked == false && !home.AppStart.IsEnabled, "manual app by default");
                Layout(home, "apps", true);
                home.AppTabs.SelectedIndex = 1;
                home.ProcessNameInput.Text = "Example";
                home.AddName.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(AppLists.Read(lists.FullName).Block.Single().Name == "Example.exe" &&
                    home.ProcessNameInput.Text == "", "add blocked name");
                Check(home.AppStart.Visibility == Visibility.Collapsed && home.AppAuto.Visibility == Visibility.Collapsed &&
                    home.AppRemove.IsEnabled, "blocklist actions");
                Layout(home, "blocklist", true);
                home.AppRemove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(AppLists.Read(lists.FullName).Block.Length == 0 && !home.AppRemove.IsEnabled, "remove blocked name");
                home.AppTabs.SelectedIndex = 0;
                Check(home.AppAuto.Visibility == Visibility.Visible && home.NameEntry.Visibility == Visibility.Collapsed,
                    "restore allowlist controls");
                home.Done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                home.Parallel.IsChecked = true;
                home.Display(new() { ["state"] = "connecting" }, null);
                Check(!home.Modes.IsEnabled && home.LaunchActions.Visibility == Visibility.Collapsed, "connecting");
                Layout(home, "connecting", true);
                home.Display(new() { ["state"] = "signing-out" }, null);
                Check(home.LaunchActions.Visibility == Visibility.Collapsed && !home.Modes.IsEnabled &&
                    home.HeroTitle.Text == L.Get("SigningOut"), "signing out");
                Layout(home, "signing-out", true);

                var child = new LocalSession.Child(1, 2, 123);
                home.Display(null, null, child);
                Check(home.SignOut.Visibility == Visibility.Visible && home.SignOut.IsEnabled &&
                    home.LaunchActions.Visibility == Visibility.Collapsed && home.HeroTitle.Text == L.Get("SessionConflict"),
                    "orphan desktop offers explicit sign-out");
                Layout(home, "session-conflict", true);
                home.Display(null, null);
                Check(home.SignOut.Visibility == Visibility.Collapsed && home.LaunchActions.Visibility == Visibility.Visible,
                    "cleared conflict restores start");
                home.Display(new() { ["state"] = "connecting" }, null, child);
                Check(home.SignOut.Visibility == Visibility.Collapsed, "sign-in is not a conflict");
                var state = new JsonObject { ["state"] = "logged-in", ["started"] = 1L, ["childSession"] = 2 };
                var tasks = new JsonArray();
                var status = new JsonObject { ["tasks"] = tasks, ["session"] = 2, ["capacity"] = 1, ["exclusive"] = false };
                home.Display(state, status);
                Check(home.Parallel.IsChecked == true && home.CopySkill.Visibility == Visibility.Visible, "single-area parallel");
                status["capacity"] = 4;
                home.Display(state, status);
                Check(home.LoginHint.Text == L.Get("LoginActiveHint") && !home.ManualButton.IsEnabled &&
                    !home.Saved.IsEnabled && !home.Fallback.IsEnabled && !home.Restore.IsEnabled, "active desktop login options");
                Layout(home, "ready");
                Layout(home, "ready-small", true);
                Check(home.ControlDesktop.Visibility == Visibility.Visible, "idle control available");
                status["desktopControl"] = true;
                home.Display(state, status);
                Check(home.ViewDesktop.Visibility == Visibility.Collapsed && !home.Modes.IsEnabled &&
                    (string)home.ControlDesktop.Content == L.Get("ReleaseDesktop"), "control blocks automation");
                status.Remove("desktopControl");
                status["pendingDesktops"] = 2;
                home.Display(state, status);
                Check(!home.Modes.IsEnabled && home.ViewDesktop.Visibility == Visibility.Collapsed &&
                    home.ResizeCanvas.Visibility == Visibility.Collapsed &&
                    (string)home.DisplayAction.Content == L.Get("ReviewDesktops") &&
                    home.HeroDetail.Text == L.Get("PendingDesktops"), "pending-desktops");
                Layout(home, "pending-desktops", true);
                status.Remove("pendingDesktops");
                status["cleanupOnly"] = true;
                home.Display(state, status, child);
                Check(!home.Modes.IsEnabled && home.ViewDesktop.Visibility == Visibility.Collapsed &&
                    home.SignOut.Visibility == Visibility.Visible && home.ResizeCanvas.Visibility == Visibility.Collapsed &&
                    home.HeroDetail.Text == L.Get("OnlySignOut"), "cleanup-only");
                Layout(home, "cleanup-only", true);
                status.Remove("cleanupOnly");
                state["launchId"] = Guid.NewGuid().ToString("N");
                state["width"] = 3240;
                state["height"] = 2208;
                status["capacity"] = 2;
                status["width"] = 3240;
                status["height"] = 1188;
                status["workWidth"] = 3240;
                status["workHeight"] = 1148;
                status["dpi"] = 144;
                home.Display(state, status);
                Check(home.DisplayMetrics.Text.Contains("2208") && home.DisplayMetrics.Text.Contains("1148") &&
                    home.DisplayMetrics.Text.Contains("150%") && home.ResizeCanvas.IsEnabled &&
                    home.ResizeCanvas.Visibility == Visibility.Collapsed && home.DisplayMetrics.Text.Contains(L.Get("DisplayApplied")), "request and measured work area");
                Check(home.HeroDetail.Text == L.Get("SkillHint") && home.DisplayDetails.Visibility == Visibility.Visible &&
                    !home.DisplayDetails.IsExpanded, "ready instructions before display details");
                home.DisplayDetails.IsExpanded = true;
                Layout(home, "measured", true);
                home.DisplayDetails.IsExpanded = false;
                status["resizing"] = true;
                home.Display(state, status);
                Check(home.SignOut.Visibility == Visibility.Collapsed && !home.Modes.IsEnabled &&
                    home.ViewDesktop.Visibility == Visibility.Collapsed && home.ResizeCanvas.IsEnabled &&
                    (string)home.ResizeCanvas.Content == L.Get("MeasureAgain") &&
                    home.DisplayDetails.Visibility == Visibility.Collapsed && home.HeroDetail.Text == L.Get("Measuring"), "measurement gate");
                Layout(home, "measuring", true);
                status.Remove("resizing");
                var lost = state.DeepClone().AsObject();
                lost["state"] = "disconnected";
                home.Display(lost, null, child with { Id = 3 });
                Check(home.SignOut.Visibility == Visibility.Collapsed, "wrong child");
                lost["usage"] = new JsonObject { ["recovering"] = "lock" };
                home.Display(lost, null, child);
                Check(home.SignOut.Visibility == Visibility.Collapsed, "lock recovery is not a conflict");
                lost.Remove("usage");
                home.Display(lost, null, child);
                Check(home.DisplayAction.Visibility == Visibility.Visible && home.Modes.IsEnabled == false &&
                    home.SignOut.IsEnabled && (string)home.DisplayAction.Content == L.Get("Reconnect"), "reconnect or sign out");
                Layout(home, "lost", true);
                lost["state"] = "unknown";
                home.Display(lost, null);
                Check(home.DisplayAction.Visibility == Visibility.Collapsed && !home.Modes.IsEnabled, "ownership unknown");
                home.Display(state, status);
                var report = new Doctor();
                report.CopyTiming(new() { ["timing"] = new JsonObject { ["connect"] = 22L, ["private"] = "untrusted" } });
                var summary = new Diagnostics(report);
                try
                {
                    Check(!summary.Report.Text.Contains("untrusted") && summary.Report.Text.Contains("22"), "diagnostic allowlist");
                    Layout(summary, "diagnostics");
                }
                finally { summary.Close(); }
                var denied = state.DeepClone().AsObject();
                denied["detail"] = SessionShutdown.Notice("window");
                denied["usage"] = new JsonObject { ["desktop"] = "signing_out" };
                home.Display(denied, status, child);
                Check(home.SignOut.Visibility == Visibility.Collapsed, "no duplicate sign-out during shutdown");
                denied.Remove("usage");
                home.Display(denied, status, child);
                Check(home.SignOut.Visibility == Visibility.Visible, "sign-out conflict");
                Check(home.Notice.Visibility == Visibility.Visible && home.ReviewSignOut.Visibility == Visibility.Visible &&
                    home.ReviewSignOut.IsEnabled && home.NoticeText.Text == L.Get("EndNewWindow") &&
                    SessionShutdown.Notice("untrusted-body") == L.Get("EndCancelled") &&
                    !SessionShutdown.IsNotice("untrusted-body"), "sign-out reason allowlist and explicit recheck");
                Layout(home, "blocked-signout", true);
                home.Notice.Visibility = Visibility.Collapsed;
                home.Display(state, status);
                var logout = home.AskSignOut(2);
                Check(!home.MainView.IsEnabled && !logout.IsCompleted, "confirmation covers the manager");
                Layout(home, "confirm-signout", true);
                home.Confirmation.Decline.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!logout.Result && home.MainView.IsEnabled, "sign-out cancelled");
                status["capacity"] = 4;
                status["height"] = 2208;
                status["workHeight"] = 2168;
                for (int i = 1; i <= 4; i++)
                    tasks.Add(new JsonObject
                    {
                        ["slot"] = i, ["key"] = "task" + i, ["pids"] = (3000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), ["queue"] = 0,
                        ["busy"] = i == 3, ["paused"] = i == 2, ["detached"] = i == 4, ["manual"] = false,
                        ["app"] = i switch { 1 => "Notes", 2 => "Editor", 3 => "Calendar", _ => "Workspace" },
                        ["requestId"] = i == 2 ? "pending" : null, ["request"] = i == 2 ? question : null
                    });
                home.Display(state, status);
                Check(home.ViewDesktop.Visibility == Visibility.Collapsed && home.ControlDesktop.Visibility == Visibility.Collapsed,
                    "desktop hidden during tasks");
                home.Display(state, status, child);
                Check(home.SignOut.Visibility == Visibility.Collapsed, "healthy tasks hide sign-out");
                home.Display(denied, status, child);
                Check(home.SignOut.IsEnabled && home.SignOut.Visibility == Visibility.Visible, "blocked exit during tasks");
                var cancelDuringTasks = home.AskSignOut(2);
                Check(home.Confirmation.Visibility == Visibility.Visible && !home.MainView.IsEnabled &&
                    home.Confirmation.Question.Text == L.Format("ConfirmEmergency", 2), "manual sign-out targets child");
                home.Confirmation.Decline.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Check(!cancelDuringTasks.Result && home.MainView.IsEnabled && home.Tasks.Items.Count == 4, "decline preserves tasks");
                state["testing"] = true;
                home.Display(state, status);
                Check(home.SignOut.Visibility == Visibility.Collapsed, "automatic test retains sign-out guard");
                state.Remove("testing");
                home.Display(state, status);
                Check(home.Tasks.SelectedIndex == 1 && home.TaskDetail.Text.Contains("Editor") &&
                    !home.Tasks.SelectedItem.ToString()!.Contains(question) && home.HelpText.Text.Contains(question) &&
                    (string)home.PauseButton.Header == L.Get("Resume"), "request and resume");
                Layout(home, "tasks");
                Layout(home, "tasks-small", true);
                status["launchId"] = (string?)state["launchId"];
                tasks[1]!["requestState"] = "pending";
                tasks[3]!["requestId"] = "other";
                tasks[3]!["requestState"] = "pending";
                foreach (bool stale in new[] { false, true })
                {
                    var reminder = new Manager((string?)state["launchId"], "task4", stale ? "old" : "other");
                    try
                    {
                        reminder.Display(state, status);
                        Check(!reminder.ShowActivated && reminder.Tasks.SelectedIndex == (stale ? 1 : 3) &&
                            reminder.Notice.Visibility == (stale ? Visibility.Visible : Visibility.Collapsed),
                            "tray reminder identity and focus");
                    }
                    finally { reminder.Close(); }
                }
                tasks[3]!.AsObject().Remove("requestId");
                tasks[3]!.AsObject().Remove("requestState");
                string Caption() => home.Tasks.SelectedItem?.ToString() ?? "";
                home.CycleTask(false);
                Check(Caption().Contains("Calendar"), "cycle forward");
                home.CycleTask(true);
                Check(Caption().Contains("Editor"), "cycle backward");
                home.Display(state, status);
                home.ChooseTask("task1");
                Check(home.OpenCount == 4 && Caption().Contains("Notes"), "select task tab");
                home.CycleTask(true);
                Check(home.OverviewSelected && home.FrameImage.Source == null, "fixed overview tab");
                Layout(home, "overview", true);
                home.Display(state, status);
                Check(home.OverviewSelected, "refresh kept overview");
                home.CycleTask(false);
                foreach (int n in new[] { 1, 3, 4, 2 }) home.ChooseTask("task" + n);
                status["rotation"] = true;
                status["activeKey"] = "task4";
                home.Display(state, status);
                home.ChooseTask("task1");
                home.ChooseTask("task2");
                Check(home.PendingDesktop == "task2", "latest pending switch");
                status["activeKey"] = "task1";
                home.Display(state, status);
                Check(Caption().Contains("Editor"), "background rotation changed the selection");
                tasks[1]!["manual"] = true;
                home.Display(state, status);
                home.ChooseTask("task1");
                Check(Caption().Contains("Editor"), "operator desktop lock");
                home.Notice.Visibility = Visibility.Collapsed;
                tasks[1]!["manual"] = false;
                status["rotation"] = false;
                home.Display(state, status);
                Check(home.Tasks.SelectedIndex == 1, "restored selected task");
                var projection = new Picture("task1", "1 · Notes", "test", 1, null);
                try
                {
                    Layout(projection, "picture");
                    Check(projection.Topmost && !projection.ShowActivated &&
                        projection.PinClose.Visibility == Visibility.Visible, "pinned preview");
                }
                finally { projection.Close(); }
                var separate = new Picture("task2", "2 · Editor", "test", 1, null, false);
                try
                {
                    Layout(separate, "separate");
                    Check(!separate.Topmost && separate.ShowActivated &&
                        separate.WindowControls.Visibility == Visibility.Visible, "separate preview");
                    separate.Observe("2 · Notes", 2, false);
                    Check(separate.Subject.Text.Contains("2 · Notes"), "updated task caption");
                }
                finally { separate.Close(); }
                var secondary = new Picture("task3", "3 · Notes", "test", 1, "monitor");
                try { Check(!secondary.ShowActivated, "passive secondary display"); }
                finally { secondary.Close(); }
                var anchor = new System.Windows.Vector(150, -80);
                var scaled = PreviewZoom.ZoomAt(Matrix.Identity, anchor, 120);
                Check(scaled.M11 > 1 && (scaled.Transform(new System.Windows.Point(150, -80)) -
                    new System.Windows.Point(150, -80)).Length < .001, "zoom anchor");
                Check(PreviewZoom.ZoomAt(scaled, anchor, -120).IsIdentity &&
                    PreviewZoom.ZoomAt(scaled, anchor, 2400).M11 == 8, "zoom bounds");
                var pan = PreviewZoom.Constrain(new Matrix(2, 0, 0, 2, -900, 700), new Size(800, 300), new Size(800, 640));
                Check(pan.OffsetX == -400 && pan.OffsetY == 0, "pan bounds and letterboxing");
                var position = new PreviewZoom.Position(3, .25, -.5);
                var enlarged = PreviewZoom.Fit(position, new Size(1200, 800), new Size(1200, 900));
                Check(enlarged.M11 == 3 && enlarged.OffsetX == 300 && enlarged.OffsetY == -400, "resize center");
                var narrow = PreviewZoom.Fit(position, new Size(600, 400), new Size(600, 1000));
                Check(narrow.M11 == 3 && narrow.OffsetX == 150 && narrow.OffsetY == -100, "resize clamp");
                var primary = new System.Drawing.Rectangle(0, 0, 1600, 900);
                var unplugged = new System.Drawing.Rectangle(-1920, -280, 1920, 1080);
                Check(primary.Contains(Picture.Clamp(unplugged, primary)), "unplugged picture offscreen");
                foreach (var workArea in new[] { unplugged, new System.Drawing.Rectangle(0, 0, 768, 471) })
                {
                    var windows = Enumerable.Range(1, 4).Select(slot => Picture.Cascade(
                        new System.Drawing.Rectangle(0, 0, 960, 620), workArea, slot, new System.Drawing.Size(340, 218))).ToArray();
                    Check(windows.Distinct().Count() == 4 && windows.All(r => workArea.Contains(r)), "preview cascade");
                }
                var end = home.Confirmation.Ask(home.MainView, L.Format("AreaName", 2) + "  ·  Editor", L.Get("ConfirmEnd"), L.Get("EndTask"), true);
                Layout(home, "confirm-end");
                home.Confirmation.Cancel();
                Check(!end.Result && home.Confirmation.Visibility == Visibility.Collapsed, "dismiss ends safely");
                tasks[1]!["request"] = new string(lang == "zh" ? '测' : 'W', 500);
                home.Display(state, status);
                Layout(home, "request-long", true);
                home.NoticeText.Text = string.Join(" ", Enumerable.Repeat(L.Get("AgentInvalid"), 6));
                home.Notice.Visibility = Visibility.Visible;
                Layout(home, "notice", true);
                home.Notice.Visibility = Visibility.Collapsed;
                tasks[1]!["request"] = question;
                home.Display(state, status);
                // 使用自建示例控件生成已知帧，检验切换和暂停预览时不会复用或恢复旧图。
                var sample = new Border
                {
                    Background = System.Windows.Media.Brushes.White, Padding = new Thickness(45),
                    Child = new TextBlock
                    {
                        FontSize = 28, Foreground = (System.Windows.Media.Brush)home.Resources["Ink"],
                        Text = lang == "zh" ? "示例应用\n\n这是一张离屏生成的测试画面。" :
                            "Sample window\n\nThis is a synthetic preview."
                    }
                };
                sample.Measure(new Size(960, 600));
                sample.Arrange(new Rect(0, 0, 960, 600));
                var frame = new RenderTargetBitmap(960, 600, 96, 96, PixelFormats.Pbgra32);
                frame.Render(sample);
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == frame && home.PreviewHint.Visibility == Visibility.Collapsed, "automatic preview");
                status["scaling"] = true;
                home.Display(state, status);
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == null && !home.ExpandPreview.IsEnabled, "ignore frames during resize");
                status.Remove("scaling");
                home.Display(state, status);
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == frame && home.ExpandPreview.IsEnabled, "recover after resize");
                home.Tasks.SelectedIndex = 0;
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == null, "reject previous selection");
                home.ShowFrame("task1", frame);
                Check(home.FrameImage.Source == frame, "preview selected task");
                home.Tasks.SelectedIndex = 1;
                home.ShowFrame("task2", frame);
                Layout(home, "preview");
                tasks[1]!["private"] = true;
                tasks[1]!["requestId"] = "test";
                home.Display(state, status);
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == null && !home.PopOut.IsEnabled && !home.ExpandPreview.IsEnabled &&
                    !home.ExpandPreview.IsEnabled && !home.PopOut.IsEnabled &&
                    !home.HelpText.Text.Contains(question), "private preview isolation");
                Layout(home, "private", true);
                tasks[1]!["private"] = false;
                tasks[1]!["requestId"] = "pending";
                home.Display(state, status);
                home.Tasks.SelectedIndex = 2;
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == null && home.TakeButton.IsEnabled && !home.EndButton.IsEnabled &&
                    (string)home.TakeButton.Content == L.Get("Takeover") && home.PauseButton.IsEnabled, "busy and stale preview");
                Check(home.PreviewHint.Text == L.Get("WaitingPreview"), "busy preview loading");
                home.ShowFrame("task3", frame);
                Check(home.FrameImage.Source == frame && home.PreviewHint.Visibility == Visibility.Collapsed, "live busy preview");
                Layout(home, "busy", true);
                var calls = new List<string>();
                status["ok"] = true;
                status["available"] = true;
                tasks[2]!["version"] = 1;
                int grant = Takeover.Acquire("task3", 2, (op, _) =>
                {
                    calls.Add(op);
                    if (op == "pause")
                    {
                        tasks[2]!["paused"] = true;
                        tasks[2]!["version"] = 2;
                        return new() { ["version"] = 2 };
                    }
                    if (op == "takeover") return new() { ["version"] = 3 };
                    if (calls.Count == 4) tasks[2]!["busy"] = false;
                    return status;
                });
                Check(grant == 3 && calls.SequenceEqual(["ping", "pause", "ping", "ping", "takeover"]), "pause once and wait for input release");
                foreach (string late in new[] { "ping", "pause", "takeover" })
                {
                    long now = 100;
                    calls.Clear();
                    tasks[2]!["busy"] = late == "pause";
                    tasks[2]!["paused"] = false;
                    try
                    {
                        Takeover.Acquire("task3", 2, (op, budget) =>
                        {
                            calls.Add(op);
                            Check(budget == (op == "ping" ? 5000 : 100), "shared takeover timeout");
                            now += op == late ? budget : 4900;
                            return op == "ping" ? status : new() { ["version"] = 3 };
                        }, () => now);
                        throw new TestFailureException("late takeover response accepted: " + late);
                    }
                    catch (TimeoutException ex) when (ex.Message == L.Get("TakeWaitExpired")) { }
                    Check(calls.SequenceEqual(late == "ping" ? ["ping"] : new[] { "ping", late }), "no retry after late " + late);
                }
                calls.Clear();
                tasks[2]!["paused"] = true;
                tasks[2]!["busy"] = true;
                try
                {
                    Takeover.Acquire("task3", 2, (op, _) =>
                    {
                        calls.Add(op);
                        if (calls.Count == 2)
                        {
                            tasks[2]!["version"] = 4;
                            tasks[2]!["busy"] = false;
                        }
                        return status;
                    });
                    throw new TestFailureException("changed pause was accepted");
                }
                catch (InvalidOperationException) { Check(calls.SequenceEqual(["ping", "ping"]), "changed while waiting"); }
                tasks[2]!["paused"] = false;
                tasks[2]!["busy"] = true;
                tasks[3]!["request"] = question;
                home.Tasks.SelectedIndex = 3;
                tasks[3]!["paused"] = true;
                home.Display(state, status);
                Check(!home.PauseButton.IsEnabled && home.TakeButton.IsEnabled &&
                    home.HelpText.Text.Contains(L.Get("ReconnectHint")) && home.HelpText.Text.Contains(question), "detached resume guard");
                Layout(home, "detached", true);
                home.Tasks.SelectedIndex = 0;
                home.ShowFrame("task1", frame);
                home.OptionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                home.Display(state, status);
                home.ShowFrame("task1", frame);
                Check(home.FrameImage.Source == null, "settings suspend preview");
                home.Done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                home.ShowFrame("task1", frame);
                Check(home.FrameImage.Source == frame, "resume after settings");
                var still = new PreviewImage("task1", "detail", 1, (int?)tasks[0]!["version"] ?? 0,
                    "sample", 1, 1700000000000, frame, null, null);
                home.ShowFrame("task1", frame, still, unchanged: true);
                string stableDetail = home.TaskDetail.Text;
                home.ShowFrame("task1", frame, still with { Version = still.Version + 1 });
                home.ShowFrame("task1", frame, still with { Key = "task2" });
                Check(home.TaskDetail.Text == stableDetail, "reject late version and wrong task");
                Check(stableDetail.Contains(L.Get("Still")) && stableDetail.Contains(Manager.At(still)), "still frame time");
                for (int tick = 0; tick < 5; tick++)
                {
                    home.Display(state, status);
                    Check(home.TaskDetail.Text == stableDetail && home.FrameImage.Source == frame, "stable between polls");
                    home.ShowFrame("task1", frame, still, unchanged: true);
                }
                status["rotation"] = true;
                status["activeKey"] = "task1";
                tasks[0]!["busy"] = true;
                home.Display(state, status);
                Check(home.FrameImage.Source == frame, "retained busy frame");
                home.ChooseTask("task1");
                Check(home.PendingDesktop == null, "active busy task must not request another desktop switch");
                home.ShowFrame("task1", frame, still);
                Check(home.TaskDetail.Text.Contains(L.Get("ReadOnly")), "active rotation preview");
                status["rotation"] = false;
                tasks[0]!["busy"] = false;
                home.Display(state, status);
                Check(home.TaskDetail.Text.Contains(L.Get("ReadOnly")), "retain frame status");
                home.ShowFrame("task1", frame);
                Check(home.TaskDetail.Text.Contains(L.Get("ReadOnly")), "resume after busy");
                home.Tasks.SelectedIndex = 1;
                tasks.RemoveAt(0);
                home.Display(state, status);
                Check(home.Tasks.SelectedIndex == 0 && home.HelpText.Text.Contains(question) &&
                    home.Tasks.Items.Count > 0, "retain selection by identity");
                Layout(home, "tasks-free");
                tasks[0]!["manual"] = true;
                home.Display(state, status);
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == null && home.PreviewHint.Text == L.Get("ManualActive") &&
                    !home.TakeButton.IsEnabled && !home.EndButton.IsEnabled && !home.PauseButton.IsEnabled &&
                    home.More.IsEnabled && home.ForceEndButton.IsEnabled, "other operator");
                foreach (var (key, session) in new[] { ("task2", 2), ("task3", 3), ("removed", 2) })
                {
                    bool blocked = false;
                    calls.Clear();
                    try { Takeover.Acquire(key, session, (op, _) => { calls.Add(op); return status; }); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException) { blocked = true; }
                    Check(blocked && calls.SequenceEqual(["ping"]), "no takeover of another operator, session or absent task");
                }
                tasks[0]!["version"] = 15;
                tasks[0]!["private"] = false;
                tasks[0]!["manual"] = true;
                Check(Takeover.StillOwned(status, "task2", 2, 15, false) &&
                    !Takeover.StillOwned(status, "task2", 2, 14, false) &&
                    !Takeover.StillOwned(status, "task2", 3, 15, false) &&
                    !Takeover.StillOwned(status, "task2", 2, 15, true), "long gesture ownership");
                tasks[0]!["manual"] = false;
                Check(!Takeover.StillOwned(status, "task2", 2, 15, false), "revoked takeover");
                tasks[0]!["detached"] = false;
                status["available"] = false;
                calls.Clear();
                try
                {
                    Takeover.Acquire("task2", 2, (op, _) => { calls.Add(op); return status; });
                    throw new TestFailureException("disconnected takeover");
                }
                catch (IOException ex) when (ex.Message == L.Get("AgentInvalid")) { }
                Check(calls.SequenceEqual(["ping"]), "no takeover after disconnect");
                try
                {
                    Manager.WaitForRelease("task2", 2, () => status, 15);
                    throw new TestFailureException("disconnected handback");
                }
                catch (IOException ex) when (ex.Message == L.Get("AgentInvalid")) { }
                status["available"] = true;
                int polls = 0;
                Manager.WaitForRelease("task2", 2, () =>
                {
                    tasks[0]!["manual"] = ++polls == 1;
                    return status;
                });
                Check(polls == 2, "wait for manual pipe release");
                tasks[0]!["version"] = 17;
                Manager.WaitForRelease("task2", 2, () => status, 17);
                bool cancelled = false;
                try { Manager.WaitForRelease("task2", 2, () => status, 16); }
                catch (InvalidOperationException ex) when (ex.Message == L.Get("StaleApproval")) { cancelled = true; }
                Check(cancelled, "changed task after handback");
                home.Display(state, status);
                home.ShowFrame("task2", frame);
                Check(home.FrameImage.Source == frame, "resume preview after takeover");
                tasks[0]!["detached"] = true;
                foreach (var (key, session) in new[] { ("task2", 2), ("task2", 3), ("removed", 2), ("task3", 2) })
                {
                    bool rejected = false;
                    try { Manager.WaitForRelease(key, session, () => status); }
                    catch (Exception e) when (e is IOException or InvalidOperationException) { rejected = true; }
                    Check(rejected, "reject resume on detached, wrong session, removed or running task");
                }
                var priorKey = (string)tasks[0]!["key"]!;
                tasks[0]!["key"] = "reassigned";
                tasks[0]!["requestId"] = null;
                tasks[0]!["request"] = null;
                home.Display(state, status);
                home.ChooseTask("reassigned");
                home.ShowFrame(priorKey, frame);
                Check(home.FrameImage.Source == null, "stale image after slot reuse");
                home.Display(null, null);
                Check(home.FrameImage.Source == null && home.Tasks.Items.Count == 0 && home.HelpText.Text.Length == 0 &&
                    home.TaskDetail.ToolTip == null && !home.TaskActions.IsEnabled, "session disconnect");

                home.FitToScreen(768, 471);
                Check(home.Width <= 768 && home.Height <= 471, "work area scaling");
                Layout(home, "compact");
                Layout(manual, "takeover-pending");
                manual.ShowFrame(frame);
                Layout(manual, "takeover");
                Layout(manual, "takeover-small", true);
                var confirmEnd = manual.Confirmation.Ask(manual.MainView, manual.Title, L.Get("ConfirmEnd"), L.Get("EndTask"), true);
                Layout(manual, "confirm-end-task", true);
                Check(!manual.ReturnTask.IsEnabled && !confirmEnd.IsCompleted, "disable actions behind the confirmation");
                manual.Confirmation.Approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(confirmEnd.Result && manual.ReturnTask.IsEnabled && manual.Confirmation.Subject.Text.Length == 0, "approve and clear the target");
                manual.Request.Text = new string(lang == "zh" ? '测' : 'W', 500);
                Layout(manual, "takeover-long", true);
                Check(!manual.Send.IsEnabled, "empty masked input");
                manual.Entry.Password = "fixture";
                Check(manual.Placeholder.Visibility == Visibility.Collapsed && manual.Send.IsEnabled, "masked input");
                manual.Dispose();
                manual.Dispose();
                Check(manual.View.Source == null && manual.Entry.Password.Length == 0 && manual.Request.Text == "" &&
                    !manual.Send.IsEnabled && !manual.ReturnTask.IsEnabled, "dispose clears takeover content");
                Layout(startup, "startup");
                Layout(startup, "startup-small", true);
                Check(startup.Items.Children.Count == 3 && !startup.Clear.IsEnabled, "startup selection initially empty");
                var first = (CheckBox)startup.Items.Children[0];
                var peer = new CheckBoxAutomationPeer(first);
                ((IToggleProvider)peer).Toggle();
                Check(startup.Clear.IsEnabled && first.IsChecked == true, "select startup item");
                startup.Search.Text = "MAIL";
                Check(first.Visibility == Visibility.Collapsed && startup.Empty.Visibility == Visibility.Collapsed &&
                    first.IsChecked == true, "filter and retain selection");
                startup.Search.Text = "not-present";
                Check(startup.Empty.Visibility == Visibility.Visible, "empty filter");
                startup.Clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!startup.Clear.IsEnabled && first.IsChecked == false, "clear hidden items");
            }
            finally { startup.Close(); manual.Close(); home.Close(); lists.Delete(true); }
        }
        L.UseHostLanguage(original);
        app.Shutdown();
        Console.WriteLine("中英文管理器、预览隔离、接管布局与启动项筛选检查通过。");
    }
}
