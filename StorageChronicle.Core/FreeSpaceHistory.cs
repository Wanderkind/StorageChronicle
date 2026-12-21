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

/// <summary>
/// The outcome for one drive: the stored reading, or why nothing was stored. <see cref="VolumeRoot"/> is the
/// verified mount when <see cref="Located"/> is true. For an enrolled drive that could not be found it is only
/// the drive's display name: its previous drive letter is never used in its place.
/// </summary>
public sealed record DriveRecordOutcome(string VolumeRoot, DriveRecordStatus Status, VolumeMeasurement? Saved, string? Reason, bool Located = true);

public sealed record RecordingResult(IReadOnlyList<DriveRecordOutcome> Outcomes)
{
    public int Attempted => Outcomes.Count;
    public int SavedCount => Outcomes.Count(outcome => outcome.Status == DriveRecordStatus.Saved);
    public bool AnySaved => SavedCount > 0;

    /// <summary>The outcome of the drive mounted at <paramref name="volumeRoot"/>. A drive that was not found has no mount and never matches.</summary>
    public DriveRecordOutcome? For(string? volumeRoot) => volumeRoot is null ? null
        : Outcomes.FirstOrDefault(outcome => outcome.Located && string.Equals(outcome.VolumeRoot, volumeRoot, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// One drive to record. <see cref="ResolveMount"/> returns the verified mount, null when the drive is not
/// connected, or throws when the lookup fails. A candidate carries no drive letter of its own: where the
/// drive is mounted is known only once <see cref="ResolveMount"/> has answered.
/// </summary>
public sealed record RecordingCandidate(string Label, Func<string?> ResolveMount);

public static class RecordingCandidates
{
    /// <summary>
    /// Candidates for enrolled drive profiles. The system and data drives use their own mount. An added drive
    /// is found by its volume identity each time; the drive letter stored at enrollment is not used at all,
    /// neither to record the drive nor to decide which drive is on screen. Each lookup runs by itself later,
    /// so one failing lookup cannot stop the other drives.
    /// </summary>
    public static IReadOnlyList<RecordingCandidate> FromProfiles(IEnumerable<DriveProfile> profiles, Func<string, string?> findMount) =>
        profiles.Select(profile => profile.Role == DriveRole.Extra
            ? new RecordingCandidate(SafeLabel(profile.DisplayName),
                () => profile.VolumeId is { Length: > 0 } id ? findMount(id) : throw new InvalidDataException("the drive has no stored volume identity"))
            : new RecordingCandidate(SafeLabel(profile.Mount), () => profile.Mount)).ToList();

    public static IReadOnlyList<RecordingCandidate> FromMounts(IEnumerable<string> mounts) =>
        mounts.Where(mount => !string.IsNullOrWhiteSpace(mount)).Select(mount => new RecordingCandidate(SafeLabel(mount), () => mount)).ToList();

    // A name for messages: one line, bounded, never empty.
    private static string SafeLabel(string? name)
    {
        string text = new string((name ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (text.Length == 0) text = "Unnamed drive";
        return text.Length <= 40 ? text : text[..40] + "…";
    }
}

/// <summary>
/// One recording request: each distinct connected drive is probed and stored once. Drives are worked on
/// independently, so a slow lookup or probe on one drive never delays the drive on screen, and every
/// drive reports its outcome as soon as it has one.
/// <para>
/// Writes are serialised by one write turn, so the request never contends with itself for the database.
/// A drive that has its reading waits until it is given the turn, writes, and gives the turn back. The
/// turn is given under one lock, at the moment it becomes free, from the state as it is then: no drive
/// holds a place in a queue, so nothing decided earlier can outlive a change of selection, and no drive
/// holds the turn while it waits for another drive.
/// </para>
/// <para>
/// Who gets a free turn (<see cref="MayWrite"/>): the drive on screen, if it is waiting. Which drive that
/// is, is decided only by verified mounts: a drive is "on screen" when the mount its lookup returned
/// equals the current selection. While the on-screen drive has no outcome yet, no other drive is given
/// the turn. Once it has an outcome (whatever it is), or once every lookup has answered and none of them
/// is the selected drive, or when nothing is selected, the waiting drives are given the turn in drive
/// order. A write that has begun always finishes. The selection can change at any time; every waiting
/// drive then looks again.
/// </para>
/// </summary>
public sealed class FreeSpaceRecording
{
    private sealed class Unit(RecordingCandidate candidate, int order)
    {
        public RecordingCandidate Candidate { get; } = candidate;
        public int Order = order;     // a duplicate profile listed earlier lends this drive its place in the report
        public string? Mount;         // the verified mount; null until resolved, and for a drive that was not found or is a duplicate
        public bool Resolved;         // the lookup has answered, one way or the other
        public bool Waiting;          // it has its reading and waits to be given the write turn
        public bool Finished;         // the drive has its outcome
        public bool Duplicate;
        public DriveRecordOutcome? Outcome;
    }

    private readonly List<Unit> _units;
    private readonly Func<string, VolumeProbe> _probe;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<VolumeMeasurement, VolumeMeasurement> _save;
    private readonly Action<DriveRecordOutcome>? _onOutcome;
    private readonly Dictionary<string, Unit> _claimed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _turns = new(); // guards the fields of every Unit, _claimed, _selected and _writing
    private string? _selected;
    private Unit? _writing;                 // the drive that holds the write turn; null when the turn is free

    /// <summary>
    /// Diagnostics for tests and the sandbox: called with a stage and a verified mount. "ready": the drive has
    /// its reading and now waits for its turn to write. "writing": it has been given the turn. "written": it
    /// has given the turn back. "ready" and "writing" are reported in the order in which they take effect.
    /// The callback must not call back into this object.
    /// </summary>
    public Action<string, string>? Trace { get; init; }

    /// <param name="priorityMount">The drive whose history is on screen; its reading is stored before any other drive may write.</param>
    /// <param name="onOutcome">Called once per drive, from a worker thread, as soon as that drive has an outcome.</param>
    public FreeSpaceRecording(IEnumerable<RecordingCandidate> candidates, Func<string, VolumeProbe> probe, Func<DateTimeOffset> clock,
        Func<VolumeMeasurement, VolumeMeasurement> save, string? priorityMount = null, Action<DriveRecordOutcome>? onOutcome = null)
    {
        _units = candidates.Select((candidate, index) => new Unit(candidate, index)).ToList();
        _probe = probe;
        _clock = clock;
        _save = save;
        _onOutcome = onOutcome;
        _selected = priorityMount;
    }

    /// <summary>The selection changed: the drive now on screen goes first, wherever its lookup stands.</summary>
    public void Prioritize(string? mount)
    {
        lock (_turns)
        {
            _selected = mount;
            Monitor.PulseAll(_turns);
        }
    }

    /// <summary>Works on every drive at once and completes when all of them have an outcome.</summary>
    public async Task<RecordingResult> RunAsync()
    {
        await Task.WhenAll(_units.Select(unit => Task.Run(() => Process(unit, concurrent: true)))).ConfigureAwait(false);
        return Result();
    }

    /// <summary>Works on the drives one after another, in order. For callers that need a fixed sequence.</summary>
    public RecordingResult Run()
    {
        foreach (var unit in _units)
            Process(unit, concurrent: false);
        return Result();
    }

    private RecordingResult Result()
    {
        lock (_turns)
            return new(_units.Where(unit => !unit.Duplicate && unit.Outcome is not null).OrderBy(unit => unit.Order).Select(unit => unit.Outcome!).ToList());
    }

    // "c:" and "c:\" are the drive root "C:\": one spelling per drive, so one history per drive.
    private static string NormalizeRoot(string mount)
    {
        string text = mount.Trim();
        return text.Length is 2 or 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && (text.Length == 2 || text[2] == '\\')
            ? char.ToUpperInvariant(text[0]) + ":\\"
            : text;
    }

    private static bool Matches(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private void Process(Unit unit, bool concurrent)
    {
        DriveRecordOutcome? outcome = null;
        try
        {
            outcome = Work(unit, concurrent);
            // Reported before any waiting drive may write, so the drive on screen is also shown first.
            if (outcome is not null)
                _onOutcome?.Invoke(outcome);
        }
        finally
        {
            // Whatever happened, this drive no longer holds anyone back.
            lock (_turns)
            {
                unit.Outcome = outcome;
                unit.Resolved = unit.Finished = true;
                Monitor.PulseAll(_turns);
            }
        }
    }

    // Call with _turns held. True when the write turn is free and this waiting drive is the one to get it,
    // judged from the selection and the verified mounts as they are now.
    private bool MayWrite(Unit unit)
    {
        if (_writing is not null)
            return false;                                // a write that has begun always finishes first
        var onScreen = _selected is null ? null : _units.FirstOrDefault(other => Matches(other.Mount, _selected));
        if (onScreen is { Finished: false })
            return ReferenceEquals(onScreen, unit);      // only the drive on screen, as soon as it is waiting
        if (_selected is not null && onScreen is null && !_units.All(other => other.Resolved))
            return false;                                // a lookup still out could turn out to be the drive on screen
        // Nothing on screen is still to come: the waiting drives take the turn in drive order.
        return ReferenceEquals(unit, _units.Where(other => other.Waiting).MinBy(other => other.Order));
    }

    private DriveRecordOutcome? Work(Unit unit, bool concurrent)
    {
        string label = unit.Candidate.Label;
        string? mount;
        try { mount = unit.Candidate.ResolveMount(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException)
        {
            return new(label, DriveRecordStatus.Unavailable, null, "could not be located: " + ex.Message, Located: false);
        }
        if (string.IsNullOrWhiteSpace(mount))
            return new(label, DriveRecordStatus.Unavailable, null, "not connected", Located: false);
        mount = NormalizeRoot(mount);
        lock (_turns)
        {
            if (_claimed.TryGetValue(mount.TrimEnd('\\'), out var owner))
            {
                // Another profile already covers this mount: one attempt per connected drive, reported once.
                unit.Duplicate = true;
                owner.Order = Math.Min(owner.Order, unit.Order);
                return null;
            }
            _claimed.Add(mount.TrimEnd('\\'), unit);
            // From here on this drive is known by its verified mount, so priority is looked at again.
            unit.Mount = mount;
            unit.Resolved = true;
            Monitor.PulseAll(_turns);
        }

        VolumeProbe reading;
        try { reading = _probe(mount); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(mount, DriveRecordStatus.Unavailable, null, ex.Message);
        }
        if (reading.Unavailable is not null || reading.FreeBytes is not >= 0)
            return new(mount, DriveRecordStatus.Unavailable, null, reading.Unavailable ?? "free space was not reported"); // unavailable is not zero
        var measured = new VolumeMeasurement(mount, _clock(), reading.FreeBytes, reading.CapacityBytes, FreeSpaceRecorder.Source);

        // Wait for the write turn and take it in one step, so the decision is always made from the latest state.
        lock (_turns)
        {
            unit.Waiting = true;
            Trace?.Invoke("ready", mount);
            Monitor.PulseAll(_turns);                    // a drive earlier in drive order may now be the one to go
            while (concurrent ? !MayWrite(unit) : _writing is not null)
                Monitor.Wait(_turns);
            unit.Waiting = false;
            _writing = unit;
            Trace?.Invoke("writing", mount);
        }
        try
        {
            return new(mount, DriveRecordStatus.Saved, _save(measured), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
        {
            return new(mount, DriveRecordStatus.Failed, null, ex.Message);
        }
        finally
        {
            // Give the turn back whatever the write did, and let every waiting drive look again.
            lock (_turns)
            {
                _writing = null;
                Monitor.PulseAll(_turns);
            }
            Trace?.Invoke("written", mount);
        }
    }
}

/// <summary>A reading that was committed, and the recording attempt that stored it.</summary>
public sealed record SavedReading(int Attempt, VolumeMeasurement Measurement);

/// <summary>
/// Records the current free space of each distinct connected drive once. A drive that cannot be
/// measured or stored gets its own outcome and never stops the others. Nothing is recorded for an
/// unavailable drive: unavailable is not zero.
/// </summary>
public static class FreeSpaceRecorder
{
    public const string Source = "Recorded on dashboard";

    /// <summary>Records the given mounts one after another. See <see cref="FreeSpaceRecording"/> for the concurrent form.</summary>
    public static RecordingResult Record(IEnumerable<string> mounts, Func<string, VolumeProbe> probe, Func<DateTimeOffset> clock,
        Func<VolumeMeasurement, VolumeMeasurement> save) =>
        new FreeSpaceRecording(RecordingCandidates.FromMounts(mounts), probe, clock, save).Run();

    private static string Name(DriveRecordOutcome outcome) => outcome.Located ? Name(outcome.VolumeRoot) : outcome.VolumeRoot;
    private static string Name(string root) => root.TrimEnd('\\').ToUpperInvariant();

    /// <summary>For example "C: recorded at 14:32:08 · 18.42 GiB free".</summary>
    public static string DescribeSaved(VolumeMeasurement saved, CultureInfo? culture = null, TimeZoneInfo? zone = null) =>
        $"{Name(saved.VolumeRoot)} recorded at {TimeZoneInfo.ConvertTime(saved.ObservedUtc, zone ?? TimeZoneInfo.Local).ToString("HH:mm:ss", CultureInfo.InvariantCulture)} · " +
        $"{CleanupPolicy.FormatGiB(saved.FreeBytes, culture ?? CultureInfo.CurrentCulture)} free";

    private static string One(DriveRecordOutcome outcome, CultureInfo culture, TimeZoneInfo zone) => outcome.Status == DriveRecordStatus.Saved
        ? DescribeSaved(outcome.Saved!, culture, zone)
        : $"{Name(outcome)} was not recorded ({(outcome.Status == DriveRecordStatus.Unavailable ? "unavailable: " : "could not be saved: ")}{outcome.Reason})";

    /// <summary>
    /// Persistent feedback for one finished recording, leading with the selected drive. For example
    /// "C: recorded at 14:32:08 · 18.42 GiB free · 2 of 2 drives saved."
    /// </summary>
    public static string Describe(RecordingResult result, string? selectedDrive, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        zone ??= TimeZoneInfo.Local;
        if (result.Attempted == 0)
            return "Nothing was recorded: no connected drive was found.";

        var selected = result.For(selectedDrive);
        string total = $"{result.SavedCount:N0} of {result.Attempted:N0} drives saved";
        // Other drives are named whenever they explain the total: every failure, and every save when the selected drive has none.
        var others = result.Outcomes.Where(outcome => !ReferenceEquals(outcome, selected) &&
            (outcome.Status != DriveRecordStatus.Saved || selected is not { Status: DriveRecordStatus.Saved })).Select(outcome => One(outcome, culture, zone)).ToList();
        string text = (selected is not null ? One(selected, culture, zone) + " · " : "") + total + "." + (others.Count > 0 ? " " + string.Join(". ", others) + "." : "");
        if (!result.AnySaved)
            text = "Nothing was recorded. " + text + " The history shown is from before this attempt.";
        else if (selected is null && selectedDrive is not null)
            text += $" {Name(selectedDrive)} was not part of this recording.";
        return text;
    }

    /// <summary>Feedback while a recording is still running: what each finished drive did, and that others are pending.</summary>
    public static string DescribeProgress(IReadOnlyList<DriveRecordOutcome> finished, string? selectedDrive, bool notShown = false,
        CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        zone ??= TimeZoneInfo.Local;
        if (finished.Count == 0)
            return "Recording free space…";
        var ordered = finished.OrderByDescending(outcome => outcome.Located && selectedDrive is not null &&
            string.Equals(outcome.VolumeRoot, selectedDrive, StringComparison.OrdinalIgnoreCase)).Select(outcome => One(outcome, culture, zone));
        return string.Join(". ", ordered) + "." + (notShown ? " A saved reading is not shown yet because history could not reload." : "") +
            " Still recording other drives…";
    }

    /// <summary>
    /// The whole feedback line: the latest attempt (<paramref name="attemptText"/>, from <see cref="Describe"/>
    /// or a failure message), readings that are saved but could not be shown, and readings from earlier
    /// attempts that have just been shown. A failed attempt stays a failure even when an earlier attempt's
    /// reading is recovered, and a recovered reading is always named with its own time and value.
    /// </summary>
    public static string DescribeFeedback(int attempt, string attemptText, IReadOnlyList<SavedReading> unshown,
        IReadOnlyList<SavedReading> recovered, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        zone ??= TimeZoneInfo.Local;
        string List(IEnumerable<SavedReading> readings) => string.Join("; ", readings.Select(reading => DescribeSaved(reading.Measurement, culture, zone)));
        string text = attemptText;
        if (unshown.Any(reading => reading.Attempt == attempt))
            text = "Saved. History could not reload. " + text;
        else if (recovered.Any(reading => reading.Attempt == attempt))
            text += " History reloaded.";
        var earlierUnshown = unshown.Where(reading => reading.Attempt != attempt).ToList();
        if (earlierUnshown.Count > 0)
            text += " Saved earlier and not shown yet: " + List(earlierUnshown) + ".";
        var earlierRecovered = recovered.Where(reading => reading.Attempt != attempt).ToList();
        if (earlierRecovered.Count > 0)
            text += " Now shown from an earlier recording: " + List(earlierRecovered) + ".";
        if (unshown.Count > 0)
            text += " Retry display reads the stored history again and records nothing.";
        return text;
    }
}

/// <summary>
/// Orders overlapping history reads. Each read takes a number when it starts. A result is shown only
/// if it is newer than what is already shown, so a slow earlier read can never replace newer data,
/// and a failure is reported only if no newer read has started or been shown. When a reading is
/// committed, every read that started before it becomes obsolete: neither its result nor its error
/// may change the screen, even if the read that follows the commit fails.
/// </summary>
public sealed class HistoryLoadTracker
{
    private long _started;
    private long _applied;
    private long _obsoleteThrough;

    public long Begin() => ++_started;

    /// <summary>A reading was committed: every read started so far predates it.</summary>
    public void Commit() => _obsoleteThrough = _started;

    /// <summary>True when the read started before the latest commit.</summary>
    public bool IsObsolete(long id) => id <= _obsoleteThrough;

    /// <summary>True when this read's result may be shown; it then becomes the shown result.</summary>
    public bool TryApply(long id)
    {
        if (id <= _applied || IsObsolete(id)) return false;
        _applied = id;
        return true;
    }

    /// <summary>True when data from this read, or from a read started after it, is on screen.</summary>
    public bool IsShown(long id) => _applied >= id;

    /// <summary>A failed read matters only when it is the newest read, nothing newer is shown and no commit followed it.</summary>
    public bool ShouldReportFailure(long id) => id == _started && id > _applied && !IsObsolete(id);
}

/// <summary>What one applied history read confirmed: every pending reading it shows, and those shown only now after an earlier read had failed.</summary>
public sealed record ReadConfirmation(IReadOnlyList<SavedReading> Shown, IReadOnlyList<SavedReading> Recovered);

/// <summary>
/// Tracks readings that are committed but not yet confirmed on screen. A reading is confirmed only
/// when a current history read contains its row identity for its drive; until then it stays pending,
/// and once a current read has failed, the warning and the retry action stay. Each reading keeps the
/// attempt that stored it, so a later attempt, whether it fails or succeeds, can never take over or
/// discard an earlier unresolved save.
/// </summary>
public sealed class SavedReadingTracker
{
    private sealed class Entry(SavedReading reading)
    {
        public SavedReading Reading { get; } = reading;
        public bool ReadFailed;
    }

    private readonly List<Entry> _pending = [];

    public HistoryLoadTracker Loads { get; } = new();

    /// <summary>Committed readings no read has confirmed on screen yet.</summary>
    public IReadOnlyList<SavedReading> Pending => _pending.Select(entry => entry.Reading).ToList();

    /// <summary>Committed readings that a current read has failed to show.</summary>
    public IReadOnlyList<SavedReading> Unshown => _pending.Where(entry => entry.ReadFailed).Select(entry => entry.Reading).ToList();

    /// <summary>True when a current read has failed and committed readings are still not shown.</summary>
    public bool NeedsRetry => _pending.Any(entry => entry.ReadFailed);

    /// <summary>True while a committed reading has neither been shown nor had a current read fail: a read is still owed.</summary>
    public bool HasUnsettled => _pending.Any(entry => !entry.ReadFailed);

    /// <summary>A reading was committed. Reads that started earlier can no longer be shown or reported.</summary>
    public void Committed(int attempt, VolumeMeasurement saved)
    {
        Loads.Commit();
        if (saved.SampleId is not null && _pending.All(entry => entry.Reading.Measurement.SampleId != saved.SampleId))
            _pending.Add(new(new(attempt, saved)));
    }

    /// <summary>
    /// A current read was applied. Confirms the pending readings it contains, by row identity and drive.
    /// A pending reading the read does not contain stays exactly as it was.
    /// </summary>
    public ReadConfirmation ReadApplied(IReadOnlyList<VolumeMeasurement> shown)
    {
        var ids = shown.Where(item => item.SampleId is not null).Select(item => (item.SampleId!, item.VolumeRoot.ToUpperInvariant())).ToHashSet();
        var confirmed = _pending.Where(entry => ids.Contains((entry.Reading.Measurement.SampleId!, entry.Reading.Measurement.VolumeRoot.ToUpperInvariant()))).ToList();
        foreach (var entry in confirmed)
            _pending.Remove(entry);
        // A successful current read that lacks a committed row has not shown it either.
        foreach (var entry in _pending)
            entry.ReadFailed = true;
        return new(confirmed.Select(entry => entry.Reading).ToList(), confirmed.Where(entry => entry.ReadFailed).Select(entry => entry.Reading).ToList());
    }

    /// <summary>A current read failed: every reading pending now needs the retry action.</summary>
    public void ReadFailed()
    {
        foreach (var entry in _pending)
            entry.ReadFailed = true;
    }
}
