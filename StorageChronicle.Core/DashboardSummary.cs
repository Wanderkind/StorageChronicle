namespace StorageChronicle.Core;

/// <summary>A time-stamped free-space observation of one volume. Null free space means it was not measured.</summary>
public sealed record VolumeMeasurement(string VolumeRoot, DateTimeOffset ObservedUtc, long? FreeBytes, long? CapacityBytes, string Source);

/// <summary>One plotted point; a gap before it means the series must not be drawn as continuous.</summary>
public sealed record FreeSpacePoint(DateTimeOffset ObservedUtc, long FreeBytes, long? CapacityBytes, string Source, bool GapBefore);

public sealed record FreeSpaceSeries(string VolumeRoot, IReadOnlyList<FreeSpacePoint> Points, int MissingMeasurements)
{
    /// <summary>A single point is a reading, not a trend; a line needs at least two points without a gap.</summary>
    public bool CanDrawLine => Points.Count >= 2 && Points.Skip(1).Any(point => !point.GapBefore);
}

public sealed record GrowthFolder(string FolderPath, long KnownNetDeltaBytes, long KnownGrowthBytes, long UnknownGroups);

public enum PreviewEvidenceState { PreviewNeeded, Current, Stale }

public sealed record PreviewEvidence(PreviewEvidenceState State, string Drive, DateTimeOffset? CreatedUtc, int EntryCount, long EstimatedBytes,
    bool Complete, string Message);

/// <summary>The last complete cleanup preview summary for one drive, kept for the dashboard.</summary>
public sealed record CleanupPreviewSummary(int SchemaVersion, string Drive, string VolumeId, DateTimeOffset CreatedUtc, int EntryCount,
    long EstimatedBytes, long LengthBytes, bool Complete);

public enum AutomaticCheckState { Off, Scheduled, Overdue, Unavailable, Disconnected, Paused }

public sealed record AutomaticCheckStatus(string Drive, AutomaticCheckState State, int? IntervalMinutes, DateTime? NextUtc, string Message);

/// <summary>
/// Rules that keep the dashboard honest: free space comes only from real time-stamped
/// measurements (never from summed file sizes), single readings are not drawn as trends, growth
/// totals never double-count a folder and its descendants, and missing evidence says so.
/// </summary>
public static class DashboardSummary
{
    /// <summary>Gaps longer than this many times the median spacing (and at least two days) break the line.</summary>
    public const double GapFactor = 3;

    public static FreeSpaceSeries BuildSeries(string volumeRoot, IEnumerable<VolumeMeasurement> measurements)
    {
        var all = measurements.Where(item => string.Equals(item.VolumeRoot, volumeRoot, StringComparison.OrdinalIgnoreCase)).ToList();
        var valid = all.Where(item => item.FreeBytes is >= 0).OrderBy(item => item.ObservedUtc).ToList();
        var spacings = valid.Zip(valid.Skip(1), (a, b) => (b.ObservedUtc - a.ObservedUtc).TotalMinutes).Where(minutes => minutes > 0).Order().ToList();
        double median = spacings.Count == 0 ? 0 : spacings[spacings.Count / 2];
        double threshold = Math.Max(2 * 24 * 60, median * GapFactor);
        var points = new List<FreeSpacePoint>();
        DateTimeOffset? previous = null;
        foreach (var item in valid)
        {
            bool gap = previous is { } last && (item.ObservedUtc - last).TotalMinutes > threshold;
            points.Add(new(item.ObservedUtc, item.FreeBytes!.Value, item.CapacityBytes, item.Source, gap));
            previous = item.ObservedUtc;
        }
        return new(volumeRoot, points, all.Count - valid.Count);
    }

    /// <summary>
    /// The largest growing folders without double counting: once a folder is listed, its ancestors and
    /// descendants are skipped, so the listed values never overlap.
    /// </summary>
    public static IReadOnlyList<GrowthFolder> TopGrowth(IEnumerable<FolderChange> folders, int count)
    {
        var chosen = new List<GrowthFolder>();
        foreach (var folder in folders.Where(item => item.KnownNetDeltaBytes > 0).OrderByDescending(item => item.KnownNetDeltaBytes))
        {
            if (chosen.Any(existing => Related(existing.FolderPath, folder.FolderPath)))
                continue;
            chosen.Add(new(folder.FolderPath, folder.KnownNetDeltaBytes, folder.KnownGrowthBytes, folder.UnknownAllocationGroups));
            if (chosen.Count == count)
                break;
        }
        return chosen;
    }

