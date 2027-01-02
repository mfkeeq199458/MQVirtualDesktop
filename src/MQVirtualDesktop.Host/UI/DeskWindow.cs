using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace MQVirtualDesktop;

public sealed class LocExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => L.Get(key);
}

/// <summary>共享窗口边框、系统命令和图像解码。标题栏的拖动、双击与贴靠交给 Windows。</summary>
class DeskWindow : Window
{
    protected DeskWindow()
    {
        Resources = new ResourceDictionary { Source = new Uri("/MQVirtualDesktop.Host;component/UI/Theme.xaml", UriKind.Relative) };
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Style = (Style)Resources["DeskStyle"];
        Icon = (ImageSource)Resources["Brand"];
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 54, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false, CornerRadius = new CornerRadius(0)
        });
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => Close()));
        CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => WindowState = WindowState.Minimized));
        CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized));
        SourceInitialized += (_, _) =>
        {
            var screen = Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            FitToScreen(screen.Width / dpi.DpiScaleX, screen.Height / dpi.DpiScaleY);
        };
    }

    // 高缩放或小屏下按当前显示器的可用空间限制首屏，避免底部按钮超出工作区。
    internal void FitToScreen(double width, double height)
    {
        double scale = Math.Min(width / MinWidth, height / MinHeight);
        if (scale < 1)
        {
            ((FrameworkElement)Content).LayoutTransform = new ScaleTransform(scale, scale);
            WindowChrome.GetWindowChrome(this).CaptionHeight = 54 * scale;
            MinWidth = Math.Floor(MinWidth * scale);
            MinHeight = Math.Floor(MinHeight * scale);
        }
        Width = Math.Min(Width, width);
        Height = Math.Min(Height, height);
    }

    internal static int CheckLayout()
    {
        var home = new Manager();
        using var manual = new Takeover("fixture", 2, L.Format("AreaName", 1), "Fixture", true);
        var startup = new StartupDialog([]);
        try
        {
            foreach (var form in new DeskWindow[] { home, manual, startup })
            foreach (var size in new[] { new System.Windows.Size(form.Width, form.Height), new System.Windows.Size(form.MinWidth, form.MinHeight) })
            {
                var panel = (FrameworkElement)form.Content;
                panel.Measure(size);
                panel.Arrange(new Rect(size));
                panel.UpdateLayout();
                if (panel.RenderSize.Width > size.Width || panel.RenderSize.Height > size.Height) return 1;
            }
            if (home.StartButton.ActualWidth < 80) return 1;
            // 模式选项位于设置抽屉内，打开后再按最小窗口测量。
            home.OptionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var settings = (FrameworkElement)home.Content;
            var minimum = new System.Windows.Size(home.MinWidth, home.MinHeight);
            settings.Measure(minimum);
            settings.Arrange(new Rect(minimum));
            settings.UpdateLayout();
            return home.Modes.ActualHeight >= 75 && home.AppsButton.ActualWidth > 0 &&
                manual.Entry.ActualWidth >= 160 && manual.ViewArea.ActualHeight >= 145 && startup.Apply.ActualWidth >= 65 ? 0 : 1;
        }
        finally { startup.Close(); manual.Close(); home.Close(); }
    }

    internal static BitmapSource DecodeFrame(string data)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(data));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
