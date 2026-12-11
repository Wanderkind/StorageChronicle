using System.Collections.Immutable;

namespace StorageChronicle.Core;

/// <summary>
/// Structural checks for cleanup plans and requests. The engine performs equivalent
/// checks and additionally revalidates eligibility and identity against the live volume.
/// </summary>
public static class CleanupPlanValidator
{
    private static readonly HashSet<string> Drives = new(StringComparer.Ordinal) { "System", "Data" };

    public static void ValidatePlan(CleanupPlan plan)
    {
        Require(plan.SchemaVersion == CleanupPlan.CurrentSchema,
            $"Unsupported cleanup preview version {plan.SchemaVersion}. Install the matching DiskJanitor engine.");
        Require(!string.IsNullOrWhiteSpace(plan.EngineVersionText) && plan.EngineVersionText.Length <= 40, "The preview is missing its engine version.");
        Require(CleanupPlanSerializer.PlanId().IsMatch(plan.PlanId ?? ""), "The preview has an invalid ID.");
        Require(plan.Drive is not null && Drives.Contains(plan.Drive) || IsProfileDrive(plan.Drive), "The preview names an unknown drive.");
        Require(!string.IsNullOrWhiteSpace(plan.VolumeId) && plan.VolumeId.Length <= 256, "The preview is missing its volume identity.");
        Require(!string.IsNullOrWhiteSpace(plan.DisplayRoot) && plan.DisplayRoot.Length <= 260, "The preview is missing its drive root.");
        Require(CleanupPlanSerializer.Sha256().IsMatch(plan.SettingsRevision ?? "") &&
            CleanupPlanSerializer.Sha256().IsMatch(plan.PrioritiesRevision ?? ""), "The preview is missing its settings revision.");
        Require(plan.Warnings is not null && plan.Skipped is not null && plan.Entries is not null, "The preview is missing required fields.");
        Require(plan.TargetBytes > 0 && plan.FreeBytes >= 0, "The preview has invalid free-space values.");
        Require(plan.Entries!.Length <= CleanupPlanSerializer.MaxEntries, "The preview has too many entries.");
        Require(plan.EntryCount == plan.Entries.Length, "The preview entry count is inconsistent.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in plan.Entries)
        {
            Require(entry is not null, "The preview contains an empty entry.");
            Require(!string.IsNullOrWhiteSpace(entry!.Id) && entry.Id.Length <= 32 && ids.Add(entry.Id), "The preview repeats or omits an entry ID.");
            Require(!string.IsNullOrWhiteSpace(entry.RuleId) && entry.RuleId.Length <= 512, "A preview entry has no rule.");
            Require(entry.RuleLabel is not null && entry.Reason is not null, "A preview entry is missing its label or reason.");
            Require(entry.Rank >= 0, "A preview entry has an invalid priority.");
            Require(IsCanonicalPath(entry.Path), $"A preview entry has an invalid path: {entry.Path}");
            Require(paths.Add(entry.Path), $"The preview repeats a path: {entry.Path}");
            Require(CleanupPlanSerializer.Identity().IsMatch(entry.Identity ?? ""), "A preview entry has an invalid file identity.");
            Require(identities.Add(entry.Identity!), "The preview repeats a file identity.");
            Require(entry.ParentIdentity is null || CleanupPlanSerializer.Identity().IsMatch(entry.ParentIdentity), "A preview entry has an invalid folder identity.");
            Require(entry.Length >= 0 && entry.LastWriteFileTimeUtc > 0 && (entry.AllocatedBytes ?? 0) >= 0, "A preview entry has invalid metadata.");
            total = checked(total + entry.Length);
        }
        Require(total == plan.TotalBytes, "The preview total does not match its entries.");
    }

    public static void ValidateRequest(CleanupPlan plan, CleanupRequest request)
    {
        ValidatePlan(plan);
        Require(plan.Complete, "The preview was incomplete. Preview again before running cleanup.");
        Require(request.SchemaVersion == CleanupRequest.CurrentSchema, "Unsupported cleanup request version.");
        Require(string.Equals(request.PlanId, plan.PlanId, StringComparison.Ordinal), "The request does not belong to this preview.");
        Require(CleanupPlanSerializer.Sha256().IsMatch(request.PlanDigest ?? ""), "The request is missing the preview digest.");
        Require(string.Equals(request.VolumeId, plan.VolumeId, StringComparison.Ordinal), "The drive changed since the preview.");
        Require(request.TargetBytes == plan.TargetBytes, "The target changed since the preview.");
        Require(request.Selected is { Length: > 0 }, "Select at least one reviewed file.");
        var known = plan.Entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in request.Selected!)
        {
            Require(id is not null && seen.Add(id), "The request repeats a selected file.");
            Require(known.Contains(id!), "The request selects a file that was not reviewed.");
        }
        Require(Enum.IsDefined(request.Mode), "Unknown cleanup mode.");
        if (request.Mode == CleanupMode.FreeAmount)
            Require(request.RequestedBytes is > 0, "Enter a positive amount to free.");
        else
            Require(request.RequestedBytes is null, "Only the free-amount mode takes a requested amount.");
    }

