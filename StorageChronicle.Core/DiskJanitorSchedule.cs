using System.Globalization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

/// <summary>How a stored schedule value was found: never saved, valid, or invalid (paused until saved again).</summary>
public enum StoredScheduleState { Missing, Valid, Invalid, Unreadable }

/// <summary>A stored schedule as read, with why it is off when it is not a valid saved value.</summary>
public sealed record StoredSchedule(DiskJanitorSchedule Schedule, StoredScheduleState State, string? Problem)
{
    /// <summary>True when automatic checks are paused because the value is invalid or unreadable.</summary>
    public bool IsPaused => State is StoredScheduleState.Invalid or StoredScheduleState.Unreadable;
}

public sealed record DiskJanitorSchedule(bool Enabled, int Minutes)
{
    public const int MinimumMinutes = 1;
    public const int MaximumMinutes = 1440;

    /// <summary>
    /// Used when no valid value is saved: off, with a 30-minute suggested interval. A missing value never
    /// grants permission, for System and Data as for enrolled drives; only Save schedule turns checks on.
    /// </summary>
    public static DiskJanitorSchedule Default { get; } = new(false, 30);

    /// <summary>
    /// Reads a stored value the same way the launcher and dispatcher do. Missing means off; a wrong type,
    /// an empty or out-of-range value, or a read failure means paused. Nothing here ever enables checks.
    /// </summary>
    public static StoredSchedule ReadStored(Func<object?> read)
    {
        object? value;
        try { value = read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(Default, StoredScheduleState.Unreadable, "The saved schedule could not be read.");
        }
        if (value is null)
            return new(Default, StoredScheduleState.Missing, null);
        if (value is not string text)
            return new(Default, StoredScheduleState.Invalid, "The saved schedule has the wrong type.");
        try { return new(Parse(text), StoredScheduleState.Valid, null); }
        catch (ArgumentException ex) { return new(Default, StoredScheduleState.Invalid, ex.Message); }
    }

    public static DiskJanitorSchedule Parse(string value)
    {
        var match = Regex.Match(value, @"\A([01]):([1-9][0-9]{0,3})\z");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
            || minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        return new(match.Groups[1].Value == "1", minutes);
    }

