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

    public string Serialize()
    {
        if (Minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        return FormattableString.Invariant($"{(Enabled ? 1 : 0)}:{Minutes}");
    }
}