    public static void RequireCurrent(CleanupPlan plan, CleanupRevisions current)
    {
        if (!string.Equals(plan.SettingsRevision, current.SettingsRevision, StringComparison.Ordinal) ||
            !string.Equals(plan.PrioritiesRevision, current.PrioritiesRevision, StringComparison.Ordinal))
            throw new InvalidDataException("Cleanup settings or priorities changed since the preview. Preview again.");
    }

    public static bool IsCanonicalPath(string? path)
    {
        if (path is null || path.Length > 32000 || !CleanupPlanSerializer.AbsolutePath().IsMatch(path))
            return false;
        string[] parts = path[3..].Split('\\');
        return parts.All(part => part.Length > 0 && part != "." && part != ".." && !part.EndsWith(' ') && !part.EndsWith('.'));
    }

    // Profile-based drives (preview.10) use "volume:" followed by a hash of the stable volume ID.
    internal static bool IsProfileDrive(string? drive) =>
        drive is not null && drive.StartsWith("volume:", StringComparison.Ordinal) &&
        CleanupPlanSerializer.Sha256().IsMatch(drive["volume:".Length..]);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}

/// <summary>Differences between the reviewed preview and a fresh, read-only recomputation.</summary>
public sealed record CleanupPlanDifference(
    IReadOnlyList<CleanupEntry> NewEntries,
    IReadOnlyList<CleanupEntry> ChangedSelected,
    IReadOnlyList<CleanupEntry> MissingSelected)
{
    /// <summary>Execution is blocked when eligibility grew or a selected file changed.</summary>
    public bool RequiresReview => NewEntries.Count > 0 || ChangedSelected.Count > 0;

    public string Summary()
    {
        var parts = new List<string>();
        if (NewEntries.Count > 0)
            parts.Add($"{NewEntries.Count:N0} newly eligible file(s) appeared since the preview");
        if (ChangedSelected.Count > 0)
            parts.Add($"{ChangedSelected.Count:N0} selected file(s) changed or were replaced");
        if (MissingSelected.Count > 0)
            parts.Add($"{MissingSelected.Count:N0} selected file(s) are no longer present or eligible");
        return parts.Count == 0 ? "No differences since the preview." : string.Join("; ", parts) + ".";
    }
}

public static class CleanupPlanComparer
{
    public static CleanupPlanDifference Compare(CleanupPlan reviewed, CleanupPlan fresh, IEnumerable<string> selectedIds)
    {
        var reviewedByKey = reviewed.Entries.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var freshByKey = fresh.Entries.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var selected = selectedIds.ToHashSet(StringComparer.Ordinal);

        var added = fresh.Entries.Where(entry => !reviewedByKey.ContainsKey(entry.Key)).ToList();
        var changed = new List<CleanupEntry>();
        var missing = new List<CleanupEntry>();
        foreach (var entry in reviewed.Entries.Where(entry => selected.Contains(entry.Id)))
        {
            if (!freshByKey.TryGetValue(entry.Key, out var now))
                missing.Add(entry);
            else if (!entry.SameFile(now))
                changed.Add(now);
        }
        return new(added, changed, missing);
    }
}

