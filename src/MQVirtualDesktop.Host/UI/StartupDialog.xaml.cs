using System.Windows;
using System.Windows.Controls;
using CheckBox = System.Windows.Controls.CheckBox;

namespace MQVirtualDesktop;

sealed partial class StartupDialog : DeskWindow
{
    readonly HashSet<StartupSelection.Item> selected = [];

    public static StartupSelection.Item[]? Select(StartupSelection startup)
    {
        var dialog = new StartupDialog(startup.Entries());
        return dialog.ShowDialog() == true ? dialog.selected.ToArray() : null;
    }

    internal StartupDialog(IEnumerable<StartupSelection.Item> entries)
    {
        InitializeComponent();
        foreach (var entry in entries.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            // 仅显示名称和来源，绝不把启动命令设为控件的可见内容或提示。
            var source = new TextBlock
            {
                Text = entry.Hash == null ? "Run" : L.Get("Shortcut"),
                Style = (Style)Resources["Subtle"], Margin = new Thickness(18, 0, 12, 0)
            };
            DockPanel.SetDock(source, Dock.Right);
            var title = new DockPanel { Children = { source, new TextBlock { Text = entry.Name, TextWrapping = TextWrapping.Wrap } } };
            var row = new CheckBox
            {
                Content = title, Tag = entry, Padding = new Thickness(11, 10, 8, 10),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand
            };
            System.Windows.Automation.AutomationProperties.SetName(row, entry.ToString());
            row.Checked += SelectionChanged;
            row.Unchecked += SelectionChanged;
            Items.Children.Add(row);
        }
        Empty.Visibility = Items.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Count.Text = L.Format("StartupCount", 0);
        Clear.IsEnabled = false;
    }

    void SelectionChanged(object sender, RoutedEventArgs e)
    {
        var row = (CheckBox)sender;
        var entry = (StartupSelection.Item)row.Tag;
        if (row.IsChecked == true) selected.Add(entry);
        else selected.Remove(entry);
        Count.Text = L.Format("StartupCount", selected.Count);
        Clear.IsEnabled = selected.Count > 0;
    }

    void Filter(object sender, TextChangedEventArgs e)
    {
        var query = Search.Text.Trim();
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool any = false;
        foreach (CheckBox row in Items.Children)
        {
            var entry = (StartupSelection.Item)row.Tag;
            bool matches = entry.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase);
            row.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            any |= matches;
        }
        Empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
    }

    void ClearAll(object sender, RoutedEventArgs e)
    {
        foreach (CheckBox row in Items.Children) row.IsChecked = false;
    }

    void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
