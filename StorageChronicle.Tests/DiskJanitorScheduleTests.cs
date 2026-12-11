using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DiskJanitorScheduleTests
{
    private static readonly DateTime SignIn = new(2026, 12, 10, 6, 7, 19, DateTimeKind.Utc);

    [Fact]
    public void ReportsNoNextCheckWhenAutomaticChecksAreOff()
    {
        Assert.Null(new DiskJanitorSchedule(false, 30).NextCheckUtc(SignIn, null));
    }

    [Fact]
    public void FirstCheckWithoutHistoryComesOneIntervalAfterSignIn()
    {
        Assert.Equal(SignIn.AddMinutes(30), new DiskJanitorSchedule(true, 30).NextCheckUtc(SignIn, null));
    }

    [Fact]
    public void ACheckFromAnEarlierSignInDoesNotDelayTheFirstSlot()
    {
        var schedule = new DiskJanitorSchedule(true, 30);
        Assert.Equal(SignIn.AddMinutes(30), schedule.NextCheckUtc(SignIn, SignIn.AddDays(-2)));
        Assert.Equal(SignIn.AddMinutes(30), schedule.NextCheckUtc(SignIn, SignIn.AddMinutes(-1)));
    }

    [Fact]
    public void SavingAScheduleRestartsTheTimerFromTheSaveTime()
    {
        // Saved at 20:35:55 KST on Dec 11 after signing in at 15:07:19 KST on Dec 10.
        var saved = new DateTime(2026, 12, 11, 11, 35, 55, DateTimeKind.Utc);
        var next = new DiskJanitorSchedule(true, 480).NextCheckUtc(SignIn, saved);
        Assert.Equal(saved.AddMinutes(480).AddSeconds(-5), next); // 04:35:50 KST on Dec 12
    }

    [Fact]
    public void ACheckExactlyOnASlotWaitsForTheFollowingSlot()
    {
        // The dispatcher requires a slot boundary strictly after the last check, which
        // outweighs the five-second interval tolerance here.
        var last = SignIn.AddMinutes(60);
        Assert.Equal(SignIn.AddMinutes(120), new DiskJanitorSchedule(true, 60).NextCheckUtc(SignIn, last));
    }

    [Fact]
    public void RepeatsOneIntervalAfterEachCheck()
    {
        var schedule = new DiskJanitorSchedule(true, 45);
        var last = SignIn.AddMinutes(97).AddSeconds(13);
        Assert.Equal(last.AddMinutes(45).AddSeconds(-5), schedule.NextCheckUtc(SignIn, last));
    }
}
