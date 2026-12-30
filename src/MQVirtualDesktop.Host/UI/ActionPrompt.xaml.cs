using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Automation;

namespace MQVirtualDesktop;

/// <summary>确认期间只允许操作当前提示。Esc、窗口关闭和默认焦点都指向取消。</summary>
sealed partial class ActionPrompt : Grid
{
    TaskCompletionSource<bool>? choice;
    FrameworkElement? body;
    UIElement? previous;
    internal bool ReturnToControl { get; private set; }

    public ActionPrompt()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Cancel();
        };
    }

    internal Task<bool> Ask(FrameworkElement content, string title, string message, string action, bool destructive = false, bool allowControl = false)
    {
        if (choice != null) return Task.FromResult(false);
        choice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ReturnToControl = false;
        Back.Visibility = allowControl ? Visibility.Visible : Visibility.Collapsed;
        Subject.Text = title;
        Question.Text = message;
        Approve.Content = action;
        Approve.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, destructive ? "Red" : "Blue");
        AutomationProperties.SetHelpText(Decline, title + " " + message);
        previous = Keyboard.FocusedElement as UIElement;
        body = content;
        body.IsEnabled = false;
        Visibility = Visibility.Visible;
        Decline.Focus();
        return choice.Task;
    }

    internal void Cancel() => Complete(false);

    void Choose(object sender, RoutedEventArgs e)
    {
        ReturnToControl = sender == Back;
        Complete(sender == Approve);
    }

    void Complete(bool approved)
    {
        if (choice is not { } pending) return;
        choice = null;
        Visibility = Visibility.Collapsed;
        body!.IsEnabled = true;
        body = null;
        if (previous?.IsVisible == true) previous.Focus();
        previous = null;
        Subject.Text = Question.Text = "";
        AutomationProperties.SetHelpText(Decline, "");
        pending.SetResult(approved);
    }
}
