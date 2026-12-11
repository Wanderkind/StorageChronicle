using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>Lists mounted volumes and enrolls a supported one. Enrolled drives start with automatic checks off.</summary>
internal static class AddDriveDialog
{
    private sealed record Row(VolumeCandidate Candidate, bool Enrolled)
    {
        public string Drive => Candidate.Mount.TrimEnd('\\');
        public string Label => Candidate.Label;
        public string Type => $"{Candidate.Type}, {Candidate.FileSystem}";
        public string Size => Candidate.TotalBytes is { } total
            ? $"{CleanupPolicy.FormatGiB(Candidate.FreeBytes)} free of {CleanupPolicy.FormatGiB(total)}" : "—";
        public string Status => Enrolled ? "Already enrolled" : Candidate.Reason;
        public bool CanEnroll => Candidate.Supported && !Enrolled;
    }

    public static (VolumeCandidate Candidate, string Name)? Ask(Window? owner, IReadOnlyList<VolumeCandidate> volumes, ISet<string> enrolledVolumeIds)
    {
        (VolumeCandidate, string)? result = null;
        var rows = volumes.Where(volume => !volume.Mount.Equals(@"D:\", StringComparison.OrdinalIgnoreCase))
            .Select(volume => new Row(volume, volume.VolumeId is { } id && enrolledVolumeIds.Contains(id))).ToList();
        var window = new Window
        {
            Title = "Add a drive to DiskJanitor", Owner = owner, Width = 760, Height = 420, MinWidth = 520, MinHeight = 300,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, ItemsSource = rows, SelectionMode = DataGridSelectionMode.Single,
            HeadersVisibility = DataGridHeadersVisibility.Column
        };
        System.Windows.Automation.AutomationProperties.SetName(grid, "Volumes");
        foreach (var (header, path, width) in new[] { ("Drive", "Drive", 60.0), ("Name", "Label", 140.0), ("Type", "Type", 130.0),
                     ("Space", "Size", 180.0), ("Status", "Status", double.NaN) })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path),
                Width = double.IsNaN(width) ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width) });
        var name = new TextBox { MinWidth = 200, Padding = new Thickness(4, 2, 4, 2), MaxLength = 80 };
        var enroll = new Button { Content = "Add drive", MinWidth = 100, Padding = new Thickness(12, 4, 12, 4), IsEnabled = false, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        grid.SelectionChanged += (_, _) =>
        {
            enroll.IsEnabled = grid.SelectedItem is Row { CanEnroll: true };
            if (grid.SelectedItem is Row row && string.IsNullOrWhiteSpace(name.Text))
                name.Text = row.Candidate.Label;
        };
        enroll.Click += (_, _) =>
        {
            if (grid.SelectedItem is Row { CanEnroll: true } row)
            {
                result = (row.Candidate, name.Text);
                window.Close();
            }
        };
        var help = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
            Text = "DiskJanitor recognizes an added drive by its volume identity, not its letter. A different disk that later uses the same " +
                   "letter is not treated as this drive. Added drives start with no approved files and automatic checks off; when unplugged, " +
                   "they are paused and keep their settings and history. Network, optical, RAM and non-NTFS/ReFS drives cannot be added."
        };
        DockPanel.SetDock(help, Dock.Top);
        var bottom = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { enroll, cancel } };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(new WrapPanel { Children = { new Label { Content = "Display _name", Target = name }, name } });
        window.Content = new DockPanel { Margin = new Thickness(12), Children = { help, bottom, grid } };
        window.ShowDialog();
        return result;
    }
}