    private static bool Related(string a, string b)
    {
        string x = a.TrimEnd('\\', '/'), y = b.TrimEnd('\\', '/');
        return x.Equals(y, StringComparison.OrdinalIgnoreCase) ||
            y.StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase) || x.StartsWith(y + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public static PreviewEvidence DescribePreview(string drive, CleanupPreviewSummary? summary, string? currentVolumeId, DateTimeOffset nowUtc)
    {
        if (summary is null || !summary.Complete)
            return new(PreviewEvidenceState.PreviewNeeded, drive, summary?.CreatedUtc, 0, 0, false, "Preview needed.");
        if (currentVolumeId is not null && !string.Equals(summary.VolumeId, currentVolumeId, StringComparison.Ordinal))
            return new(PreviewEvidenceState.PreviewNeeded, drive, summary.CreatedUtc, 0, 0, false, "Preview needed: the drive changed since the last preview.");
        var age = nowUtc - summary.CreatedUtc;
        bool stale = age > TimeSpan.FromHours(24) || age < TimeSpan.Zero;
        string when = age.TotalHours < 1 ? $"{Math.Max(0, (int)age.TotalMinutes)} min ago" : age.TotalDays < 2 ? $"{(int)age.TotalHours} h ago" : $"{(int)age.TotalDays} days ago";
        return new(stale ? PreviewEvidenceState.Stale : PreviewEvidenceState.Current, drive, summary.CreatedUtc, summary.EntryCount,
            summary.EstimatedBytes, true, stale ? $"From a preview {when}; it may be out of date. Preview again." : $"From a preview {when}.");
    }

    public static AutomaticCheckStatus DescribeSchedule(string drive, DiskJanitorSchedule? schedule, DateTime? signInUtc, DateTime? lastUtc,
        bool connected, DateTime nowUtc) =>
        DescribeAutomaticCheck(drive, schedule, signInUtc, DiskJanitorCheckState.Empty with { AnchorUtc = lastUtc }, connected, nowUtc);

    /// <summary>
    /// The automatic check status from the same timing the dispatcher uses: the later of the anchor and the
    /// last attempt, or an earlier pending retry. A failed or unknown last check is named, never shown as success.
    /// </summary>
    /// <summary>From a stored value: Off when never saved, Paused with a reason when invalid or unreadable.</summary>
    public static AutomaticCheckStatus DescribeAutomaticCheck(string drive, StoredSchedule stored, DateTime? signInUtc,
        DiskJanitorCheckState state, bool connected, DateTime nowUtc)
    {
        if (connected && (stored.IsPaused || state.StateRecordInvalid))
            return new(drive, AutomaticCheckState.Paused, null, null,
                $"Automatic checks are paused: {stored.Problem ?? state.StateRecordProblem} Save a schedule on this drive's tab to replace it.");
        return DescribeAutomaticCheck(drive, stored.Schedule, signInUtc, state, connected, nowUtc);
    }

    public static AutomaticCheckStatus DescribeAutomaticCheck(string drive, DiskJanitorSchedule? schedule, DateTime? signInUtc,
        DiskJanitorCheckState state, bool connected, DateTime nowUtc)
    {
        var status = DescribeTiming(drive, schedule, signInUtc, state, connected, nowUtc);
        return status.State is AutomaticCheckState.Scheduled or AutomaticCheckState.Overdue
            ? status with { Message = status.Message + DescribeLastCheck(state, schedule, signInUtc) }
            : status;
    }

    /// <summary>" Last check …" text from the recorded outcome; empty when nothing was recorded.</summary>
    public static string DescribeLastCheck(DiskJanitorCheckState state, DiskJanitorSchedule? schedule = null, DateTime? signInUtc = null)
    {
        string text = "";
        bool attemptMatchesCurrent = state.Attempt is { } active &&
            (schedule is null
                ? (state.DriveKey is null || active.Drive is null || string.Equals(active.Drive, state.DriveKey, StringComparison.Ordinal))
                : state.AttemptMatchesTiming(schedule));

        if (attemptMatchesCurrent && state.Attempt is { State: "InProgress" } inProgress)
        {
            text = $" Last check {inProgress.StartedUtc.ToLocalTime():g} is in progress or did not finish.";
        }
        else if (attemptMatchesCurrent && state.Attempt is { State: "Interrupted" } interrupted)
        {
            text = $" Last check {interrupted.StartedUtc.ToLocalTime():g} was interrupted before completing.";
        }
        else if (attemptMatchesCurrent && state.Attempt is { State: "Completed", Outcome: { Length: > 0 } attemptOutcome } completed)
        {
            string formatted = string.IsNullOrWhiteSpace(completed.ReasonText)
                ? attemptOutcome
                : $"{attemptOutcome}: {completed.ReasonText}";
            text = FormatTerminalOutcome(attemptOutcome, completed.ReasonText, formatted, completed.StartedUtc);
        }
        else if (state.OutcomeName is { } histOutcome && (state.LastOutcomeAttemptUtc ?? (state.HasStateRecord ? null : state.LastAttemptUtc)) is { } histAttempt)
        {
            string? detail = state.LastOutcome!.Split(':', 2).ElementAtOrDefault(1)?.Trim();
            text = FormatTerminalOutcome(histOutcome, detail, state.LastOutcome!, histAttempt);
        }

        DateTime? retryUtc = schedule is not null && signInUtc is not null
            ? state.ValidRetryFor(schedule, signInUtc)?.DueUtc
            : state.Retry is { } bound && state.Attempt is { State: "Completed", Outcome: "Failed", RetryEligible: true, CompletedUtc: { } comp } issuing &&
              comp >= issuing.StartedUtc && issuing.Id == bound.IssuingAttemptId
                ? bound.DueUtc
                : null;
        if (retryUtc is { } retry &&
            (schedule is null || signInUtc is null || state.NextCheckUtc(schedule, signInUtc) is not { } next || retry <= next))
            text += $" Retry about {retry.ToLocalTime():t}.";
        return text;
    }

    private static string FormatTerminalOutcome(string outcomeName, string? detail, string fullOutcome, DateTime attemptUtc) =>
        outcomeName switch
        {
            "NoAction" or "Cleaned" => $" Last check {attemptUtc.ToLocalTime():g} completed.",
            "Deferred" => $" Last check {attemptUtc.ToLocalTime():g} was deferred: {detail}",
            "Interrupted" => $" Last check {attemptUtc.ToLocalTime():g} was interrupted before completing.",
            _ => $" Last check {attemptUtc.ToLocalTime():g} did not complete ({fullOutcome})."
        };

    private static AutomaticCheckStatus DescribeTiming(string drive, DiskJanitorSchedule? schedule, DateTime? signInUtc,
        DiskJanitorCheckState state, bool connected, DateTime nowUtc)
    {
        if (!connected)
            return new(drive, AutomaticCheckState.Disconnected, schedule?.Minutes, null, "Drive not connected; automatic checks are paused.");
        if (schedule is null)
            return new(drive, AutomaticCheckState.Unavailable, null, null, "Schedule unavailable.");
        if (!schedule.Enabled)
            return new(drive, AutomaticCheckState.Off, schedule.Minutes, null, "Automatic checks are off.");
        if (state.StateRecordInvalid)
            return new(drive, AutomaticCheckState.Paused, null, null,
                $"Automatic checks are paused: {state.StateRecordProblem} Save a schedule on this drive's tab to replace it.");
        if (signInUtc is not { } signIn)
            return new(drive, AutomaticCheckState.Unavailable, schedule.Minutes, null, "The sign-in time is unavailable, so the next check cannot be predicted.");
        if (state.NextCheckUtc(schedule, signIn) is not { } next)
            return new(drive, AutomaticCheckState.Unavailable, schedule.Minutes, null, "The saved schedule timing cannot be represented, so the next check cannot be predicted.");
        bool overdue = nowUtc.Ticks >= DateTime.MinValue.Ticks + 2 * TimeSpan.TicksPerMinute && next < nowUtc.AddMinutes(-2);
        return overdue
            ? new(drive, AutomaticCheckState.Overdue, schedule.Minutes, next, "Overdue: waiting for the scheduled task.")
            : new(drive, AutomaticCheckState.Scheduled, schedule.Minutes, next, $"Every {schedule.Minutes} min.");
    }
}
