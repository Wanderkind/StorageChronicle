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
        var state = DiskJanitorCheckState.WithBoundRetry(schedule, SignIn, SignIn.AddMinutes(60), SignIn.AddMinutes(65),
            "Failed: locked", anchorUtc: SignIn.AddMinutes(10));
        Assert.Equal(SignIn.AddMinutes(60), state.TimingAnchorFor(schedule));
        Assert.Equal(SignIn.AddMinutes(65), state.NextCheckUtc(schedule, SignIn));
        Assert.False(state.IsDue(schedule, SignIn, SignIn.AddMinutes(64)));
        Assert.True(state.IsDue(schedule, SignIn, SignIn.AddMinutes(65)));
        Assert.False(state.IsDue(schedule with { Enabled = false }, SignIn, SignIn.AddMinutes(65))); // never a retry while off
        Assert.Null(state.NextCheckUtc(schedule with { Enabled = false }, SignIn));

        // A retry later than the regular time coalesces with the regular check.
        var late = DiskJanitorCheckState.WithBoundRetry(schedule, SignIn, SignIn.AddMinutes(60), SignIn.AddMinutes(200),
            "Failed: locked", anchorUtc: SignIn.AddMinutes(10));
        Assert.Equal(SignIn.AddMinutes(120), late.NextCheckUtc(schedule, SignIn));

        // An unbound legacy NextRetry without a bound ScheduleState retry never shortens the regular cadence.
        var unbound = new DiskJanitorCheckState(SignIn.AddMinutes(10), SignIn.AddMinutes(60), null, "Failed: locked", SignIn.AddMinutes(65));
        Assert.Equal(SignIn.AddMinutes(120), unbound.NextCheckUtc(schedule, SignIn));
        Assert.False(unbound.IsDue(schedule, SignIn, SignIn.AddMinutes(65)));
    }

    [Fact]
    public void AnOldCheckpointTimesTheNextCheckButIsNeverShownAsSuccess()
    {
        var legacy = DiskJanitorCheckState.Empty with { AnchorUtc = SignIn.AddMinutes(30) };
        Assert.Equal("", DashboardSummary.DescribeLastCheck(legacy));
        Assert.Null(legacy.LastSuccessUtc);
        Assert.Equal(SignIn.AddMinutes(60), legacy.NextCheckUtc(new DiskJanitorSchedule(true, 30), SignIn));

        var schedule60 = new DiskJanitorSchedule(true, 60);
        var failed = DiskJanitorCheckState.WithBoundRetry(schedule60, SignIn, SignIn.AddMinutes(60), SignIn.AddMinutes(65),
            "Failed: the engine file is locked", anchorUtc: SignIn.AddMinutes(30));
        string text = DashboardSummary.DescribeLastCheck(failed, schedule60, SignIn);
        Assert.Contains("did not complete", text);
        Assert.Contains("Retry about", text);
        Assert.DoesNotContain("completed.", text);
        var status = DashboardSummary.DescribeAutomaticCheck("System", schedule60, SignIn, failed, true, SignIn.AddMinutes(61));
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
        // (enabled, interval, anchor, attempt, retry, retryKind, now) in minutes after sign-in; null = absent.
        // retryKind: "none" | "valid" | "prev-session-overdue" | "prev-session-future" | "stale-gen" | "legacy-unbound" | "interrupted"
        (bool Enabled, int Minutes, int? Anchor, int? Attempt, int? Retry, string RetryKind, int Now)[] vectors =
        [
            (true, 30, null, null, null, "none", 29),
            (true, 30, null, null, null, "none", 30),
            (true, 30, 30, null, null, "none", 59),
            (true, 30, 30, null, null, "none", 60),
            (true, 60, 10, 60, null, "none", 100),
            (true, 60, 10, 60, null, "none", 120),
            (true, 60, null, 60, 65, "valid", 64),
            (true, 60, null, 60, 65, "valid", 65),
            (false, 60, null, 60, 65, "valid", 70),
            (true, 3, null, 3, 8, "valid", 6),
            (true, 1440, 0, null, null, "none", 1439),
            (true, 1440, 0, null, null, "none", 1440),
            (true, 30, 400, null, null, "none", 405),
            (true, 30, null, null, null, "none", 400),
            (true, 60, 120, 60, null, "none", 150),
            (true, 60, 120, 60, 70, "valid", 150),
            // T02 parity vectors: previous session (overdue and future-due), stale generation, unbound legacy retry, interrupted attempt.
            (true, 480, null, -60, -55, "prev-session-overdue", 1),
            (true, 480, null, -3, 2, "prev-session-future", 3),
            (true, 480, null, -3, 2, "prev-session-future", 479),
            (true, 480, null, -3, 2, "prev-session-future", 480),
            (true, 480, 10, 60, 65, "stale-gen", 65),
            (true, 480, null, 60, 65, "legacy-unbound", 65),
            (true, 480, 0, 60, null, "interrupted", 65),
            (true, 480, 0, 60, null, "interrupted", 540),
        ];

        Dictionary<string, object?> BuildStore(bool enabled, int minutes, int? anchor, int? attempt, int? retry, string retryKind)
        {
            var schedule = new DiskJanitorSchedule(enabled, minutes);
            var store = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["SystemSchedule"] = schedule.Serialize()
            };
            if (retryKind == "legacy-unbound")
            {
                if (anchor is { } a) store["SystemLastAutomaticCheck"] = SignIn.AddMinutes(a).ToFileTimeUtc();
                if (attempt is { } att) store["SystemLastAttempt"] = SignIn.AddMinutes(att).ToFileTimeUtc();
                if (retry is { } r) store["SystemNextRetry"] = SignIn.AddMinutes(r).ToFileTimeUtc();
                return store;
            }
            if (retryKind == "none")
            {
                if (anchor is { } a) store["SystemLastAutomaticCheck"] = SignIn.AddMinutes(a).ToFileTimeUtc();
                if (attempt is { } att) store["SystemLastAttempt"] = SignIn.AddMinutes(att).ToFileTimeUtc();
                return store;
            }

            string gen = "gen-active-01";
            string retryGen = retryKind == "stale-gen" ? "gen-older-00" : gen;
            DateTime session = retryKind.StartsWith("prev-session", StringComparison.Ordinal) ? SignIn.AddHours(-10) : SignIn;
            DateTime attemptUtc = SignIn.AddMinutes(attempt ?? 0);
            string attemptId = "11111111111111111111111111111111";
            DiskJanitorAttemptRecord attemptRec = retryKind == "interrupted"
                ? new(attemptId, "Retry", attemptUtc, attemptUtc.AddMinutes(1), gen, SignIn, "Interrupted", 1, "Interrupted", "interrupted", false)
                : new(attemptId, "Regular", attemptUtc, attemptUtc, retryGen, session, "Completed", 0, "Failed", "Failed: locked", true);
            DiskJanitorRetryRecord? retryRec = retry is { } rMin
                ? new(SignIn.AddMinutes(rMin), 1, attemptId, retryGen, session)
                : null;
            var state = new DiskJanitorCheckState(
                AnchorUtc: anchor is { } anc ? SignIn.AddMinutes(anc) : null,
                LastAttemptUtc: attemptUtc,
                LastSuccessUtc: null,
                LastOutcome: attemptRec.ReasonText,
                NextRetryUtc: retryRec?.DueUtc,
                ScheduleGeneration: gen,
                Attempt: attemptRec,
                Retry: retryRec,
                HasStateRecord: true,
                ScheduleBound: true,
                StateEnabled: enabled,
                StateMinutes: minutes);
            store["SystemScheduleState"] = state.SerializeStateJson(scheduleBound: true, schedule, gen);
            return store;
        }

        string PsLiteral(object? value) => value switch
        {
            null => "$null",
            long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L",
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string s => "'" + s.Replace("'", "''") + "'",
            _ => throw new NotSupportedException()
        };

        var script = new System.Text.StringBuilder();
        script.AppendLine(". '" + RepositoryFiles.Path("scripts", "diskjanitor", "DiskJanitorSchedule.ps1").Replace("'", "''") + "'");
        script.AppendLine("$signIn = [datetime]::FromFileTimeUtc(" + SignIn.ToFileTimeUtc() + "L)");
        foreach (var (enabled, minutes, anchor, attempt, retry, retryKind, now) in vectors)
        {
            var store = BuildStore(enabled, minutes, anchor, attempt, retry, retryKind);
            var entries = string.Join("; ", store.Select(kv => $"{kv.Key} = {PsLiteral(kv.Value)}"));
            script.AppendLine($"$store = @{{ {entries} }}");
            script.AppendLine("$key = [pscustomobject]@{ Store = $store }; $key | Add-Member ScriptMethod GetValue { param($n, $d) if ($this.Store.ContainsKey($n)) { $this.Store[$n] } else { $d } }");
            script.AppendLine("$why = Get-DiskJanitorDispatchReason $signIn $signIn.AddMinutes(" + now + ") (Read-DiskJanitorSchedule $key 'System') $key 'System'");
            script.AppendLine("Write-Output ('DUE ' + [bool]$why)");
        }
        // Also verify unavailable sign-in ($null) parity.
        script.AppendLine("$store = @{ SystemSchedule = '1:30' }");
        script.AppendLine("$key = [pscustomobject]@{ Store = $store }; $key | Add-Member ScriptMethod GetValue { param($n, $d) if ($this.Store.ContainsKey($n)) { $this.Store[$n] } else { $d } }");
        script.AppendLine("$why = Get-DiskJanitorDispatchReason $null $signIn.AddMinutes(60) (Read-DiskJanitorSchedule $key 'System') $key 'System'");
        script.AppendLine("Write-Output ('UNAVAIL ' + [bool]$why)");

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
                var (enabled, minutes, anchor, attempt, retry, retryKind, now) = vectors[i];
                var store = BuildStore(enabled, minutes, anchor, attempt, retry, retryKind);
                var drive = DiskJanitorScheduleStore.ReadDrive("System", n => store.TryGetValue(n, out var v) ? v : null);
                bool dotnet = drive.State.IsDue(drive.Schedule.Schedule, SignIn, SignIn.AddMinutes(now));
                Assert.True(dotnet == powershell[i], $"vector {i} ({retryKind}): .NET {dotnet}, PowerShell {powershell[i]}");
            }
            string unavailLine = output.Split('\n').Single(line => line.StartsWith("UNAVAIL ", StringComparison.Ordinal)).Trim();
            Assert.Equal("UNAVAIL False", unavailLine);
            Assert.False(DiskJanitorCheckState.Empty.IsDue(new DiskJanitorSchedule(true, 30), (DateTime?)null, SignIn.AddMinutes(60)));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PreviousSessionRetryIsRejectedAndNeverShortensNextCheckOrDisplay()
    {
        var sessionA = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc);
        var sessionB = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        var schedule = new DiskJanitorSchedule(true, 480);

        // Overdue retry from Session A (due yesterday at 16:05).
        var overduePrev = DiskJanitorCheckState.WithBoundRetry(schedule, sessionA, sessionA.AddMinutes(480), sessionA.AddMinutes(485),
            "Failed: transient timeout", generation: "gen-a");
        Assert.Null(overduePrev.ValidRetryFor(schedule, sessionB));
        Assert.Equal(sessionB.AddMinutes(480), overduePrev.NextCheckUtc(schedule, sessionB));
        Assert.False(overduePrev.IsDue(schedule, sessionB, sessionB.AddSeconds(30)));
        Assert.False(overduePrev.IsDue(schedule, sessionB, sessionB.AddMinutes(479).AddSeconds(59)));
        Assert.True(overduePrev.IsDue(schedule, sessionB, sessionB.AddMinutes(480)));
        var statusOverdue = DashboardSummary.DescribeAutomaticCheck("System", schedule, sessionB, overduePrev, true, sessionB.AddSeconds(30));
        Assert.Equal(AutomaticCheckState.Scheduled, statusOverdue.State);
        Assert.Equal(sessionB.AddMinutes(480), statusOverdue.NextUtc);
        Assert.DoesNotContain("Retry about", statusOverdue.Message);

        // Future-due retry from Session A (due 2 minutes AFTER Session B sign-in).
        var futurePrev = DiskJanitorCheckState.WithBoundRetry(schedule, sessionA, sessionB.AddMinutes(-3), sessionB.AddMinutes(2),
            "Failed: transient timeout", generation: "gen-a");
        Assert.Null(futurePrev.ValidRetryFor(schedule, sessionB));
        Assert.Equal(sessionB.AddMinutes(480), futurePrev.NextCheckUtc(schedule, sessionB));
        Assert.False(futurePrev.IsDue(schedule, sessionB, sessionB.AddMinutes(2)));
        Assert.False(futurePrev.IsDue(schedule, sessionB, sessionB.AddMinutes(5)));
        Assert.True(futurePrev.IsDue(schedule, sessionB, sessionB.AddMinutes(480)));
    }

    [Fact]
    public void SameSessionRetryIsPreservedAcrossSleepAndLock()
    {
        var schedule = new DiskJanitorSchedule(true, 480);
        var attemptAt = SignIn.AddMinutes(480);
        var retryAt = attemptAt.AddMinutes(5);
        var state = DiskJanitorCheckState.WithBoundRetry(schedule, SignIn, attemptAt, retryAt, "Failed: locked", generation: "gen-same");
        Assert.NotNull(state.ValidRetryFor(schedule, SignIn));
        Assert.Equal(retryAt, state.NextCheckUtc(schedule, SignIn));
        Assert.False(state.IsDue(schedule, SignIn, retryAt.AddSeconds(-1)));
        Assert.True(state.IsDue(schedule, SignIn, retryAt));
        // After sleep/resume in the same session, retry is still due.
        Assert.True(state.IsDue(schedule, SignIn, attemptAt.AddMinutes(12)));
        var status = DashboardSummary.DescribeAutomaticCheck("System", schedule, SignIn, state, true, attemptAt.AddMinutes(1));
        Assert.Equal(retryAt, status.NextUtc);
        Assert.Contains("Retry about", status.Message);
    }

    [Fact]
    public void UnavailableSignInReportsUnavailableAndNeverAuthorizesCheck()
    {
        var schedule = new DiskJanitorSchedule(true, 30);
        var state = DiskJanitorCheckState.WithBoundRetry(schedule, SignIn, SignIn.AddMinutes(30), SignIn.AddMinutes(35));
        Assert.Null(state.NextCheckUtc(schedule, (DateTime?)null));
        Assert.False(state.IsDue(schedule, (DateTime?)null, SignIn.AddHours(5)));
        var status = DashboardSummary.DescribeAutomaticCheck("System", schedule, null, state, true, SignIn.AddHours(5));
        Assert.Equal(AutomaticCheckState.Unavailable, status.State);
        Assert.Null(status.NextUtc);
    }

    [Fact]
    public void InterruptedAndInProgressAttemptsDisplayWithoutInventingSuccessOrRetry()
    {
        var schedule = new DiskJanitorSchedule(true, 480);
        var attemptAt = SignIn.AddMinutes(480);
        var interrupted = new DiskJanitorCheckState(
            AnchorUtc: attemptAt,
            LastAttemptUtc: attemptAt,
            LastSuccessUtc: null,
            LastOutcome: "Interrupted: Previous scheduled check ended unexpectedly before completing.",
            NextRetryUtc: null,
            ScheduleGeneration: "gen-1",
            Attempt: new("a1", "Retry", attemptAt, attemptAt.AddMinutes(1), "gen-1", SignIn, "Interrupted", 1, "Interrupted", "ended", false),
            Retry: null,
            HasStateRecord: true,
            ScheduleBound: true,
            StateEnabled: true,
            StateMinutes: 480);
        string text = DashboardSummary.DescribeLastCheck(interrupted, schedule, SignIn);
        Assert.Contains("was interrupted before completing", text);
        Assert.DoesNotContain("completed.", text);
        Assert.DoesNotContain("Retry about", text);

        // InProgress from active generation is displayed; superseded InProgress from older generation is not.
        var inProgCurrent = interrupted with
        {
            LastOutcome = null,
            Attempt = interrupted.Attempt! with { State = "InProgress", CompletedUtc = null, Outcome = null, ReasonText = null }
        };
        Assert.Contains("is in progress or did not finish", DashboardSummary.DescribeLastCheck(inProgCurrent, schedule, SignIn));
        var inProgStale = inProgCurrent with { ScheduleGeneration = "gen-2" };
        Assert.Equal("", DashboardSummary.DescribeLastCheck(inProgStale, schedule, SignIn));
    }

    [Fact]
    public void ScheduleStoreRotatesGenerationOnEverySaveAndDetectsConflicts()
    {
        var store = new Dictionary<string, object?>(StringComparer.Ordinal);
        object? Read(string name) => store.TryGetValue(name, out var v) ? v : null;
        void Write(string name, object val, string kind) => store[name] = val;
        void Delete(string name) => store.Remove(name);

        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var dataSaved = DiskJanitorScheduleStore.Save("Data", new(true, 60), t0, Read, Write, Delete);
        var s1 = DiskJanitorScheduleStore.Save("System", new(true, 480), t0, Read, Write, Delete);
        var s2 = DiskJanitorScheduleStore.Save("System", new(true, 720), t0.AddMinutes(1), Read, Write, Delete, s1.Generation);
        var s3 = DiskJanitorScheduleStore.Save("System", new(true, 30), t0.AddMinutes(2), Read, Write, Delete, s2.Generation);
        var s4 = DiskJanitorScheduleStore.Save("System", new(false, 30), t0.AddMinutes(3), Read, Write, Delete, s3.Generation);
        var s5 = DiskJanitorScheduleStore.Save("System", new(true, 30), t0.AddMinutes(4), Read, Write, Delete, s4.Generation);
        var s6 = DiskJanitorScheduleStore.Save("System", new(true, 30), t0.AddMinutes(5), Read, Write, Delete, s5.Generation);

        var gens = new[] { s1.Generation, s2.Generation, s3.Generation, s4.Generation, s5.Generation, s6.Generation };
        Assert.Equal(gens.Length, gens.Distinct(StringComparer.Ordinal).Count());
        // Concurrent save with stale expected generation is rejected without modifying stored state.
        Assert.Throws<InvalidOperationException>(() =>
            DiskJanitorScheduleStore.Save("System", new(false, 60), t0.AddMinutes(6), Read, Write, Delete, s5.Generation));
        var sysAfter = DiskJanitorScheduleStore.ReadDrive("System", Read);
        Assert.Equal(s6.Generation, sysAfter.Generation);
        Assert.True(sysAfter.Schedule.Schedule.Enabled);
        Assert.Equal(30, sysAfter.Schedule.Schedule.Minutes);
        // Data drive was never disturbed by System saves.
        var dataAfter = DiskJanitorScheduleStore.ReadDrive("Data", Read);
        Assert.Equal(dataSaved.Generation, dataAfter.Generation);
        Assert.Equal(60, dataAfter.Schedule.Schedule.Minutes);
    }

    [Fact]
    public void ScheduleStorePausesTornOrCorruptedStateAndRecoversOnExplicitSave()
    {
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        string BoundState(bool enabled, int minutes) =>
            DiskJanitorCheckState.Empty.SerializeStateJson(scheduleBound: true, new(enabled, minutes), "gen-torn");

        // 1. Torn enable: Schedule=0:480 while bound state says enabled=true.
        var tornEnable = new Dictionary<string, object?> { ["SystemSchedule"] = "0:480", ["SystemScheduleState"] = BoundState(true, 480) };
        var r1 = DiskJanitorScheduleStore.ReadDrive("System", n => tornEnable.TryGetValue(n, out var v) ? v : null);
        Assert.True(r1.Schedule.IsPaused);
        Assert.False(r1.Schedule.Schedule.Enabled);

        // 2. Torn disable: Schedule=1:480 while bound state says enabled=false.
        var tornDisable = new Dictionary<string, object?> { ["SystemSchedule"] = "1:480", ["SystemScheduleState"] = BoundState(false, 480) };
        var r2 = DiskJanitorScheduleStore.ReadDrive("System", n => tornDisable.TryGetValue(n, out var v) ? v : null);
        Assert.True(r2.Schedule.IsPaused);
        Assert.False(r2.Schedule.Schedule.Enabled);

        // 3. Missing Schedule while bound state exists.
        var missingSchedule = new Dictionary<string, object?> { ["SystemScheduleState"] = BoundState(true, 480) };
        var r3 = DiskJanitorScheduleStore.ReadDrive("System", n => missingSchedule.TryGetValue(n, out var v) ? v : null);
        Assert.True(r3.Schedule.IsPaused);
        Assert.False(r3.Schedule.Schedule.Enabled);

        // 4. Malformed ScheduleState JSON pauses drive, and explicit save recovers.
        var corrupt = new Dictionary<string, object?> { ["SystemSchedule"] = "1:480", ["SystemScheduleState"] = "{bad-json" };
        var r4 = DiskJanitorScheduleStore.ReadDrive("System", n => corrupt.TryGetValue(n, out var v) ? v : null);
        Assert.True(r4.Schedule.IsPaused);
        Assert.True(r4.State.StateRecordInvalid);
        Assert.Null(r4.State.NextCheckUtc(new(true, 480), SignIn));

        var recovered = DiskJanitorScheduleStore.Save("System", new(true, 60), t0,
            n => corrupt.TryGetValue(n, out var v) ? v : null,
            (n, v, _) => corrupt[n] = v,
            n => corrupt.Remove(n));
        var r5 = DiskJanitorScheduleStore.ReadDrive("System", n => corrupt.TryGetValue(n, out var v) ? v : null);
        Assert.Equal(StoredScheduleState.Valid, r5.Schedule.State);
        Assert.True(r5.Schedule.Schedule.Enabled);
        Assert.Equal(60, r5.Schedule.Schedule.Minutes);
        Assert.Equal(recovered.Generation, r5.Generation);
    }

    [Fact]
    public void LegacyV021SchedulePreservesRegularTimingAndHistoryWhileRejectingUnboundRetry()
    {
        var anchor = SignIn.AddMinutes(30);
        var legacyStore = new Dictionary<string, object?>
        {
            ["SystemSchedule"] = "1:60",
            ["SystemLastAutomaticCheck"] = anchor.ToFileTimeUtc(),
            ["SystemLastSuccessfulCheck"] = anchor.ToFileTimeUtc(),
            ["SystemLastOutcome"] = "NoAction: ok",
            ["SystemNextRetry"] = SignIn.AddMinutes(35).ToFileTimeUtc(),
            ["SystemRetryCount"] = 1
        };
        var read = DiskJanitorScheduleStore.ReadDrive("System", n => legacyStore.TryGetValue(n, out var v) ? v : null);
        Assert.Equal(StoredScheduleState.Valid, read.Schedule.State);
        Assert.True(read.Schedule.Schedule.Enabled);
        Assert.Equal(60, read.Schedule.Schedule.Minutes);
        Assert.Equal(anchor, read.State.AnchorUtc);
        Assert.Equal(anchor, read.State.LastSuccessUtc);
        Assert.Equal("NoAction: ok", read.State.LastOutcome);
        Assert.Null(read.State.ValidRetryFor(read.Schedule.Schedule, SignIn));
        Assert.False(read.State.IsDue(read.Schedule.Schedule, SignIn, SignIn.AddMinutes(35)));
        Assert.Equal(read.Schedule.Schedule.NextCheckUtc(SignIn, anchor), read.State.NextCheckUtc(read.Schedule.Schedule, SignIn));
        Assert.Equal(SignIn.AddMinutes(90).AddSeconds(-5), read.State.NextCheckUtc(read.Schedule.Schedule, SignIn));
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
