using System.Windows;
using System.Windows.Controls;

namespace MQVirtualDesktop;

sealed partial class Manager
{
    internal string AppListDirectory { private get; init; } = Common.DataDir;
    bool ShowingBlocked => AppTabs.SelectedIndex == 1;

    void SwitchAppList(object sender, SelectionChangedEventArgs e)
    {
        if (AllowedList == null) return;
        AppAuto.Visibility = AppStart.Visibility = ShowingBlocked ? Visibility.Collapsed : Visibility.Visible;
        NameEntry.Visibility = ShowingBlocked ? Visibility.Visible : Visibility.Collapsed;
        ListHint.Text = L.Get(ShowingBlocked ? "BlocklistHint" : "AllowedHint");
        System.Windows.Automation.AutomationProperties.SetName(AllowedList, L.Get(ShowingBlocked ? "BlocklistTitle" : "AllowedTitle"));
        LoadAllowed();
    }

    void LoadAllowed(string? selected = null)
    {
        try
        {
            AllowedList.ItemsSource = null;
            var list = AppLists.Read(AppListDirectory).Items(ShowingBlocked);
            AllowedList.ItemsSource = list;
            AllowedList.SelectedItem = list.FirstOrDefault(i => string.Equals(i.BlockName ?? i.Exe, selected,
                StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault();
        }
        catch (Exception ex) { SettingsResult.Text = ex.Message; SettingsNotice.Visibility = Visibility.Visible; }
    }

    void SelectAllowed(object sender, SelectionChangedEventArgs e)
    {
        var item = AllowedList.SelectedItem as AllowedApps.Item;
        AllowedList.ToolTip = string.IsNullOrEmpty(item?.Exe) ? null : item.Exe;
        AppRemove.IsEnabled = AppAuto.IsEnabled = item != null;
        AppAuto.IsChecked = item?.Auto == true;
        AppStart.IsEnabled = !ShowingBlocked && item != null && ControlDesktop.Visibility == Visibility.Visible;
    }

    async void UpdateAllowed(object sender, RoutedEventArgs e)
    {
        if (changing) return;
        changing = true;
        bool blocked = ShowingBlocked;
        SettingsNotice.Visibility = Visibility.Collapsed;
        var item = AllowedList.SelectedItem as AllowedApps.Item;
        try
        {
            if (sender == AppStart || sender == AppBrowse)
            {
                if (connection is not { } target || displayedHost is not { } host) return;
                string? exe = item?.Exe;
                if (sender == AppBrowse)
                {
                    var picker = new Microsoft.Win32.OpenFileDialog { Filter = "*.exe|*.exe", CheckFileExists = true };
                    if (picker.ShowDialog(this) != true) return;
                    exe = picker.FileName;
                }
                if (exe == null || closed || connection != target) return;
                AppLists.RequirePermitted(exe, AppListDirectory);
                desktopView?.Close();
                if (!controlling) await OpenControl(host);
                using var client = new AgentClient(target.Launch, target.Generation);
                var result = await Task.Run(() => AllowedApps.Launch(client, exe));
                if ((bool?)result["ok"] != true) throw new IOException((string?)result["error"]);
                CloseDrawer(sender, e);
                if (drawerOnly) Close();
                return;
            }
            if (sender == AppAdd)
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Filter = "*.exe|*.exe", CheckFileExists = true };
                if (picker.ShowDialog(this) != true) return;
                string path = picker.FileName;
                item = blocked ? new AllowedApps.Item(path) { BlockName = AppLists.ProcessFile(Path.GetFileName(path)) }
                    : await Task.Run(() => AllowedApps.Inspect(path));
            }
            if (sender == AddName)
                item = new AllowedApps.Item("") { BlockName = AppLists.ProcessFile(ProcessNameInput.Text) };
            if (item == null || closed || blocked != ShowingBlocked) return;
            AppLists.Update(blocked, item, sender == AppAdd || sender == AddName, sender == AppRemove,
                sender == AppAuto && AppAuto.IsChecked == true, AppListDirectory);
            if (sender == AddName) ProcessNameInput.Clear();
            LoadAllowed(item.BlockName ?? item.Exe);
        }
        catch (Exception ex)
        {
            if (!OptionsDrawer.IsVisible) { Notify(ex.Message); return; }
            LoadAllowed(item?.BlockName ?? item?.Exe);
            SettingsResult.Text = ex.Message;
            SettingsNotice.Visibility = Visibility.Visible;
        }
        finally { changing = false; RefreshNow(); }
    }
}
