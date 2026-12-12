using System.Globalization;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>Shows a reviewed cleanup preview by priority group and keeps the temporary per-file selection.</summary>
public partial class CleanupPreviewControl : UserControl
{
    private CleanupPreviewViewModel? _model;
    private readonly DispatcherTimer _filterDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public CleanupPreviewControl()
    {
        InitializeComponent();
        SortChoice.SelectedIndex = 0;
        _filterDelay.Tick += (_, _) =>
        {
            _filterDelay.Stop();
            if (_model is not null) _model.Filter = FilterInput.Text;
        };
    }

    /// <summary>Raised whenever the user includes or excludes files.</summary>
    public event EventHandler? SelectionChanged;

    internal CleanupSelection? Selection => _model?.Selection;

    internal void ShowMessage(string message, string details = "")
    {
        Detach();
        GroupsGrid.ItemsSource = null;
        EntriesGrid.ItemsSource = null;
        SkippedGrid.ItemsSource = null;
        SkippedTab.Header = "_Skipped";
        HiddenText.Text = "";
        SummaryText.Text = message;
        DetailsBox.Text = details;
    }

    internal void ShowDetails(string details) => DetailsBox.Text = details;

    internal void Show(CleanupSelection selection, string details)
    {
        Detach();
        _model = new CleanupPreviewViewModel(selection);
        _model.PropertyChanged += Model_PropertyChanged;
        _model.SelectionChanged += Model_SelectionChanged;
        _model.Sort = (CleanupSort)Math.Max(0, SortChoice.SelectedIndex);
        if (!string.IsNullOrEmpty(FilterInput.Text)) _model.Filter = FilterInput.Text;
        GroupsGrid.ItemsSource = _model.Groups;
        GroupsGrid.SelectedIndex = 0;
        EntriesGrid.ItemsSource = _model.Files;
        SkippedGrid.ItemsSource = _model.Skipped;
        SkippedTab.Header = $"_Skipped ({_model.Skipped.Count:N0})";
        SummaryText.Text = _model.Summary;
        HiddenText.Text = _model.HiddenText;
        DetailsBox.Text = details;
    }

    internal void SetEnabled(bool enabled) => GroupsGrid.IsEnabled = EntriesGrid.IsEnabled = enabled;

    private void Detach()
    {
        if (_model is null) return;
        _model.PropertyChanged -= Model_PropertyChanged;
        _model.SelectionChanged -= Model_SelectionChanged;
        _model = null;
    }

    private void Model_SelectionChanged(object? sender, EventArgs e) => SelectionChanged?.Invoke(this, EventArgs.Empty);

    private void Model_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_model is null) return;
        switch (e.PropertyName)
        {
            case nameof(CleanupPreviewViewModel.Files): EntriesGrid.ItemsSource = _model.Files; break;
            case nameof(CleanupPreviewViewModel.Summary): SummaryText.Text = _model.Summary; break;
            case nameof(CleanupPreviewViewModel.HiddenText): HiddenText.Text = _model.HiddenText; break;
        }
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    {
        _filterDelay.Stop();
        _filterDelay.Start();
    }

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_model is not null) _model.Sort = (CleanupSort)Math.Max(0, SortChoice.SelectedIndex);
    }

    private void Groups_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_model is not null && GroupsGrid.SelectedItem is CleanupPreviewViewModel.GroupRow group)
            _model.RuleFilter = group.RuleId;
    }

    // Space includes or excludes every selected row, so keyboard users can review large lists.
    private void Entries_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || _model is null || EntriesGrid.SelectedItems.Count == 0)
            return;
        var rows = EntriesGrid.SelectedItems.OfType<CleanupPreviewViewModel.FileRow>().Where(row => row.CanSelect).ToList();
        if (rows.Count == 0)
            return;
        bool include = rows.Any(row => !row.IsSelected);
        _model.SetSelected(rows.Select(row => row.Entry.Id), include);
        e.Handled = true;
    }

    internal static string Format(long bytes) => bytes >= CleanupPolicy.GiB / 10
        ? CleanupPolicy.FormatGiB(bytes)
        : bytes >= 1048576 / 10 || bytes == 0
            ? (bytes / 1048576d).ToString("N2", CultureInfo.CurrentCulture) + " MiB"
            : (bytes / 1024d).ToString("N1", CultureInfo.CurrentCulture) + " KiB";
}