    /// <summary>
    /// Earliest time the scheduled dispatcher (DiskJanitorSchedule.ps1, Test-DiskJanitorDue)
    /// will consider this drive due, or null when automatic checks are off. A check is due
    /// once a full interval (less 5 seconds) has passed since the last check, at least one
    /// interval has passed since sign-in, and a sign-in-aligned interval boundary has passed
    /// since the last check made during this sign-in. The task polls every minute, so the
    /// check itself starts at the first poll at or after the returned time. A result that
    /// is already in the past means the check is due now.
    /// </summary>
    public DateTime? NextCheckUtc(DateTime signInUtc, DateTime? lastCheckUtc)
    {
        if (!Enabled)
            return null;
        if (Minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");

        TimeSpan interval = TimeSpan.FromMinutes(Minutes);
        DateTime next = signInUtc + interval; // first sign-in slot
        if (lastCheckUtc is { } last)
        {
            DateTime afterInterval = last + interval - TimeSpan.FromSeconds(5);
            if (afterInterval > next) next = afterInterval;
            if (last >= signInUtc)
            {
                // The next sign-in-aligned boundary strictly after the last check.
                long slot = (long)Math.Floor((last - signInUtc).TotalMinutes / Minutes) + 1;
                DateTime boundary = signInUtc + TimeSpan.FromMinutes(slot * Minutes);
                if (boundary > next) next = boundary;
            }
        }
        return next;
    }

    /// <summary>
    /// Whether a poll at <paramref name="nowUtc"/> runs this drive. Mirrors Test-DiskJanitorDue in
    /// DiskJanitorSchedule.ps1: a full interval (less 5 seconds) since the last check, at least one
    /// interval since sign-in, and a sign-in-aligned boundary passed since the last check. One poll
    /// runs a drive at most once, so sleep, resume and clock jumps never cause a catch-up storm.
    /// </summary>
    public bool IsDue(DateTime signInUtc, DateTime nowUtc, DateTime? lastCheckUtc)
    {
        if (!Enabled)
            return false;
        if (lastCheckUtc is { } last && (nowUtc - last).TotalSeconds < Minutes * 60 - 5)
            return false;
        double slot = Math.Floor((nowUtc - signInUtc).TotalMinutes / Minutes);
        if (slot < 1)
            return false;
        if (lastCheckUtc is not { } previous || previous < signInUtc)
            return true;
        return previous < signInUtc.AddMinutes(slot * Minutes);
    }

    public string Serialize()
    {
        if (Minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        return FormattableString.Invariant($"{(Enabled ? 1 : 0)}:{Minutes}");
    }
}

/// <summary>
/// What the scheduled dispatcher (DiskJanitorSchedule.ps1) recorded for one drive. The timing anchor
/// (LastAutomaticCheck, also written by Save schedule) is kept apart from the last attempt, the last
/// successful check, the outcome and a pending retry. Older installations have only the anchor; it is
/// used for timing and never shown as a successful check.
/// </summary>
public sealed record DiskJanitorCheckState(
    DateTime? AnchorUtc, DateTime? LastAttemptUtc, DateTime? LastSuccessUtc, string? LastOutcome, DateTime? NextRetryUtc)
{
    public static DiskJanitorCheckState Empty { get; } = new(null, null, null, null, null);

    /// <summary>Value names the dispatcher writes for a drive.</summary>
    public static IReadOnlyList<string> ValueNames(string drive) =>
        [drive + "LastAutomaticCheck", drive + "LastAttempt", drive + "LastAttemptId", drive + "LastSuccessfulCheck",
         drive + "LastOutcome", drive + "NextRetry", drive + "RetryCount"];

    /// <summary>Retry values the app clears when it saves a schedule, so a saved change never inherits a retry.</summary>
    public static IReadOnlyList<string> RetryValueNames(string drive) => [drive + "NextRetry", drive + "RetryCount"];

    public static DiskJanitorCheckState Read(string drive, Func<string, object?> read) => new(
        FileTime(read(drive + "LastAutomaticCheck")), FileTime(read(drive + "LastAttempt")),
        FileTime(read(drive + "LastSuccessfulCheck")), read(drive + "LastOutcome") as string, FileTime(read(drive + "NextRetry")));

    private static DateTime? FileTime(object? value) =>
        value is long time && time > 0 && time <= DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(time) : null;

    /// <summary>The later of the anchor and the last attempt, as Get-DiskJanitorTimingAnchor computes it.</summary>
    public DateTime? TimingAnchorUtc => LastAttemptUtc is { } attempt && (AnchorUtc is not { } anchor || attempt > anchor) ? attempt : AnchorUtc;

    /// <summary>The earlier of the regular next check and a pending retry; null when automatic checks are off.</summary>
    public DateTime? NextCheckUtc(DiskJanitorSchedule schedule, DateTime signInUtc)
    {
        if (schedule.NextCheckUtc(signInUtc, TimingAnchorUtc) is not { } regular)
            return null;
        return NextRetryUtc is { } retry && retry < regular ? retry : regular;
    }

    /// <summary>Mirrors Get-DiskJanitorDispatchReason: regular due, or a pending retry has come.</summary>
    public bool IsDue(DiskJanitorSchedule schedule, DateTime signInUtc, DateTime nowUtc) =>
        schedule.Enabled && (schedule.IsDue(signInUtc, nowUtc, TimingAnchorUtc) || NextRetryUtc is { } retry && nowUtc >= retry);

    /// <summary>The recorded outcome name, such as NoAction, Cleaned, Deferred, Partial, Failed or Unknown.</summary>
    public string? OutcomeName => LastOutcome is { Length: > 0 } text ? text.Split(':', 2)[0].Trim() : null;
}

public enum ScheduledBand { AboveTrigger, Preventive, Urgent }

/// <summary>
/// Scheduled cleanup policy shared by every drive. At or above the preventive trigger nothing runs;
/// from the urgent trigger (inclusive) up to the preventive trigger, preventive cleanup waits for AC
/// power and idle time; below the urgent trigger it runs at once. Equal triggers disable the
/// preventive band. Urgency never overrides safety checks or a disabled schedule.
/// </summary>
public static class ScheduledPolicy
{
    public static ScheduledBand Band(long freeBytes, long urgentBytes, long preventiveBytes) =>
        freeBytes >= preventiveBytes ? ScheduledBand.AboveTrigger
        : freeBytes >= urgentBytes ? ScheduledBand.Preventive
        : ScheduledBand.Urgent;

    /// <summary>Drives due at one poll, in dispatch order. Each runs once and records its own checkpoint.</summary>
    public static IReadOnlyList<string> DueDrives(DateTime signInUtc, DateTime nowUtc,
        IEnumerable<(string Key, DiskJanitorSchedule Schedule, DateTime? LastCheckUtc)> drives) =>
        drives.Where(drive => drive.Schedule.IsDue(signInUtc, nowUtc, drive.LastCheckUtc)).Select(drive => drive.Key).ToList();
}
