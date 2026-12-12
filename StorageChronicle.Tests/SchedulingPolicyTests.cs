using System.Diagnostics;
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

    private static readonly DateTime SignIn = new(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);

    [Fact]
    public void TimingUsesTheLaterOfAnchorAndAttemptAndAnEarlierRetry()
    {
        var schedule = new DiskJanitorSchedule(true, 60);
        var state = new DiskJanitorCheckState(SignIn.AddMinutes(10), SignIn.AddMinutes(60), null, "Failed: locked", SignIn.AddMinutes(65));
        Assert.Equal(SignIn.AddMinutes(60), state.TimingAnchorUtc);
        Assert.Equal(SignIn.AddMinutes(65), state.NextCheckUtc(schedule, SignIn));
        Assert.False(state.IsDue(schedule, SignIn, SignIn.AddMinutes(64)));
        Assert.True(state.IsDue(schedule, SignIn, SignIn.AddMinutes(65)));
        Assert.False(state.IsDue(schedule with { Enabled = false }, SignIn, SignIn.AddMinutes(65))); // never a retry while off
        Assert.Null(state.NextCheckUtc(schedule with { Enabled = false }, SignIn));

        // A retry later than the regular time coalesces with the regular check.
        var late = state with { NextRetryUtc = SignIn.AddMinutes(200) };
        Assert.Equal(SignIn.AddMinutes(120), late.NextCheckUtc(schedule, SignIn));
    }

    [Fact]
    public void AnOldCheckpointTimesTheNextCheckButIsNeverShownAsSuccess()
    {
        var legacy = DiskJanitorCheckState.Empty with { AnchorUtc = SignIn.AddMinutes(30) };
        Assert.Equal("", DashboardSummary.DescribeLastCheck(legacy));
        Assert.Null(legacy.LastSuccessUtc);
        Assert.Equal(SignIn.AddMinutes(60), legacy.NextCheckUtc(new DiskJanitorSchedule(true, 30), SignIn));

        var failed = legacy with { LastAttemptUtc = SignIn.AddMinutes(60), LastOutcome = "Failed: the engine file is locked", NextRetryUtc = SignIn.AddMinutes(65) };
        string text = DashboardSummary.DescribeLastCheck(failed);
        Assert.Contains("did not complete", text);
        Assert.Contains("Retry about", text);
        Assert.DoesNotContain("completed.", text);
        var status = DashboardSummary.DescribeAutomaticCheck("System", new DiskJanitorSchedule(true, 60), SignIn, failed, true, SignIn.AddMinutes(61));
        Assert.Equal(SignIn.AddMinutes(65), status.NextUtc);
        Assert.Contains("did not complete", status.Message);
        var deferred = legacy with { LastAttemptUtc = SignIn.AddMinutes(60), LastOutcome = "Deferred: Not connected." };
        Assert.Contains("deferred: Not connected.", DashboardSummary.DescribeLastCheck(deferred));
    }

    [Fact]
    public void DotNetAndPowerShellAgreeOnWhenADriveIsDue()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // (enabled, interval, anchor, attempt, retry, now) in minutes after sign-in; null = absent.
        (bool Enabled, int Minutes, int? Anchor, int? Attempt, int? Retry, int Now)[] vectors =
        [
            (true, 30, null, null, null, 29), (true, 30, null, null, null, 30), (true, 30, 30, null, null, 59), (true, 30, 30, null, null, 60),
            (true, 60, 10, 60, null, 100), (true, 60, 10, 60, null, 120), (true, 60, null, 60, 65, 64), (true, 60, null, 60, 65, 65),
            (false, 60, null, 60, 65, 70), (true, 3, null, 3, 8, 6), (true, 1440, 0, null, null, 1439), (true, 1440, 0, null, null, 1440),
            (true, 30, 400, null, null, 405), (true, 30, null, null, null, 400), (true, 60, 120, 60, null, 150), (true, 60, 120, 60, 70, 150),
        ];
        string Value(int? minutes) => minutes is { } m ? SignIn.AddMinutes(m).ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture) + "L" : "$null";
        var script = new System.Text.StringBuilder();
        script.AppendLine(". '" + RepositoryFiles.Path("scripts", "diskjanitor", "DiskJanitorSchedule.ps1").Replace("'", "''") + "'");
        script.AppendLine("$signIn = [datetime]::FromFileTimeUtc(" + SignIn.ToFileTimeUtc() + "L)");
        foreach (var (enabled, minutes, anchor, attempt, retry, now) in vectors)
        {
            script.AppendLine("$store = @{ SystemSchedule = '" + (enabled ? 1 : 0) + ":" + minutes + "'; SystemLastAutomaticCheck = " + Value(anchor) +
                "; SystemLastAttempt = " + Value(attempt) + "; SystemNextRetry = " + Value(retry) + " }");
            script.AppendLine("$key = [pscustomobject]@{ Store = $store }; $key | Add-Member ScriptMethod GetValue { param($n, $d) if ($null -ne $this.Store[$n]) { $this.Store[$n] } else { $d } }");
            script.AppendLine("$why = Get-DiskJanitorDispatchReason $signIn $signIn.AddMinutes(" + now + ") (Read-DiskJanitorSchedule $key 'System') $key 'System'");
            script.AppendLine("Write-Output ('DUE ' + [bool]$why)");
        }
        string path = Path.Combine(Path.GetTempPath(), "sc-due-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, script.ToString(), new System.Text.UTF8Encoding(true));
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            var powershell = output.Split('\n').Where(line => line.StartsWith("DUE ", StringComparison.Ordinal)).Select(line => line.Trim() == "DUE True").ToArray();
            Assert.True(powershell.Length == vectors.Length, output + errors);
            for (int i = 0; i < vectors.Length; i++)
            {
                var (enabled, minutes, anchor, attempt, retry, now) = vectors[i];
                DateTime? At(int? m) => m is { } value ? SignIn.AddMinutes(value) : null;
                var state = new DiskJanitorCheckState(At(anchor), At(attempt), null, null, At(retry));
                bool dotnet = state.IsDue(new DiskJanitorSchedule(enabled, minutes), SignIn, SignIn.AddMinutes(now));
                Assert.True(dotnet == powershell[i], $"vector {i}: .NET {dotnet}, PowerShell {powershell[i]}");
            }
        }
        finally { File.Delete(path); }
    }

    /// <summary>v0.2.1 task 4: the .NET readers use the same vectors as the launcher and dispatcher.</summary>
    [Fact]
    public void MissingScheduleNeverStartsWorker()
    {
        Assert.False(DiskJanitorSchedule.Default.Enabled);
        Assert.Equal(30, DiskJanitorSchedule.Default.Minutes);
        var vectors = new (string Name, Func<object?> Read, StoredScheduleState State)[]
        {
            ("absent value", () => null, StoredScheduleState.Missing),
            ("malformed type", () => 1, StoredScheduleState.Invalid),
            ("empty string", () => "", StoredScheduleState.Invalid),
            ("zero interval", () => "1:0", StoredScheduleState.Invalid),
            ("too long an interval", () => "1:1441", StoredScheduleState.Invalid),
            ("unreadable value", () => throw new System.Security.SecurityException("denied"), StoredScheduleState.Unreadable),
        };
        foreach (var (name, read, expected) in vectors)
        {
            var stored = DiskJanitorSchedule.ReadStored(read);
            Assert.True(stored.State == expected, name);
            Assert.False(stored.Schedule.Enabled, name);
            Assert.False(DiskJanitorCheckState.Empty.IsDue(stored.Schedule, SignIn, SignIn.AddDays(1)), name);
            var status = DashboardSummary.DescribeAutomaticCheck("System", stored, SignIn, DiskJanitorCheckState.Empty, true, SignIn.AddDays(1));
            Assert.True(status.State == (expected == StoredScheduleState.Missing ? AutomaticCheckState.Off : AutomaticCheckState.Paused), name);
            Assert.Null(status.NextUtc);
        }
        var paused = DashboardSummary.DescribeAutomaticCheck("System", DiskJanitorSchedule.ReadStored(() => "1:0"), SignIn, DiskJanitorCheckState.Empty, true, SignIn);
        Assert.Contains("paused", paused.Message);

        // A stale retry without a valid enabled schedule never makes a drive due.
        var staleRetry = DiskJanitorCheckState.Empty with { NextRetryUtc = SignIn.AddMinutes(1) };
        Assert.False(staleRetry.IsDue(DiskJanitorSchedule.ReadStored(() => null).Schedule, SignIn, SignIn.AddMinutes(10)));

        // Explicit schedules keep their saved state and interval.
        var on = DiskJanitorSchedule.ReadStored(() => "1:45");
        Assert.Equal((StoredScheduleState.Valid, true, 45), (on.State, on.Schedule.Enabled, on.Schedule.Minutes));
        var off = DiskJanitorSchedule.ReadStored(() => "0:480");
        Assert.Equal((StoredScheduleState.Valid, false, 480), (off.State, off.Schedule.Enabled, off.Schedule.Minutes));
    }

    [Fact]
    public void DotNetAndPowerShellAgreeOnTheScheduledBand()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const long GiB = 1L << 30;
        (long Free, long Urgent, long Preventive)[] vectors =
        [
            (14 * GiB, 8 * GiB, 14 * GiB), (14 * GiB - 1, 8 * GiB, 14 * GiB), (8 * GiB, 8 * GiB, 14 * GiB), (8 * GiB - 1, 8 * GiB, 14 * GiB),
            (0, 8 * GiB, 14 * GiB), (8 * GiB, 8 * GiB, 8 * GiB), (8 * GiB - 1, 8 * GiB, 8 * GiB), (long.MaxValue, 1, 2),
        ];
        var script = new System.Text.StringBuilder();
        script.AppendLine(". '" + RepositoryFiles.Path("scripts", "diskjanitor", "DiskJanitorSchedule.ps1").Replace("'", "''") + "'");
        foreach (var (free, urgent, preventive) in vectors)
            script.AppendLine($"Write-Output ('BAND ' + (Get-DiskJanitorBand {free}L {urgent}L {preventive}L))");
        string path = Path.Combine(Path.GetTempPath(), "sc-band-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(path, script.ToString(), new System.Text.UTF8Encoding(true));
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            var bands = output.Split('\n').Where(line => line.StartsWith("BAND ", StringComparison.Ordinal)).Select(line => line[5..].Trim()).ToArray();
            Assert.True(bands.Length == vectors.Length, output);
            for (int i = 0; i < vectors.Length; i++)
                Assert.Equal(ScheduledPolicy.Band(vectors[i].Free, vectors[i].Urgent, vectors[i].Preventive).ToString(), bands[i]);
        }
        finally { File.Delete(path); }
    }
}
