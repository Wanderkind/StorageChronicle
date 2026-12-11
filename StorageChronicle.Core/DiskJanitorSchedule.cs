using System.Globalization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

public sealed record DiskJanitorSchedule(bool Enabled, int Minutes)
{
    public const int MinimumMinutes = 1;
    public const int MaximumMinutes = 1440;
    public static DiskJanitorSchedule Default { get; } = new(true, 30);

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
