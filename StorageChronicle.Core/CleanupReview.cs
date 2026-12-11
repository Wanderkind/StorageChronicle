namespace StorageChronicle.Core;

public enum CleanupSort { Priority, SizeDescending, SizeAscending, Path, Modified }

/// <summary>One reviewed priority group. Inclusion is true (all), false (none) or null (mixed).</summary>
public sealed record CleanupGroupSummary(
    string RuleId,
    string Label,
    int Rank,
    int EligibleCount,
    int SelectedCount,
    long EstimatedBytes,
    long SelectedEstimatedBytes,
    int UnknownAllocationCount,
    int DuplicateCount,
    bool? Inclusion);

/// <summary>
/// The estimate for a selection. Allocated size is used where the engine could measure it; file
/// length is used otherwise and counted as unknown. Neither is guaranteed reclaimed space.
/// </summary>
public sealed record CleanupEstimate(int Count, long LengthBytes, long EstimatedBytes, int UnknownAllocationCount, bool Runnable)
{
    public bool IsEstimate => true;
}

public sealed record CleanupQueryResult(IReadOnlyList<string> VisibleIds, int HiddenSelectedCount);

/// <summary>
/// Display and estimate rules for a reviewed preview, independent of WPF. A file contributes
/// once, at its earliest approved priority, even if the same identity appears again.
/// Filtering and sorting change only what is shown, never the selection.
/// </summary>
public static class CleanupReview
{
    /// <summary>Entry IDs that duplicate an identity already listed at an earlier priority.</summary>
    public static IReadOnlySet<string> Duplicates(CleanupPlan plan)
    {
        var owners = new Dictionary<string, CleanupEntry>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in plan.Entries.OrderBy(entry => entry.Rank))
        {
            if (owners.TryAdd(entry.Identity, entry))
                continue;
            duplicates.Add(entry.Id);
        }
        return duplicates;
    }

    private static long Estimate(CleanupEntry entry) => entry.AllocatedBytes ?? entry.Length;

    public static IReadOnlyList<CleanupGroupSummary> Groups(CleanupSelection selection)
    {
        var duplicates = Duplicates(selection.Plan);
        return selection.Plan.Entries
            .GroupBy(entry => entry.RuleId, StringComparer.Ordinal)
            .Select(group =>
            {
                var owned = group.Where(entry => !duplicates.Contains(entry.Id)).ToList();
                var selected = owned.Where(entry => selection.IsSelected(entry.Id)).ToList();
                bool? inclusion = owned.Count == 0 ? false : selected.Count == owned.Count ? true : selected.Count == 0 ? false : null;
                var first = group.First();
                return new CleanupGroupSummary(group.Key, first.RuleLabel, group.Min(entry => entry.Rank), owned.Count, selected.Count,
                    owned.Sum(Estimate), selected.Sum(Estimate), owned.Count(entry => entry.AllocatedBytes is null),
                    group.Count() - owned.Count, inclusion);
            })
            .OrderBy(group => group.Rank).ThenBy(group => group.Label, StringComparer.CurrentCulture)
            .ToList();
    }

    public static CleanupSelection SetGroup(CleanupSelection selection, string ruleId, bool include) =>
        selection.Set(selection.Plan.Entries.Where(entry => entry.RuleId == ruleId).Select(entry => entry.Id), include);

    public static CleanupEstimate Estimate(CleanupSelection selection)
    {
        var duplicates = Duplicates(selection.Plan);
        var selected = selection.Plan.Entries.Where(entry => !duplicates.Contains(entry.Id) && selection.IsSelected(entry.Id)).ToList();
        return new(selected.Count, selected.Sum(entry => entry.Length), selected.Sum(Estimate),
            selected.Count(entry => entry.AllocatedBytes is null), selection.Plan.Complete && selected.Count > 0);
    }

    public static CleanupQueryResult Query(CleanupSelection selection, string? filter, CleanupSort sort, string? ruleId = null)
    {
        var plan = selection.Plan;
        var duplicates = Duplicates(plan);
        var index = plan.Entries.Select((entry, i) => (entry, i)).ToDictionary(pair => pair.entry.Id, pair => pair.i, StringComparer.Ordinal);
        bool Matches(CleanupEntry entry) =>
            (ruleId is null || entry.RuleId == ruleId) &&
            (string.IsNullOrWhiteSpace(filter) ||
             entry.Path.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase) ||
             entry.RuleLabel.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase));
        var visible = plan.Entries.Where(Matches);
        visible = sort switch
        {
            CleanupSort.SizeDescending => visible.OrderByDescending(entry => entry.Length).ThenBy(entry => index[entry.Id]),
            CleanupSort.SizeAscending => visible.OrderBy(entry => entry.Length).ThenBy(entry => index[entry.Id]),
            CleanupSort.Path => visible.OrderBy(entry => entry.Path, StringComparer.CurrentCultureIgnoreCase),
            CleanupSort.Modified => visible.OrderBy(entry => entry.LastWriteFileTimeUtc).ThenBy(entry => index[entry.Id]),
            _ => visible.OrderBy(entry => entry.Rank).ThenBy(entry => index[entry.Id])
        };
        var visibleIds = visible.Select(entry => entry.Id).ToList();
        var shown = visibleIds.ToHashSet(StringComparer.Ordinal);
        var identitiesShown = plan.Entries.Where(entry => shown.Contains(entry.Id)).Select(entry => entry.Identity).ToHashSet(StringComparer.Ordinal);
        int hidden = plan.Entries.Count(entry => !duplicates.Contains(entry.Id) && selection.IsSelected(entry.Id) &&
            !shown.Contains(entry.Id) && !identitiesShown.Contains(entry.Identity));
        return new(visibleIds, hidden);
    }
}
