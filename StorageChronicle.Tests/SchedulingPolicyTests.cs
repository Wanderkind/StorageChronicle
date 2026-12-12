using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class SchedulingPolicyTests
{
    private const long GiB = CleanupPolicy.GiB;

    [Theory]
    [InlineData(15, ScheduledBand.AboveTrigger)]
    [InlineData(16, ScheduledBand.AboveTrigger)]
    [InlineData(14, ScheduledBand.Preventive)]
    [InlineData(8, ScheduledBand.Preventive)]
    [InlineData(7, ScheduledBand.Urgent)]
    public void EightFifteenTwentyBands(long freeGiB, ScheduledBand expected) =>
        Assert.Equal(expected, ScheduledPolicy.Band(freeGiB * GiB, 8 * GiB, 15 * GiB));

    [Fact]
    public void EqualTriggersDisableThePreventiveBand()
    {
        Assert.Equal(ScheduledBand.AboveTrigger, ScheduledPolicy.Band(8 * GiB, 8 * GiB, 8 * GiB));
        Assert.Equal(ScheduledBand.Urgent, ScheduledPolicy.Band(8 * GiB - 1, 8 * GiB, 8 * GiB));
    }

    private static List<DateTime> Simulate(DiskJanitorSchedule schedule, DateTime signIn, DateTime from, DateTime to,
        IEnumerable<(DateTime Start, DateTime End)>? asleep = null, DateTime? last = null)
    {
        var runs = new List<DateTime>();
        for (var now = from; now <= to; now = now.AddMinutes(1))
        {
            if (asleep?.Any(span => now >= span.Start && now < span.End) == true)
                continue;
            if (schedule.IsDue(signIn, now, last))
            {
                runs.Add(now);
                last = now;
            }
        }
        return runs;
    }

    [Fact]
    public void ThirtyMinutesAfterA0553SignInRunsAt0623Then0653()
    {
        var signIn = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        var runs = Simulate(new(true, 30), signIn, signIn, signIn.AddHours(2));
        Assert.Equal(["06:23", "06:53", "07:23", "07:53"], runs.Select(run => run.ToString("HH:mm")));
        // Display and execution use the same calculation.
        Assert.Equal(new DateTime(2026, 12, 12, 6, 23, 0, DateTimeKind.Utc), new DiskJanitorSchedule(true, 30).NextCheckUtc(signIn, null));
    }

    [Fact]
    public void SleepAndForwardClockJumpsRunOnceWithoutCatchUp()
    {
        var signIn = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        var runs = Simulate(new(true, 30), signIn, signIn, signIn.AddHours(6),
            [(signIn.AddMinutes(40), signIn.AddMinutes(40 + 180))]);
        var afterResume = runs.Where(run => run >= signIn.AddMinutes(220)).ToList();
        Assert.Equal(signIn.AddMinutes(220), afterResume[0]);          // one overdue check on resume
        Assert.True(afterResume[1] - afterResume[0] >= TimeSpan.FromMinutes(29)); // no storm
    }

    [Fact]
    public void BackwardClockChangesWaitForAFullInterval()
    {
        var signIn = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        var last = signIn.AddMinutes(90);
        var schedule = new DiskJanitorSchedule(true, 30);
        Assert.False(schedule.IsDue(signIn, last.AddMinutes(-60), last));
        Assert.False(schedule.IsDue(signIn, last.AddMinutes(10), last));
        Assert.True(schedule.IsDue(signIn, last.AddMinutes(30), last));
    }

    [Fact]
    public void IndependentDrivesAreDueIndependently()
    {
        var signIn = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        var now = signIn.AddMinutes(60);
        var due = ScheduledPolicy.DueDrives(signIn, now,
        [
            ("System", new DiskJanitorSchedule(true, 30), signIn.AddMinutes(30)),
            ("Data", new DiskJanitorSchedule(false, 30), null),
            ("Volume0123456789abcdef", new DiskJanitorSchedule(true, 60), null),
            ("Volumefedcba9876543210", new DiskJanitorSchedule(true, 480), null)
        ]);
        Assert.Equal(["System", "Volume0123456789abcdef"], due);
    }

    [Fact]
    public void LogoffStartsANewSignInTimeline()
    {
        var first = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        var second = first.AddHours(5);
        var schedule = new DiskJanitorSchedule(true, 30);
        DateTime last = first.AddMinutes(30);
        Assert.False(schedule.IsDue(second, second.AddMinutes(10), last));
        Assert.True(schedule.IsDue(second, second.AddMinutes(30), last));
    }
}
