using System.ComponentModel;
using System.Globalization;
using System.Windows.Controls;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>Shows a reviewed cleanup preview and keeps the temporary per-file selection.</summary>
public partial class CleanupPreviewControl : UserControl
{
    private CleanupSelection? _selection;
    private List<Row> _rows = [];

    public CleanupPreviewControl() => InitializeComponent();

    /// <summary>Raised whenever the user includes or excludes a file.</summary>
    public event EventHandler? SelectionChanged;

    internal CleanupSelection? Selection => _selection;

    internal void ShowMessage(string message, string details = "")
    {
        _selection = null;
        _rows = [];
        EntriesGrid.ItemsSource = null;
        SummaryText.Text = message;
        DetailsBox.Text = details;
    }

    internal void ShowDetails(string details) => DetailsBox.Text = details;

    internal void Show(CleanupSelection selection, string details)
    {
        _selection = selection;
        _rows = selection.Plan.Entries.Select(entry => new Row(this, entry)).ToList();
        EntriesGrid.ItemsSource = _rows;
        DetailsBox.Text = details;
        UpdateSummary();
    }

    internal void SetEnabled(bool enabled) => EntriesGrid.IsEnabled = enabled;

    private void Toggle(Row row, bool selected)
    {
        if (_selection is null)
            return;
        _selection = selected ? _selection.Include(row.Entry.Id) : _selection.Exclude(row.Entry.Id);
        UpdateSummary();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSummary()
    {
        if (_selection is null)
            return;
        var plan = _selection.Plan;
        var selected = _selection.SelectedIds.ToHashSet(StringComparer.Ordinal);
        long bytes = plan.Entries.Where(entry => selected.Contains(entry.Id)).Sum(entry => entry.Length);
        string skipped = plan.Skipped.Length == 0 ? "" : $" {plan.Skipped.Length:N0} item(s) were skipped; see Details.";
        string incomplete = plan.Complete ? "" : " The preview is incomplete, so cleanup cannot run: " + string.Join(" ", plan.Warnings);
        SummaryText.Text = plan.Entries.Length == 0
            ? "The preview found no eligible files." + skipped + incomplete
            : $"{selected.Count:N0} of {plan.Entries.Length:N0} reviewed files selected · {Format(bytes)} by file size " +
              "(estimate; measured free space can differ)." + skipped + incomplete;
    }

    internal static string Format(long bytes) => CleanupPolicy.FormatGiB(bytes) is var gib && bytes >= CleanupPolicy.GiB / 10
        ? gib
        : (bytes / 1048576d).ToString("N2", CultureInfo.CurrentCulture) + " MiB";

    private sealed class Row(CleanupPreviewControl owner, CleanupEntry entry) : INotifyPropertyChanged
    {
        public CleanupEntry Entry { get; } = entry;
        public string Rule => Entry.RuleLabel;
        public string Path => Entry.Path;
        public long Length => Entry.Length;
        public long Written => Entry.LastWriteFileTimeUtc;
        public string Size => Format(Entry.Length);
        public string Modified => Entry.LastWriteUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        public string Reason => Entry.Reason;
        public string AccessibleName => "Include " + Entry.Path;

        public bool IsSelected
        {
            get => owner._selection?.IsSelected(Entry.Id) == true;
            set
            {
                if (value == IsSelected) return;
                owner.Toggle(this, value);
                PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
