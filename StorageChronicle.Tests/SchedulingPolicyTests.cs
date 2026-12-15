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

        // A valid retry later than the regular time coalesces with the regular check (3-min interval, +5m retry).
        var shortSchedule = new DiskJanitorSchedule(true, 3);
        var late = DiskJanitorCheckState.WithBoundRetry(shortSchedule, SignIn, SignIn.AddMinutes(3), SignIn.AddMinutes(8),
            "Failed: sharing violation", anchorUtc: SignIn);
        Assert.Equal(SignIn.AddMinutes(6), late.NextCheckUtc(shortSchedule, SignIn));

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
            (true, 60, 120, 60, 65, "valid", 150),
            // T02 parity vectors: previous session (overdue and future-due), stale generation, unbound legacy retry, interrupted attempt.
            (true, 480, null, -60, -55, "prev-session-overdue", 1),
            (true, 480, null, -3, 2, "prev-session-future", 3),
            (true, 480, null, -3, 2, "prev-session-future", 479),
            (true, 480, null, -3, 2, "prev-session-future", 480),
            (true, 480, 10, 60, 65, "stale-gen", 65),
            (true, 480, null, 60, 65, "legacy-unbound", 65),
            (true, 480, 0, 60, null, "interrupted", 65),
            (true, 480, 0, 60, null, "interrupted", 540),
            // R1 & R2 parity vectors: wrong deadline, missing completion, Cleaned outcome, array ordinal, uppercase ORDINAL, foreign drive, missing drive.
            (true, 480, null, 480, 481, "r1-bad-due", 482),
            (true, 480, null, 480, 485, "r1-no-completed", 485),
            (true, 480, null, 480, 485, "r1-cleaned-outcome", 485),
            (true, 480, null, 480, 485, "r1-array-ordinal", 485),
            (true, 480, null, 480, 485, "r1-upper-ordinal", 485),
            (true, 480, null, 480, 485, "r2-foreign-drive", 485),
            (true, 480, null, 480, 485, "r2-missing-drive", 485),
            (true, 480, null, 480, 485, "r14-depth32", 485),
            (true, 480, null, 480, 485, "r14-depth33", 485),
            (true, 480, null, 480, 485, "r14-overflow", 485),
            (true, 480, null, 480, 485, "r14-negative-overflow", 485),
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
            string? driveTag = retryKind == "r2-foreign-drive" ? "Data" : retryKind == "r2-missing-drive" ? null : "System";
            DiskJanitorAttemptRecord attemptRec = retryKind == "interrupted"
                ? new(attemptId, "Retry", attemptUtc, attemptUtc.AddMinutes(1), gen, SignIn, "Interrupted", 1, "Interrupted", "interrupted", false, "System")
                : new(attemptId, "Regular", attemptUtc,
                    retryKind == "r1-no-completed" ? null : attemptUtc,
                    retryGen, session, "Completed", 0,
                    retryKind == "r1-cleaned-outcome" ? "Cleaned" : "Failed",
                    "Failed: sharing violation", true, driveTag);
            DiskJanitorRetryRecord? retryRec = retry is { } rMin
                ? new(SignIn.AddMinutes(rMin), 1, attemptId, retryGen, session, driveTag)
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
                StateMinutes: minutes,
                LastOutcomeAttemptUtc: attemptUtc,
                DriveKey: "System",
                StateDrive: driveTag);
            string json = state.SerializeStateJson(scheduleBound: true, schedule, gen, driveTag);
            if (retryKind == "r1-array-ordinal")
                json = json.Replace("\"ordinal\":1", "\"ordinal\":[1]");
            else if (retryKind == "r1-upper-ordinal")
                json = json.Replace("\"ordinal\":1", "\"ORDINAL\":1");
            string? extra = retryKind switch
            {
                "r14-depth32" => new string('[', 31) + new string(']', 31),
                "r14-depth33" => new string('[', 32) + new string(']', 32),
                "r14-overflow" => "1e400",
                "r14-negative-overflow" => "-1e400",
                _ => null
            };
            if (extra is not null)
                json = "{\"extra\":" + extra + "," + json[1..];
            store["SystemScheduleState"] = json;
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

    private sealed record RetryCase(string Name, long Start, string Raw, long? Last, bool Paused,
        int Expected, bool Visible, bool ReadOnly, string State, int Due, int Normal, int Quick);

    [Theory]
    [InlineData("R13", 4)]
    [InlineData("R14", 5)]
    [InlineData("R15", 3)]
    public async Task WindowsDispatcherAndAppAgreeOnPersistedRetries(string group, int count)
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            RepositoryFiles.Path("scripts", "tests", "JanitorRetryCases.ps1"), "-ExportGroup", group })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
        var cases = System.Text.Json.JsonSerializer.Deserialize<RetryCase[]>(await output)!;
        Assert.Equal(count, cases.Length);
        var failures = new List<string>();
        foreach (var sample in cases)
        {
            // The character buffer must survive the process boundary even for malformed UTF-16.
            byte[] bytes = Convert.FromBase64String(sample.Raw);
            var chars = new char[bytes.Length / sizeof(char)];
            Buffer.BlockCopy(bytes, 0, chars, 0, bytes.Length);
            string raw = new(chars);
            if (sample.Name == "external damage") Assert.Contains('\ud800', raw);
            var stored = DiskJanitorScheduleStore.ReadDrive("System", key => key switch
            {
                "SystemSchedule" => "1:480",
                "SystemScheduleState" => raw,
                "SystemLastAutomaticCheck" => sample.Last,
                _ => null
            });
            var schedule = stored.Schedule.Schedule;
            var t = DateTime.FromFileTimeUtc(sample.Start);
            var signIn = t.AddDays(-1);
            var due = t.AddMinutes(5);
            var dashboard = DashboardSummary.DescribeAutomaticCheck("System", stored.Schedule, signIn, stored.State, true, due);
            string tab = DashboardSummary.DescribeLastCheck(stored.State, schedule, signIn);
            bool eligible = sample.Expected == 1;
            bool appDue = stored.State.IsDue(schedule, signIn, due);
            if (!sample.ReadOnly || !sample.Visible || sample.State != (sample.Paused ? "Paused" : "On") ||
                sample.Due != sample.Expected || sample.Normal != sample.Expected || sample.Quick != sample.Expected ||
                stored.Schedule.IsPaused != sample.Paused || appDue != eligible ||
                (dashboard.State == AutomaticCheckState.Paused) != sample.Paused ||
                (dashboard.NextUtc == due) != eligible || tab.Contains("Retry about", StringComparison.Ordinal) != eligible)
                failures.Add($"{sample.Name}: PS={sample.State}, normal={sample.Normal}, quick={sample.Quick}, .NET={dashboard.State}, due={appDue}");
            if (sample.Name is "cut" or "control" && !tab.Contains("\U0001f600", StringComparison.Ordinal))
                failures.Add($"{sample.Name}: lost supplementary character");
            if (sample.Last is long last && dashboard.NextUtc != DateTime.FromFileTimeUtc(last).AddMinutes(480).AddSeconds(-5))
                failures.Add($"{sample.Name}: did not honor the legacy save time");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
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

    // ==============================================================================================
    // T02 Follow-up Regressions (Independent review of ace0bc7: R1, R2, R4, R6)
    // ==============================================================================================

    [Fact]
    public void R1ContradictoryOrMalformedRetriesAreRejectedWithoutBreakingRegularCadence()
    {
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var signIn = t0.AddDays(-1);
        var schedule = new DiskJanitorSchedule(true, 480);
        string validJson = DiskJanitorCheckState.WithBoundRetry(schedule, signIn, t0, t0.AddMinutes(5),
            "Failed: transient timeout", anchorUtc: null, generation: "gen-r1", ordinal: 1, scheduleBound: true)
            .SerializeStateJson(scheduleBound: true, schedule, "gen-r1");

        // All five review mutations must be rejected without losing valid regular timing at t0 + 480m.
        (string Name, string Json, DateTime PollAt)[] mutations =
        [
            ("deadline shortened to T+5s",
                validJson.Replace(t0.AddMinutes(5).ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture),
                                  t0.AddSeconds(5).ToFileTimeUtc().ToString(System.Globalization.CultureInfo.InvariantCulture)),
                t0.AddSeconds(10)),
            ("completedFileTimeUtc removed",
                validJson.Replace($"\"completedFileTimeUtc\":{t0.ToFileTimeUtc()}", "\"completedFileTimeUtc\":null"),
                t0.AddMinutes(5)),
            ("issuing outcome changed to Cleaned",
                validJson.Replace("\"outcome\":\"Failed\"", "\"outcome\":\"Cleaned\""),
                t0.AddMinutes(5)),
            ("retry ordinal replaced with array [1]",
                validJson.Replace("\"ordinal\":1", "\"ordinal\":[1]"),
                t0.AddMinutes(5)),
            ("retry ordinal renamed to uppercase ORDINAL",
                validJson.Replace("\"ordinal\":1", "\"ORDINAL\":1"),
                t0.AddMinutes(5)),
        ];

        foreach (var (name, json, pollAt) in mutations)
        {
            var store = new Dictionary<string, object?>
            {
                ["SystemSchedule"] = "1:480",
                ["SystemScheduleState"] = json,
                ["SystemNextRetry"] = t0.AddSeconds(5).ToFileTimeUtc(),
                ["SystemRetryCount"] = 1
            };
            var drive = DiskJanitorScheduleStore.ReadDrive("System", n => store.TryGetValue(n, out var v) ? v : null);
            Assert.Equal(StoredScheduleState.Valid, drive.Schedule.State);
            Assert.True(drive.State.ValidRetryFor(drive.Schedule.Schedule, signIn) is null, name);
            Assert.False(drive.State.IsDue(drive.Schedule.Schedule, signIn, pollAt), name);
            Assert.True(drive.State.IsDue(drive.Schedule.Schedule, signIn, t0.AddMinutes(480)), name);
            var status = DashboardSummary.DescribeAutomaticCheck("System", drive.Schedule, signIn, drive.State, true, pollAt);
            Assert.DoesNotContain("Retry about", status.Message);
        }
    }

    [Fact]
    public void R2CopiedOrTransplantedRetryCannotAuthorizeAnotherDrive()
    {
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var signIn = t0.AddDays(-1);
        var schedule = new DiskJanitorSchedule(true, 480);
        const string enrolled = "Volume0123456789abcdef";

        // 1. Legacy whole-record copy: System -> Data while Data is anchored at t0.
        var sysLegacy = DiskJanitorCheckState.WithBoundRetry(schedule, signIn, t0, t0.AddMinutes(5),
            "Failed: timeout", anchorUtc: null, generation: "legacy:System:1:480", ordinal: 1, scheduleBound: false, drive: "System");
        string sysLegacyJson = sysLegacy.SerializeStateJson(scheduleBound: false, schedule, "legacy:System:1:480", "System");
        var legacyStore = new Dictionary<string, object?>
        {
            ["SystemSchedule"] = "1:480",
            ["SystemScheduleState"] = sysLegacyJson,
            ["DataSchedule"] = "1:480",
            ["DataLastAutomaticCheck"] = t0.ToFileTimeUtc(),
            ["DataScheduleState"] = sysLegacyJson
        };
        var dataLegacy = DiskJanitorScheduleStore.ReadDrive("Data", n => legacyStore.TryGetValue(n, out var v) ? v : null);
        Assert.Null(dataLegacy.State.ValidRetryFor(dataLegacy.Schedule.Schedule, signIn));
        Assert.False(dataLegacy.State.IsDue(dataLegacy.Schedule.Schedule, signIn, t0.AddMinutes(5)));
        var sysCheck = DiskJanitorScheduleStore.ReadDrive("System", n => legacyStore.TryGetValue(n, out var v) ? v : null);
        Assert.NotNull(sysCheck.State.ValidRetryFor(sysCheck.Schedule.Schedule, signIn));

        // 2. Explicitly saved whole-record copy (System -> Data pauses Data) & transplanted retry alone (System -> enrolled Volume).
        var sysBound = DiskJanitorCheckState.WithBoundRetry(schedule, signIn, t0, t0.AddMinutes(5),
            "Failed: timeout", anchorUtc: t0.AddHours(-10), generation: "gen-sys", ordinal: 1, scheduleBound: true, drive: "System");
        string sysBoundJson = sysBound.SerializeStateJson(scheduleBound: true, schedule, "gen-sys", "System");
        var volOwn = new DiskJanitorCheckState(t0, null, null, null, null, "gen-vol",
            Attempt: null, Retry: sysBound.Retry, HasStateRecord: true, ScheduleBound: true,
            StateEnabled: true, StateMinutes: 480, DriveKey: enrolled, StateDrive: enrolled);
        var boundStore = new Dictionary<string, object?>
        {
            ["SystemSchedule"] = "1:480",
            ["SystemScheduleState"] = sysBoundJson,
            ["DataSchedule"] = "1:480",
            ["DataScheduleState"] = sysBoundJson,
            [enrolled + "Schedule"] = "1:480",
            [enrolled + "ScheduleState"] = volOwn.SerializeStateJson(scheduleBound: true, schedule, "gen-vol", enrolled)
        };
        var dataBound = DiskJanitorScheduleStore.ReadDrive("Data", n => boundStore.TryGetValue(n, out var v) ? v : null);
        Assert.True(dataBound.Schedule.IsPaused);
        Assert.False(dataBound.State.IsDue(dataBound.Schedule.Schedule, signIn, t0.AddMinutes(5)));
        var volBound = DiskJanitorScheduleStore.ReadDrive(enrolled, n => boundStore.TryGetValue(n, out var v) ? v : null);
        Assert.Equal(StoredScheduleState.Valid, volBound.Schedule.State);
        Assert.Null(volBound.State.ValidRetryFor(volBound.Schedule.Schedule, signIn));
        Assert.False(volBound.State.IsDue(volBound.Schedule.Schedule, signIn, t0.AddMinutes(5)));
    }

    [Fact]
    public void R4OutcomeReportsTheCorrectAttemptDuringInProgressSaveAndRecovery()
    {
        var signIn = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var t1 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 12, 14, 18, 0, 0, DateTimeKind.Utc);
        var schedule = new DiskJanitorSchedule(true, 480);

        // Check #1 completed at t1 (NoAction), then check #2 started at t2 (InProgress) under the same generation.
        var inProgressDuringNext = new DiskJanitorCheckState(
            AnchorUtc: t1,
            LastAttemptUtc: t2,
            LastSuccessUtc: t1,
            LastOutcome: "NoAction: ok",
            NextRetryUtc: null,
            ScheduleGeneration: "gen-1",
            Attempt: new("a2", "Regular", t2, null, "gen-1", signIn, "InProgress", 0, null, null, false, "System"),
            Retry: null,
            HasStateRecord: true,
            ScheduleBound: true,
            StateEnabled: true,
            StateMinutes: 480,
            LastOutcomeAttemptUtc: t1,
            DriveKey: "System",
            StateDrive: "System");

        string duringText = DashboardSummary.DescribeLastCheck(inProgressDuringNext, schedule, signIn);
        Assert.Contains("in progress or did not finish", duringText);
        Assert.Contains(t2.ToLocalTime().ToString("g"), duringText);
        Assert.DoesNotContain("completed.", duringText);

        // Saving a newer schedule (gen-2) while a2 (gen-1) is still InProgress shows check #1 (t1 completed),
        // never t2 as completed and never t2 as active under gen-2.
        var afterSave = inProgressDuringNext with { ScheduleGeneration = "gen-2" };
        string afterSaveText = DashboardSummary.DescribeLastCheck(afterSave, schedule, signIn);
        Assert.Contains(t1.ToLocalTime().ToString("g"), afterSaveText);
        Assert.Contains("completed.", afterSaveText);
        Assert.DoesNotContain(t2.ToLocalTime().ToString("g"), afterSaveText);
        Assert.DoesNotContain("in progress", afterSaveText);

        // When there was no prior completed outcome before a2, gen-2 shows empty (never active or completed).
        var afterSaveNoPrior = afterSave with { LastOutcome = null, LastOutcomeAttemptUtc = null };
        Assert.Equal("", DashboardSummary.DescribeLastCheck(afterSaveNoPrior, schedule, signIn));

        // Interrupted recovery of a2 reports t2 as interrupted, not completed.
        var interrupted = inProgressDuringNext with
        {
            LastOutcome = "Interrupted: Previous scheduled check ended unexpectedly.",
            LastOutcomeAttemptUtc = t2,
            Attempt = inProgressDuringNext.Attempt! with
            {
                State = "Interrupted",
                CompletedUtc = t2.AddMinutes(2),
                Outcome = "Interrupted",
                ReasonText = "Previous scheduled check ended unexpectedly."
            }
        };
        string interruptedText = DashboardSummary.DescribeLastCheck(interrupted, schedule, signIn);
        Assert.Contains("was interrupted before completing", interruptedText);
        Assert.Contains(t2.ToLocalTime().ToString("g"), interruptedText);
        Assert.DoesNotContain("completed.", interruptedText);
    }

    [Fact]
    public void R6SavingLegacySchedulePreservesAttemptTimestampAndOutcomeWithoutInventingSessionOrRetry()
    {
        var signIn = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var tSuccess = new DateTime(2026, 12, 14, 4, 0, 0, DateTimeKind.Utc);
        var tAttempt = new DateTime(2026, 12, 14, 7, 0, 0, DateTimeKind.Utc);
        var tSave = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["SystemSchedule"] = "1:480",
            ["SystemLastAutomaticCheck"] = tAttempt.ToFileTimeUtc(),
            ["SystemLastAttempt"] = tAttempt.ToFileTimeUtc(),
            ["SystemLastSuccessfulCheck"] = tSuccess.ToFileTimeUtc(),
            ["SystemLastOutcome"] = "Failed: transient before upgrade"
        };
        object? Read(string name) => store.TryGetValue(name, out var v) ? v : null;
        void Write(string name, object val, string kind) => store[name] = val;
        void Delete(string name) => store.Remove(name);

        // Save new interval, then disable, then re-enable.
        var s1 = DiskJanitorScheduleStore.Save("System", new(true, 720), tSave, Read, Write, Delete);
        var s2 = DiskJanitorScheduleStore.Save("System", new(false, 720), tSave.AddMinutes(1), Read, Write, Delete, s1.Generation);
        var s3 = DiskJanitorScheduleStore.Save("System", new(true, 120), tSave.AddMinutes(2), Read, Write, Delete, s2.Generation);

        var reloaded = DiskJanitorScheduleStore.ReadDrive("System", Read);
        Assert.Equal(s3.Generation, reloaded.Generation);
        Assert.Equal(tSave.AddMinutes(2), reloaded.State.AnchorUtc);
        Assert.Equal(tSuccess, reloaded.State.LastSuccessUtc);
        Assert.Equal("Failed: transient before upgrade", reloaded.State.LastOutcome);
        Assert.Null(reloaded.State.Attempt);
        Assert.Null(reloaded.State.Retry);
        string text = DashboardSummary.DescribeLastCheck(reloaded.State, reloaded.Schedule.Schedule, signIn);
        Assert.Contains(tAttempt.ToLocalTime().ToString("g"), text);
        Assert.Contains("did not complete", text);
        Assert.DoesNotContain("Retry about", text);

        // Missing legacy history must stay empty (never fabricate history from save time).
        var emptyStore = new Dictionary<string, object?>(StringComparer.Ordinal) { ["DataSchedule"] = "1:480" };
        DiskJanitorScheduleStore.Save("Data", new(true, 60), tSave,
            n => emptyStore.TryGetValue(n, out var v) ? v : null,
            (n, v, _) => emptyStore[n] = v,
            n => emptyStore.Remove(n));
        var emptyReloaded = DiskJanitorScheduleStore.ReadDrive("Data", n => emptyStore.TryGetValue(n, out var v) ? v : null);
        Assert.Equal("", DashboardSummary.DescribeLastCheck(emptyReloaded.State, emptyReloaded.Schedule.Schedule, signIn));
    }

    // ==============================================================================================
    // T02 Follow-up 2 Regressions (Independent review of 6700495: R7, R8, R9)
    // ==============================================================================================

    // Genuine serialized output captured from commit ace0bc7 (System=1:480, Data=0:480, signIn=T-1d, anchor=T-480m, timeout at T).
    private const string Ace0bc7FixtureJson =
        """{"version":2,"scheduleBound":false,"enabled":true,"minutes":480,"generation":"legacy:1:480","anchorFileTimeUtc":134416872000000000,"lastSuccessFileTimeUtc":null,"lastOutcome":"Failed: transient timeout before deletion (fake)","attempt":{"id":"1dca7a21d2f84eb8b2dfdd5e689661a5","reason":"Regular","startedFileTimeUtc":134417160000000000,"completedFileTimeUtc":134417160000000000,"generation":"legacy:1:480","sessionFileTimeUtc":134416296000000000,"state":"Completed","retryOrdinal":0,"outcome":"Failed","reasonText":"transient timeout before deletion (fake)","retryEligible":true},"retry":{"dueFileTimeUtc":134417163000000000,"ordinal":1,"issuingAttemptId":"1dca7a21d2f84eb8b2dfdd5e689661a5","generation":"legacy:1:480","sessionFileTimeUtc":134416296000000000}}""";

    [Fact]
    public void R7UpgradingAce0bc7RecordPreservesLastAttemptTimingAndDiscardsUnattributedRetry()
    {
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var signIn = t0.AddDays(-1);
        var store = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["SystemSchedule"] = "1:480",
            ["DataSchedule"] = "0:480",
            ["SystemLastAutomaticCheck"] = 134416872000000000L,
            ["SystemLastAttempt"] = 134417160000000000L,
            ["SystemLastAttemptId"] = "1dca7a21d2f84eb8b2dfdd5e689661a5",
            ["SystemLastOutcome"] = "Failed: transient timeout before deletion (fake)",
            ["SystemNextRetry"] = 134417163000000000L,
            ["SystemRetryCount"] = 1,
            ["SystemScheduleState"] = Ace0bc7FixtureJson
        };

        var drive = DiskJanitorScheduleStore.ReadDrive("System", n => store.TryGetValue(n, out var v) ? v : null);
        Assert.Equal(StoredScheduleState.Valid, drive.Schedule.State);
        Assert.Null(drive.State.ValidRetryFor(drive.Schedule.Schedule, signIn));
        Assert.Equal(t0.AddMinutes(480), drive.State.NextCheckUtc(drive.Schedule.Schedule, signIn));
        Assert.False(drive.State.IsDue(drive.Schedule.Schedule, signIn, t0.AddSeconds(30)));
        Assert.False(drive.State.IsDue(drive.Schedule.Schedule, signIn, t0.AddMinutes(5)));
        Assert.True(drive.State.IsDue(drive.Schedule.Schedule, signIn, t0.AddMinutes(480)));
        var status = DashboardSummary.DescribeAutomaticCheck("System", drive.Schedule, signIn, drive.State, true, t0.AddSeconds(30));
        Assert.Equal(AutomaticCheckState.Scheduled, status.State);
        Assert.Equal(t0.AddMinutes(480), status.NextUtc);
        Assert.DoesNotContain("Retry about", status.Message);

        // New sign-in after upgrade still honors the full 480-minute sign-in delay.
        var newSignIn = t0.AddMinutes(30);
        Assert.Equal(newSignIn.AddMinutes(480), drive.State.NextCheckUtc(drive.Schedule.Schedule, newSignIn));
        Assert.False(drive.State.IsDue(drive.Schedule.Schedule, newSignIn, newSignIn.AddMinutes(479)));
    }

    [Fact]
    public void R8AmbiguousDuplicateKeysAndMalformedSyntaxAreRejectedConsistently()
    {
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var signIn = t0.AddDays(-1);
        var schedule = new DiskJanitorSchedule(true, 480);
        string validJson = DiskJanitorCheckState.WithBoundRetry(schedule, signIn, t0, t0.AddMinutes(5),
            "Failed: timeout", anchorUtc: t0.AddHours(-10), generation: "gen-r8", ordinal: 1, scheduleBound: true, drive: "System")
            .SerializeStateJson(scheduleBound: true, schedule, "gen-r8", "System");

        (string Name, string Json, bool ExpectPaused)[] cases =
        [
            ("duplicate retry ordinal (2 then 1)", validJson.Replace("\"ordinal\":1", "\"ordinal\":2,\"ordinal\":1"), false),
            ("duplicate retry ordinal (1 then 2)", validJson.Replace("\"ordinal\":1", "\"ordinal\":1,\"ordinal\":2"), false),
            ("unicode-escaped duplicate retry ordinal", validJson.Replace("\"ordinal\":1", "\"\\u006frdinal\":2,\"ordinal\":1"), false),
            ("duplicate retry drive (Data then System)", validJson.Replace("\"retry\":{\"dueFileTimeUtc\"", "\"retry\":{\"drive\":\"Data\",\"dueFileTimeUtc\""), false),
            ("duplicate attempt outcome (Cleaned then Failed)", validJson.Replace("\"outcome\":\"Failed\"", "\"outcome\":\"Cleaned\",\"outcome\":\"Failed\""), true),
            ("duplicate attempt outcome (Failed then Cleaned)", validJson.Replace("\"outcome\":\"Failed\"", "\"outcome\":\"Failed\",\"outcome\":\"Cleaned\""), true),
            ("duplicate root drive (Data then System)", validJson.Replace("\"version\":2,\"drive\":\"System\"", "\"version\":2,\"drive\":\"Data\",\"drive\":\"System\""), true),
            ("duplicate root drive (System then Data)", validJson.Replace("\"version\":2,\"drive\":\"System\"", "\"version\":2,\"drive\":\"System\",\"drive\":\"Data\""), true),
            ("unquoted ordinal key", validJson.Replace("\"ordinal\":1", "ordinal:1"), true),
            ("single-quoted ordinal key", validJson.Replace("\"ordinal\":1", "'ordinal':1"), true),
            ("attempt state as array", validJson.Replace("\"state\":\"Completed\"", "\"state\":[\"Completed\"]"), true),
            ("attempt reason as array", validJson.Replace("\"reason\":\"Regular\"", "\"reason\":[\"Regular\"]"), true),
        ];

        foreach (var (name, json, expectPaused) in cases)
        {
            var store = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["SystemSchedule"] = "1:480",
                ["SystemScheduleState"] = json,
                ["SystemNextRetry"] = t0.AddMinutes(5).ToFileTimeUtc(),
                ["SystemRetryCount"] = 1
            };
            var drive = DiskJanitorScheduleStore.ReadDrive("System", n => store.TryGetValue(n, out var v) ? v : null);
            Assert.True(drive.Schedule.IsPaused == expectPaused, name);
            Assert.Null(drive.State.ValidRetryFor(drive.Schedule.Schedule, signIn));
            Assert.False(drive.State.IsDue(drive.Schedule.Schedule, signIn, t0.AddMinutes(5)), name);
            Assert.True(drive.State.IsDue(drive.Schedule.Schedule, signIn, t0.AddMinutes(480)) == !expectPaused, name);
            var status = DashboardSummary.DescribeAutomaticCheck("System", drive.Schedule, signIn, drive.State, true, t0.AddMinutes(5));
            Assert.DoesNotContain("Retry about", status.Message);
            if (expectPaused)
                Assert.Equal(AutomaticCheckState.Paused, status.State);
        }
    }

    [Fact]
    public void R11UnicodeInScheduleRecordsIsValidatedBeforeAuthorization()
    {
        var schedule = new DiskJanitorSchedule(true, 480);
        var start = SignIn.AddDays(1);
        var due = start.AddMinutes(5);
        string json = DiskJanitorCheckState.WithBoundRetry(schedule, SignIn, start, due,
            "Failed: timeout", generation: "gen-r11").SerializeStateJson(true, schedule, "gen-r11");
        (string From, string To, bool Pause)[] cases =
        [
            ("System", @"Syst\u0000em", true),
            ("Completed", @"Com\u0000pleted", true),
            ("\"issuingAttemptId\":\"", "\"issuingAttemptId\":\"\\u0000", false),
            ("\"reasonText\":\"", "\"reasonText\":\"\\ud800", true),
            ("\"ordinal\":1", "\"\\udc00\":1,\"ordinal\":1", true),
            ("\"reasonText\":\"", "\"reasonText\":\"\\udc00\\ud800", true),
        ];
        foreach (var (from, to, pause) in cases)
        {
            string damaged = json.Replace(from, to, StringComparison.Ordinal);
            Assert.NotEqual(json, damaged);
            var stored = DiskJanitorScheduleStore.ReadDrive("System",
                key => key == "SystemSchedule" ? "1:480" : key == "SystemScheduleState" ? damaged : null);
            Assert.Equal(pause, stored.Schedule.IsPaused);
            Assert.False(stored.State.IsDue(stored.Schedule.Schedule, SignIn, due));
            Assert.Null(stored.State.ValidRetryFor(stored.Schedule.Schedule, SignIn));
            Assert.Equal(!pause, stored.State.IsDue(stored.Schedule.Schedule, SignIn, start.AddMinutes(480)));
        }
        var valid = DiskJanitorCheckState.ParseStateJson(json.Replace("timeout", @"\ud83d\udcc1"));
        Assert.False(valid.StateRecordInvalid);
        Assert.True(valid.IsDue(schedule, SignIn, due));
    }

    [Fact]
    public void R12AnUnrepresentableRegularDeadlineBlocksEvenAnOtherwiseValidRetry()
    {
        var schedule = new DiskJanitorSchedule(true, 480);
        var start = SignIn.AddDays(1);
        var due = start.AddMinutes(5);
        var valid = DiskJanitorCheckState.WithBoundRetry(schedule, SignIn, start, due, "Failed: timeout");
        Assert.True(valid.IsDue(schedule, SignIn, due));
        var invalid = valid with { AnchorUtc = DateTime.FromFileTimeUtc(2650467743999999999L) };
        Assert.Null(invalid.NextCheckUtc(schedule, SignIn));
        Assert.False(invalid.IsDue(schedule, SignIn, due));
        Assert.DoesNotContain("Retry about", DashboardSummary.DescribeLastCheck(invalid, schedule, SignIn));
        Assert.Equal(AutomaticCheckState.Unavailable,
            DashboardSummary.DescribeAutomaticCheck("System", schedule, SignIn, invalid, true, due).State);
    }

    [Fact]
    public void R9ExtremeTimestampsHandleOverflowBoundariesSafelyWithoutThrowing()
    {
        const long maxFt = 2650467743999999999L;
        var maxDt = DateTime.FromFileTimeUtc(maxFt);
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var signIn = t0.AddDays(-1);
        var schedule480 = new DiskJanitorSchedule(true, 480);
        var schedule1440 = new DiskJanitorSchedule(true, 1440);

        // 1. Extreme retry record with started=completed=MaxFileTime: must not throw, must not be due, must report Unavailable.
        var extremeRetryState = new DiskJanitorCheckState(
            AnchorUtc: t0.AddHours(-10),
            LastAttemptUtc: maxDt,
            LastSuccessUtc: null,
            LastOutcome: "Failed: timeout",
            NextRetryUtc: maxDt,
            ScheduleGeneration: "gen-r9",
            Attempt: new("a1", "Regular", maxDt, maxDt, "gen-r9", signIn, "Completed", 0, "Failed", "timeout", true, "System"),
            Retry: new(maxDt, 1, "a1", "gen-r9", signIn, "System"),
            HasStateRecord: true,
            ScheduleBound: true,
            StateEnabled: true,
            StateMinutes: 480,
            LastOutcomeAttemptUtc: maxDt,
            DriveKey: "System",
            StateDrive: "System");
        Assert.Null(extremeRetryState.ValidRetryFor(schedule480, signIn));
        Assert.Null(extremeRetryState.NextCheckUtc(schedule480, signIn));
        Assert.False(extremeRetryState.IsDue(schedule480, signIn, t0.AddMinutes(5)));
        var extremeStatus = DashboardSummary.DescribeAutomaticCheck("System", schedule480, signIn, extremeRetryState, true, t0.AddMinutes(5));
        Assert.Equal(AutomaticCheckState.Unavailable, extremeStatus.State);
        Assert.Null(extremeStatus.NextUtc);

        // 2. Extreme regular anchor without retry: must not throw, must report Unavailable and IsDue=false.
        var extremeAnchor = DiskJanitorCheckState.Empty with { AnchorUtc = maxDt, DriveKey = "System" };
        Assert.Null(extremeAnchor.NextCheckUtc(schedule1440, signIn));
        Assert.False(extremeAnchor.IsDue(schedule1440, signIn, t0));
        Assert.Equal(AutomaticCheckState.Unavailable, DashboardSummary.DescribeAutomaticCheck("System", schedule1440, signIn, extremeAnchor, true, t0).State);

        // 3. Exact boundaries for 5m and 15m retry delays.
        var s5Ok = maxDt.AddMinutes(-5);
        var b5Ok = DiskJanitorCheckState.WithBoundRetry(schedule1440, s5Ok.AddHours(-1), s5Ok, maxDt, "Failed: t", anchorUtc: s5Ok.AddHours(-1), generation: "g", ordinal: 1);
        Assert.NotNull(b5Ok.ValidRetryFor(schedule1440, s5Ok.AddHours(-1)));
        var s5Over = s5Ok.AddTicks(1);
        var b5Over = DiskJanitorCheckState.WithBoundRetry(schedule1440, s5Over.AddHours(-1), s5Over, maxDt, "Failed: t", anchorUtc: s5Over.AddHours(-1), generation: "g", ordinal: 1);
        Assert.Null(b5Over.ValidRetryFor(schedule1440, s5Over.AddHours(-1)));

        var s15Ok = maxDt.AddMinutes(-15);
        var b15Ok = DiskJanitorCheckState.WithBoundRetry(schedule1440, s15Ok.AddHours(-1), s15Ok, maxDt, "Failed: t", anchorUtc: s15Ok.AddHours(-1), generation: "g", ordinal: 2);
        Assert.NotNull(b15Ok.ValidRetryFor(schedule1440, s15Ok.AddHours(-1)));
        var s15Over = s15Ok.AddTicks(1);
        var b15Over = DiskJanitorCheckState.WithBoundRetry(schedule1440, s15Over.AddHours(-1), s15Over, maxDt, "Failed: t", anchorUtc: s15Over.AddHours(-1), generation: "g", ordinal: 2);
        Assert.Null(b15Over.ValidRetryFor(schedule1440, s15Over.AddHours(-1)));

        // 4. Exact boundaries for maximum regular interval (1440m) on sign-in and anchor.
        Assert.Equal(maxDt, schedule1440.NextCheckUtc(maxDt.AddMinutes(-1440), null));
        Assert.Null(schedule1440.NextCheckUtc(maxDt.AddMinutes(-1440).AddTicks(1), null));
        Assert.False(schedule1440.IsDue(maxDt.AddMinutes(-1440).AddTicks(1), maxDt, null));
        var alignedSignIn = maxDt.AddDays(-3);
        var anchorOk = maxDt.AddMinutes(-1440).AddSeconds(5);
        Assert.Equal(maxDt, schedule1440.NextCheckUtc(alignedSignIn, anchorOk));
        Assert.True(schedule1440.IsDue(alignedSignIn, maxDt, anchorOk));
        Assert.Null(schedule1440.NextCheckUtc(alignedSignIn, anchorOk.AddTicks(1)));
        Assert.False(schedule1440.IsDue(alignedSignIn, maxDt, anchorOk.AddTicks(1)));
        // When sign-in is unaligned so the next slot boundary exceeds DateTime.MaxValue, NextCheckUtc returns null safely.
        Assert.Null(schedule1440.NextCheckUtc(anchorOk.AddDays(-2), anchorOk));

        // 5. Valid control retains its expected deadline.
        var validControl = DiskJanitorCheckState.WithBoundRetry(schedule480, signIn, t0, t0.AddMinutes(5), "Failed: timeout", anchorUtc: t0.AddHours(-10), generation: "gen-ok", ordinal: 1);
        Assert.Equal(t0.AddMinutes(5), validControl.NextCheckUtc(schedule480, signIn));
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
