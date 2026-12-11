using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace StorageChronicle.App;

/// <summary>
/// A small modal dialog with clearly named buttons. The cancel choice receives the initial
/// focus and the Escape key, so a destructive action always needs a deliberate selection.
/// </summary>
internal static class ChoiceDialog
{
    public static bool? Show(Window? owner, string title, string message, params (string Label, bool Result, bool IsCancel)[] choices)
    {
        bool? result = null;
        var window = new Window
        {
            Title = title,
            Owner = owner,
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 620,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14), MaxWidth = 560 };
        AutomationProperties.SetName(text, message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button? focus = null;
        foreach (var (label, value, isCancel) in choices)
        {
            var button = new Button { Content = label, MinWidth = 110, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = isCancel };
            if (!isCancel && value)
                button.SetResourceReference(FrameworkElement.StyleProperty, "DestructiveButton");
            button.Click += (_, _) => { result = value; window.Close(); };
            if (isCancel) focus = button;
            buttons.Children.Add(button);
        }
        window.Content = new StackPanel { Margin = new Thickness(18), Children = { text, buttons } };
        window.Loaded += (_, _) => (focus ?? buttons.Children.OfType<Button>().First()).Focus();
        window.ShowDialog();
        return result;
    }
}
