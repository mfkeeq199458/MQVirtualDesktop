using System.Windows;
using System.Windows.Controls;

namespace MQVirtualDesktop;

sealed partial class Manager
{
    void LoadAllowed(string? selected = null)
    {
        try
        {
            var list = AllowedApps.Read();
            AllowedList.ItemsSource = list;
            AllowedList.SelectedItem = list.FirstOrDefault(i => i.Exe == selected) ?? list.FirstOrDefault();
        }
        catch (Exception ex) { SettingsResult.Text = ex.Message; SettingsNotice.Visibility = Visibility.Visible; }
    }

    void SelectAllowed(object sender, SelectionChangedEventArgs e)
    {
        var item = AllowedList.SelectedItem as AllowedApps.Item;
        AllowedList.ToolTip = item?.Exe;
        AppRemove.IsEnabled = AppAuto.IsEnabled = item != null;
        AppAuto.IsChecked = item?.Auto == true;
        AppStart.IsEnabled = item != null && ControlDesktop.Visibility == Visibility.Visible;
    }

    async void UpdateAllowed(object sender, RoutedEventArgs e)
    {
        if (changing) return;
        changing = true;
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
                if (exe == null) return;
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
                item = await Task.Run(() => AllowedApps.Inspect(path));
            }
            if (item == null || closed) return;
            var list = AllowedApps.Read().ToList();
            if (sender != AppAdd && !list.Contains(item)) throw new IOException(L.Get("AppChanged"));
            list.RemoveAll(i => string.Equals(i.Exe, item.Exe, StringComparison.OrdinalIgnoreCase));
            if (sender != AppRemove) list.Add(item with { Auto = sender == AppAuto && AppAuto.IsChecked == true });
            AllowedApps.Save(list.ToArray());
            LoadAllowed(item.Exe);
        }
        catch (Exception ex)
        {
            LoadAllowed(item?.Exe);
            SettingsResult.Text = ex.Message;
            SettingsNotice.Visibility = Visibility.Visible;
        }
        finally { changing = false; RefreshNow(); }
    }
}
