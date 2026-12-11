using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// WPF-facing state for a reviewed preview. Selection rules live in StorageChronicle.Core
/// (CleanupSelection and CleanupReview); this class only adapts them to rows.
/// </summary>
internal sealed class CleanupPreviewViewModel : INotifyPropertyChanged
{
    private readonly Dictionary<string, FileRow> _rowsById;
    private readonly IReadOnlySet<string> _duplicates;
    private string _filter = "";
    private CleanupSort _sort = CleanupSort.Priority;
    private string? _ruleFilter;

    public CleanupPreviewViewModel(CleanupSelection selection)
    {
        Selection = selection;
        _duplicates = CleanupReview.Duplicates(selection.Plan);
        _rowsById = selection.Plan.Entries.ToDictionary(entry => entry.Id, entry => new FileRow(this, entry, _duplicates.Contains(entry.Id)),
            StringComparer.Ordinal);
        Skipped = selection.Plan.Skipped;
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? SelectionChanged;

    public CleanupSelection Selection { get; private set; }
    public ObservableCollection<GroupRow> Groups { get; } = [];
    public IReadOnlyList<FileRow> Files { get; private set; } = [];
    public IReadOnlyList<CleanupSkip> Skipped { get; }
    public string Summary { get; private set; } = "";
    public string HiddenText { get; private set; } = "";

    public string Filter
    {
        get => _filter;
        set { _filter = value ?? ""; Requery(); }
    }

    public CleanupSort Sort
    {
        get => _sort;
        set { _sort = value; Requery(); }
    }

    /// <summary>Shows one priority group's files, or all files when null.</summary>
    public string? RuleFilter
    {
        get => _ruleFilter;
        set { _ruleFilter = value; Requery(); }
    }

    public void SetSelected(IEnumerable<string> ids, bool selected)
    {
        var list = ids.Where(id => !_duplicates.Contains(id)).ToList();
        if (list.Count == 0)
            return;
        Selection = Selection.Set(list, selected);
        foreach (string id in list)
            _rowsById[id].Notify();
        Refresh(requery: false);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetGroup(string ruleId, bool include)
    {
        Selection = CleanupReview.SetGroup(Selection, ruleId, include);
        foreach (var row in _rowsById.Values.Where(row => row.Entry.RuleId == ruleId))
            row.Notify();
        Refresh(requery: false);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Requery()
    {
        var result = CleanupReview.Query(Selection, _filter, _sort, _ruleFilter);
        Files = result.VisibleIds.Select(id => _rowsById[id]).ToList();
        HiddenText = result.HiddenSelectedCount == 0 ? "" :
            $"{result.HiddenSelectedCount:N0} selected file(s) are hidden by the filter and still included.";
        PropertyChanged?.Invoke(this, new(nameof(Files)));
        PropertyChanged?.Invoke(this, new(nameof(HiddenText)));
    }

    private void Refresh(bool requery = true)
    {
        var summaries = CleanupReview.Groups(Selection);
        if (Groups.Count != summaries.Count + 1)
        {
            Groups.Clear();
            Groups.Add(new GroupRow(this, null));
            foreach (var summary in summaries)
                Groups.Add(new GroupRow(this, summary));
        }
        else
        {
            for (int i = 0; i < summaries.Count; i++)
                Groups[i + 1].Update(summaries[i]);
        }
        var estimate = CleanupReview.Estimate(Selection);
        Groups[0].UpdateAll(estimate, Selection.Plan.EntryCount - _duplicates.Count);
        var plan = Selection.Plan;
        string unknown = estimate.UnknownAllocationCount == 0 ? "" :
            $" Allocation is unknown for {estimate.UnknownAllocationCount:N0}; their file size is used.";
        string incomplete = plan.Complete ? "" : " The preview is incomplete, so cleanup cannot run: " + string.Join(" ", plan.Warnings);
        string skipped = plan.Skipped.Length == 0 ? "" : $" {plan.Skipped.Length:N0} item(s) were skipped; see the Skipped tab.";
        Summary = plan.Entries.Length == 0
            ? "The preview found no eligible files." + skipped + incomplete
            : $"{estimate.Count:N0} of {plan.EntryCount - _duplicates.Count:N0} reviewed files selected · estimated " +
              $"{CleanupPreviewControl.Format(estimate.EstimatedBytes)} on disk ({CleanupPreviewControl.Format(estimate.LengthBytes)} by file size)." +
              " Estimates are not guaranteed free space." + unknown + skipped + incomplete;
        PropertyChanged?.Invoke(this, new(nameof(Summary)));
        if (requery) Requery();
        else
        {
            var result = CleanupReview.Query(Selection, _filter, _sort, _ruleFilter);
            HiddenText = result.HiddenSelectedCount == 0 ? "" :
                $"{result.HiddenSelectedCount:N0} selected file(s) are hidden by the filter and still included.";
            PropertyChanged?.Invoke(this, new(nameof(HiddenText)));
        }
    }

    internal sealed class FileRow(CleanupPreviewViewModel owner, CleanupEntry entry, bool duplicate) : INotifyPropertyChanged
    {
        public CleanupEntry Entry { get; } = entry;
        public bool IsDuplicate { get; } = duplicate;
        public bool CanSelect => !IsDuplicate;
        public string Rule => Entry.RuleLabel;
        public string Path => Entry.Path;
        public string Size => CleanupPreviewControl.Format(Entry.Length);
        public string OnDisk => Entry.AllocatedBytes is { } allocated ? CleanupPreviewControl.Format(allocated) : "unknown";
        public string Modified => Entry.LastWriteUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        public string Reason => IsDuplicate ? "Same file as an earlier priority; counted there." : Entry.Reason;
        public string AccessibleName => (IsSelected ? "Included: " : "Excluded: ") + Entry.Path;

        public bool IsSelected
        {
            get => !IsDuplicate && owner.Selection.IsSelected(Entry.Id);
            set
            {
                if (value != IsSelected)
                    owner.SetSelected([Entry.Id], value);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Notify()
        {
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
        }
    }

    internal sealed class GroupRow : INotifyPropertyChanged
    {
        private readonly CleanupPreviewViewModel _owner;
        private CleanupGroupSummary? _summary;
        private bool? _inclusion;

        public GroupRow(CleanupPreviewViewModel owner, CleanupGroupSummary? summary)
        {
            _owner = owner;
            _summary = summary;
            _inclusion = summary?.Inclusion;
            Update(summary);
        }

        public string? RuleId => _summary?.RuleId;
        public string Priority { get; private set; } = "";
        public string Label { get; private set; } = "";
        public string Counts { get; private set; } = "";
        public string Estimate { get; private set; } = "";
        public string AccessibleName => $"Include all files in {Label}";

        public bool? Inclusion
        {
            get => _inclusion;
            set
            {
                // A click on a mixed or excluded group includes all of it; on a full group, excludes it.
                bool include = _inclusion != true;
                if (_summary is { } summary)
                    _owner.SetGroup(summary.RuleId, include);
                else
                    _owner.SetSelected(_owner.Selection.Plan.Entries.Select(entry => entry.Id), include);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(CleanupGroupSummary? summary)
        {
            if (summary is null)
                return;
            _summary = summary;
            _inclusion = summary.Inclusion;
            Priority = (summary.Rank + 1).ToString(CultureInfo.CurrentCulture);
            Label = summary.Label;
            Counts = $"{summary.SelectedCount:N0} of {summary.EligibleCount:N0}" +
                (summary.DuplicateCount > 0 ? $" (+{summary.DuplicateCount:N0} counted earlier)" : "");
            Estimate = CleanupPreviewControl.Format(summary.SelectedEstimatedBytes) +
                (summary.UnknownAllocationCount > 0 ? " (some unknown)" : "");
            Raise();
        }

        internal void UpdateAll(CleanupEstimate estimate, int total)
        {
            if (_summary is not null)
                return;
            _inclusion = estimate.Count == 0 ? false : estimate.Count == total ? true : null;
            Priority = "";
            Label = "All steps";
            Counts = $"{estimate.Count:N0} of {total:N0}";
            Estimate = CleanupPreviewControl.Format(estimate.EstimatedBytes);
            Raise();
        }

        private void Raise()
        {
            foreach (string name in new[] { nameof(Inclusion), nameof(Priority), nameof(Label), nameof(Counts), nameof(Estimate), nameof(AccessibleName) })
                PropertyChanged?.Invoke(this, new(name));
        }
    }
}
