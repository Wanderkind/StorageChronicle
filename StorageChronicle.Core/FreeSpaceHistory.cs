using System.Globalization;
using Microsoft.Data.Sqlite;

namespace StorageChronicle.Core;

/// <summary>
/// One immutable view of the free-space history: the drives that have readings, the selected drive
/// and its series. The chart, latest reading, count, summary and table are all derived from one
/// instance, so they can never disagree.
/// </summary>
public sealed record FreeSpaceHistoryView(IReadOnlyList<string> Drives, string? SelectedDrive, FreeSpaceSeries? Series)
{
    public static FreeSpaceHistoryView Empty { get; } = new([], null, null);

    public int ReadingCount => Series?.Points.Count ?? 0;

    /// <summary>The newest valid reading of the selected drive, or null when there is none.</summary>
    public FreeSpacePoint? Latest => Series is { Points.Count: > 0 } series ? series.Points[^1] : null;

    /// <summary>Readings for the table, newest first.</summary>
    public IReadOnlyList<FreeSpacePoint> NewestFirst => Series is null ? [] : Series.Points.Reverse().ToList();
}

public static class FreeSpaceHistory
{
    /// <summary>Drives that have at least one stored reading, in a stable order.</summary>
    public static IReadOnlyList<string> Drives(IEnumerable<VolumeMeasurement> measurements) =>
        measurements.Select(item => item.VolumeRoot.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>Keeps the current selection when that drive still has readings; otherwise the first drive.</summary>
    public static string? ReconcileSelection(IReadOnlyList<string> drives, string? current) =>
        current is not null && drives.FirstOrDefault(drive => string.Equals(drive, current, StringComparison.OrdinalIgnoreCase)) is { } kept
            ? kept
            : drives.FirstOrDefault();

    /// <summary>Builds the view for the given readings. The series is rebuilt even when the selection is unchanged.</summary>
    public static FreeSpaceHistoryView Build(IReadOnlyList<VolumeMeasurement> measurements, string? currentSelection)
    {
        var drives = Drives(measurements);
        string? selected = ReconcileSelection(drives, currentSelection);
        return new(drives, selected, selected is null ? null : DashboardSummary.BuildSeries(selected, measurements));
    }

    /// <summary>
    /// Chronological order with a deterministic tie-break for identical timestamps: snapshot start,
    /// snapshot end, then recorded readings, each by row identity, then by source.
    /// </summary>
    public static int Compare(VolumeMeasurement a, VolumeMeasurement b)
    {
        int byTime = a.ObservedUtc.UtcDateTime.CompareTo(b.ObservedUtc.UtcDateTime);
        if (byTime != 0) return byTime;
        var (rankA, rowA) = SampleOrder(a.SampleId);
        var (rankB, rowB) = SampleOrder(b.SampleId);
        if (rankA != rankB) return rankA.CompareTo(rankB);
        if (rowA != rowB) return rowA.CompareTo(rowB);
        return string.CompareOrdinal(a.Source, b.Source);
    }

    // "s:<snapshot>:start", "s:<snapshot>:end" and "m:<row>"; unknown identities sort last.
    private static (int Rank, long Row) SampleOrder(string? sampleId)
    {
        if (sampleId is null) return (3, 0);
        string[] parts = sampleId.Split(':');
        if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long row))
        {
            if (parts[0] == "s" && parts.Length == 3) return (parts[2] == "start" ? 0 : 1, row);
            if (parts[0] == "m" && parts.Length == 2) return (2, row);
        }
        return (3, 0);
    }
}

/// <summary>What reading a drive returned: free space, or the reason it could not be measured (never a zero).</summary>
public sealed record VolumeProbe(long? FreeBytes, long? CapacityBytes, string? Unavailable)
{
    public static VolumeProbe Measured(long freeBytes, long? capacityBytes) => new(freeBytes, capacityBytes, null);
    public static VolumeProbe NotMeasured(string reason) => new(null, null, reason);
}

public enum DriveRecordStatus { Saved, Unavailable, Failed }

/// <summary>The outcome for one drive: the stored reading, or why nothing was stored.</summary>
public sealed record DriveRecordOutcome(string VolumeRoot, DriveRecordStatus Status, VolumeMeasurement? Saved, string? Reason);

public sealed record RecordingResult(IReadOnlyList<DriveRecordOutcome> Outcomes)
{
    public int Attempted => Outcomes.Count;
    public int SavedCount => Outcomes.Count(outcome => outcome.Status == DriveRecordStatus.Saved);
    public bool AnySaved => SavedCount > 0;

