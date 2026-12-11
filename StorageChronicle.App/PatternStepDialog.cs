using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// Asks for a filename pattern rule. Because the rule also removes matching files created later,
/// it needs an explicit opt-in before it can be previewed and added.
/// </summary>
internal static class PatternStepDialog
{
    public static DiskJanitorPattern? Ask(Window? owner, string folder)
    {
        DiskJanitorPattern? result = null;
        var window = new Window
        {
            Title = "Filename pattern rule", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var name = new TextBox { Text = "*.tmp", MinWidth = 220, Padding = new Thickness(4, 2, 4, 2) };
        var recurse = new CheckBox { Content = "Include _subfolders, up to depth", VerticalAlignment = VerticalAlignment.Center };
        var depth = new TextBox { Text = "2", Width = 40, Margin = new Thickness(6, 0, 0, 0), IsEnabled = false };
        recurse.Checked += (_, _) => depth.IsEnabled = true;
        recurse.Unchecked += (_, _) => depth.IsEnabled = false;
        var age = new TextBox { Text = "30", Width = 50, Margin = new Thickness(6, 0, 6, 0) };
        var consent = new CheckBox
        {
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, MaxWidth = 480,
                Text = "I understand that this rule also removes matching files created in this folder later, once they are old enough, " +
                       "without another review."
            }
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(0, 6, 0, 0) };
        var preview = new Button { Content = "Preview step", MinWidth = 110, Padding = new Thickness(12, 4, 12, 4), IsDefault = true, IsEnabled = false };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        consent.Checked += (_, _) => preview.IsEnabled = true;
        consent.Unchecked += (_, _) => preview.IsEnabled = false;
        preview.Click += (_, _) =>
        {
            int.TryParse(depth.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int maxDepth);
            int.TryParse(age.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int days);
            var pattern = new DiskJanitorPattern(name.Text, recurse.IsChecked == true, recurse.IsChecked == true ? maxDepth : 0, days);
            if (!CleanupRules.TryValidate(pattern, out string? message))
            {
                error.Text = message;
                return;
            }
            result = pattern;
            window.Close();
        };
        cancel.Click += (_, _) => window.Close();
        Label Label(string text, Control target) => new() { Content = text, Target = target, Padding = new Thickness(0, 4, 6, 4) };
        window.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = "Folder: " + folder, TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(0, 0, 0, 8) },
                new WrapPanel { Children = { Label("File _name pattern", name), name } },
                new TextBlock { Text = "Use * for any characters and ? for one character. Patterns match file names, never folders. The folder itself is kept.",
                    TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(0, 2, 0, 8) },
                new WrapPanel { Margin = new Thickness(0, 0, 0, 6), Children = { recurse, depth } },
                new WrapPanel { Children = { Label("Only files older than", age), age, new TextBlock { Text = "whole days", VerticalAlignment = VerticalAlignment.Center } } },
                new Separator { Margin = new Thickness(0, 10, 0, 10) },
                consent,
                error,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0),
                    Children = { preview, cancel } }
            }
        };
        window.Loaded += (_, _) => name.Focus();
        window.ShowDialog();
        return result;
    }
}