/// <summary>
/// A temporary, per-review selection. It is independent of the saved cleanup order and is
/// never persisted. Exclusions follow file identity across later previews.
/// </summary>
public sealed class CleanupSelection
{
    private readonly ImmutableHashSet<string> _excluded;
    private readonly ImmutableHashSet<string> _undecided;

    private CleanupSelection(CleanupPlan plan, ImmutableHashSet<string> excluded, ImmutableHashSet<string> undecided)
    {
        Plan = plan;
        _excluded = excluded;
        _undecided = undecided;
    }

    public CleanupPlan Plan { get; }

    public static CleanupSelection All(CleanupPlan plan) =>
        new(plan, ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal),
            ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal));

    public static CleanupSelection None(CleanupPlan plan) =>
        new(plan, plan.Entries.Select(entry => entry.Id).ToImmutableHashSet(StringComparer.Ordinal),
            ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal));

    public bool IsSelected(string id) => !_excluded.Contains(id) && !_undecided.Contains(id);

    public CleanupSelection Exclude(string id) => Require(id, () => new(Plan, _excluded.Add(id), _undecided.Remove(id)));

    public CleanupSelection Include(string id) => Require(id, () => new(Plan, _excluded.Remove(id), _undecided.Remove(id)));

    public CleanupSelection Set(IEnumerable<string> ids, bool selected)
    {
        var excluded = _excluded.ToBuilder();
        var undecided = _undecided.ToBuilder();
        var known = Plan.Entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            if (!known.Contains(id))
                throw new ArgumentException("Unknown preview entry.", nameof(ids));
            undecided.Remove(id);
            if (selected) excluded.Remove(id);
            else excluded.Add(id);
        }
        return new(Plan, excluded.ToImmutable(), undecided.ToImmutable());
    }

    /// <summary>Selected entries in reviewed priority order.</summary>
    public IReadOnlyList<string> SelectedIds => Plan.Entries.Where(entry => IsSelected(entry.Id))
        .OrderBy(entry => entry.Rank).Select(entry => entry.Id).ToArray();

    /// <summary>Entries whose identity changed since the earlier review; they stay unselected until decided.</summary>
    public IReadOnlyList<string> NeedsDecision => Plan.Entries.Where(entry => _undecided.Contains(entry.Id))
        .Select(entry => entry.Id).ToArray();

    /// <summary>Applies this selection to a newer preview of the same drive.</summary>
    public CleanupSelection CarryTo(CleanupPlan later)
    {
        var earlier = Plan.Entries.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var excluded = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var undecided = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var entry in later.Entries)
        {
            if (!earlier.TryGetValue(entry.Key, out var before))
                continue; // new entries start selected, like any fresh preview
            if (!before.SameFile(entry))
                undecided.Add(entry.Id);
            else if (!IsSelected(before.Id))
                excluded.Add(entry.Id);
        }
        return new(later, excluded.ToImmutable(), undecided.ToImmutable());
    }

    private CleanupSelection Require(string id, Func<CleanupSelection> next) =>
        Plan.Entries.Any(entry => entry.Id == id) ? next() : throw new ArgumentException("Unknown preview entry.", nameof(id));
}

public sealed record CleanupEngineCompatibilityResult(bool CanRun, string Message);

public static class CleanupEngineCompatibility
{
    public const string RequiredCapability = "cleanup-plan-v1";

    public static CleanupEngineCompatibilityResult Evaluate(IEnumerable<string> capabilities, string? engineVersion)
    {
        if (!capabilities.Contains(RequiredCapability, StringComparer.Ordinal))
            return new(false, "The installed DiskJanitor engine predates reviewed cleanup plans. " +
                "Snapshot features remain available. Install the matching engine to preview and run cleanup: " +
                @"powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\diskjanitor\Install-DiskJanitor.ps1");
        if (!Version.TryParse(engineVersion, out var version) || version.Major != 2)
            return new(false, $"DiskJanitor engine version {engineVersion ?? "unknown"} is not compatible with this app. Install the matching engine.");
        return new(true, $"Engine {engineVersion} · compatible");
    }
}