    public DriveRecordOutcome? For(string? volumeRoot) => volumeRoot is null ? null
        : Outcomes.FirstOrDefault(outcome => string.Equals(outcome.VolumeRoot, volumeRoot, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Records the current free space of each distinct connected drive once. A drive that cannot be
/// measured or stored gets its own outcome and never stops the others. Nothing is recorded for an
/// unavailable drive: unavailable is not zero.
/// </summary>
public static class FreeSpaceRecorder
{
    public const string Source = "Recorded on dashboard";

    public static RecordingResult Record(IEnumerable<string> mounts, Func<string, VolumeProbe> probe, Func<DateTimeOffset> clock,
        Func<VolumeMeasurement, VolumeMeasurement> save)
    {
        var outcomes = new List<DriveRecordOutcome>();
        foreach (string mount in mounts.Where(mount => !string.IsNullOrWhiteSpace(mount)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            VolumeProbe reading;
            try { reading = probe(mount); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                outcomes.Add(new(mount, DriveRecordStatus.Unavailable, null, ex.Message));
                continue;
            }
            if (reading.Unavailable is not null || reading.FreeBytes is not >= 0)
            {
                outcomes.Add(new(mount, DriveRecordStatus.Unavailable, null, reading.Unavailable ?? "free space was not reported"));
                continue;
            }
            try
            {
                var stored = save(new(mount, clock(), reading.FreeBytes, reading.CapacityBytes, Source));
                outcomes.Add(new(mount, DriveRecordStatus.Saved, stored, null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
            {
                outcomes.Add(new(mount, DriveRecordStatus.Failed, null, ex.Message));
            }
        }
        return new(outcomes);
    }

    /// <summary>
    /// Persistent feedback for one recording, leading with the selected drive. For example
    /// "C: recorded at 14:32:08 · 18.42 GiB free · 2 of 2 drives saved."
    /// </summary>
    public static string Describe(RecordingResult result, string? selectedDrive, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        zone ??= TimeZoneInfo.Local;
        if (result.Attempted == 0)
            return "Nothing was recorded: no connected drive was found.";

        string Name(string root) => root.TrimEnd('\\').ToUpperInvariant();
        string One(DriveRecordOutcome outcome) => outcome.Status == DriveRecordStatus.Saved
            ? $"{Name(outcome.VolumeRoot)} recorded at {TimeZoneInfo.ConvertTime(outcome.Saved!.ObservedUtc, zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture)} · " +
              $"{CleanupPolicy.FormatGiB(outcome.Saved.FreeBytes, culture)} free"
            : $"{Name(outcome.VolumeRoot)} was not recorded ({(outcome.Status == DriveRecordStatus.Unavailable ? "unavailable: " : "could not be saved: ")}{outcome.Reason})";

        var selected = result.For(selectedDrive);
        var parts = new List<string>();
        if (selected is not null)
            parts.Add(One(selected));
        string total = $"{result.SavedCount:N0} of {result.Attempted:N0} drives saved";
        // Other drives are named whenever they explain the total: every failure, and every save when the selected drive has none.
        var others = result.Outcomes.Where(outcome => !ReferenceEquals(outcome, selected) &&
            (outcome.Status != DriveRecordStatus.Saved || selected is not { Status: DriveRecordStatus.Saved })).Select(One).ToList();
        string text = (parts.Count > 0 ? parts[0] + " · " : "") + total + "." + (others.Count > 0 ? " " + string.Join(". ", others) + "." : "");
        if (!result.AnySaved)
            text = "Nothing was recorded. " + text + " The history shown is from before this attempt.";
        else if (selected is null && selectedDrive is not null)
            text += $" {Name(selectedDrive)} was not part of this recording.";
        return text;
    }
}

/// <summary>
/// Orders overlapping history reads. Each read takes a number when it starts. A result is shown only
/// if it is newer than what is already shown, so a slow earlier read can never replace newer data,
/// and a failure is reported only if no newer read has started or been shown.
/// </summary>
public sealed class HistoryLoadTracker
{
    private long _started;
    private long _applied;

    public long Begin() => ++_started;

    /// <summary>True when this read's result may be shown; it then becomes the shown result.</summary>
    public bool TryApply(long id)
    {
        if (id <= _applied) return false;
        _applied = id;
        return true;
    }

    /// <summary>True when data from this read, or from a read started after it, is on screen.</summary>
    public bool IsShown(long id) => _applied >= id;

    /// <summary>A failed read matters only when it is the newest read and nothing newer is shown.</summary>
    public bool ShouldReportFailure(long id) => id == _started && id > _applied;
}
