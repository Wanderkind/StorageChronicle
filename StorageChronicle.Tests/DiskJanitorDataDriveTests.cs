using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DiskJanitorDataDriveTests
{
    [Fact]
    public void NewDataPlansUseStandardThresholds()
    {
        var plan = DiskJanitorDataPlan.Empty;
        Assert.Equal((8, 15, 20), (plan.UrgentGiB, plan.PreventiveGiB, plan.TargetGiB));
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(0, 1440)]
    public void ScheduleOptionsRoundTrip(int enabled, int minutes)
    {
        var schedule = DiskJanitorSchedule.Parse($"{enabled}:{minutes}");
        Assert.Equal(enabled == 1, schedule.Enabled);
        Assert.Equal(minutes, schedule.Minutes);
        Assert.Equal($"{enabled}:{minutes}", schedule.Serialize());
        Assert.Throws<ArgumentException>(() => new DiskJanitorSchedule(true, 0).Serialize());
    }

    [Fact]
    public void ExistingDataPlanUsesItsExistingTriggerForBothModes()
    {
        var plan = DiskJanitorDataPlan.Parse("""
            {"version":2,"volumeIdentity":null,"groups":[],"triggerGiB":6,"targetGiB":22}
            """);
        Assert.Equal((6, 6, 22), (plan.UrgentGiB, plan.PreventiveGiB, plan.TargetGiB));
    }

    [Fact]
    public void VersionTwoRequiresBothThresholds()
    {
        Assert.Throws<InvalidDataException>(() => DiskJanitorDataPlan.Parse(
            """{"version":2,"volumeIdentity":null,"groups":[],"targetGiB":20}"""));
    }

    [Fact]
    public void SettingsUpgradeKeepsExistingApprovalsAndRejectsAStaleSave()
    {
        var temp = Directory.CreateTempSubdirectory();
        string path = Path.Combine(temp.FullName, "data-drive-cleanup.json");
        try
        {
            string volume = new('a', 64);
            string identity = new('b', 40);
            File.WriteAllText(path, $$"""
                {"version":1,"volumeIdentity":"{{volume}}","groups":[{"path":"D:\\game.pgn","kind":"exact",
                "folderIdentity":null,"files":[{"path":"D:\\game.pgn","identity":"{{identity}}","written":120,"length":5}]}]}
                """);
            var previous = DiskJanitorDataPlan.Load(temp.FullName);
            Assert.Equal((8, 20), (previous.Plan.TriggerGiB, previous.Plan.TargetGiB));

            var saved = DiskJanitorDataPlan.Save(temp.FullName, previous.Plan with { TriggerGiB = 5, TargetGiB = 12 },
                previous.Revision);

            Assert.Equal((2, 5, 12), (saved.Plan.Version, saved.Plan.TriggerGiB, saved.Plan.TargetGiB));
            var group = Assert.Single(saved.Plan.Groups);
            Assert.Equal(identity, Assert.Single(group.Files).Identity);
            Assert.Throws<IOException>(() => DiskJanitorDataPlan.Save(temp.FullName, previous.Plan, previous.Revision));
            Assert.Throws<ArgumentException>(() => DiskJanitorDataPlan.Save(temp.FullName,
                saved.Plan with { TriggerGiB = 12 }, saved.Revision));
        }
        finally
        {
            File.Delete(path);
            temp.Delete();
        }
    }

    [Fact]
    public void HistoryIncludesLegacyScheduledChecksAndIgnoresPreviews()
    {
        string[] lines =
        [
            "[2026-12-11 06:23:01 +09:00] INFO C: free before: 100 bytes (0 MiB). Force=False WhatIf=False Scheduled=True Manual=False",
            "[2026-12-11 06:23:03 +09:00] DATA D: has 999 bytes (0 MiB) free, above the 8 GiB emergency trigger.",
            "[2026-12-11 06:25:03 +09:00] DATA D: preview found 7 candidates totaling 999 bytes (0 MiB).",
            "[2026-12-11 06:27:01 +09:00] INFO C: free before: 100 bytes (0 MiB). Force=False WhatIf=True Scheduled=True Manual=False",
            "[2026-12-11 06:27:03 +09:00] DATA D: has 888 bytes (0 MiB) free, above the 8 GiB emergency trigger."
        ];
        var legacy = Assert.IsType<DiskJanitorRun>(DiskJanitorRun.ParseLastDataDriveCheck(lines));
        Assert.Equal(("D:", "Scheduled", "OK"), (legacy.Drive, legacy.Source, legacy.Outcome));
        Assert.Equal(999, legacy.BeforeBytes);
        Assert.Equal(999, legacy.AfterBytes);
        var current = DiskJanitorRun.ParseLastDataDriveCheck(lines.Append(
            "[2026-12-11 06:53:03 +09:00] DATA D: completed run | Manual | Cleanup complete | 300 | 9999 | "));
        Assert.Equal("Manual", current?.Source);
        Assert.Equal("Cleanup complete", current?.Outcome);
        Assert.Equal(300, current?.BeforeBytes);
        Assert.Equal(9999, current?.AfterBytes);
    }

    [Fact]
    public void HistoryReadsTheCompletedLegacyRemovalInsteadOfIndividualFiles()
    {
        var result = DiskJanitorRun.ParseLastDataDriveCheck(
        [
            "[2026-12-11 06:23:01 +09:00] INFO C: free before: 100 bytes (0 MiB). Force=False WhatIf=False Scheduled=True Manual=False",
            @"[2026-12-11 06:23:02 +09:00] DATA D: removed D:\game.pgn | 5 bytes (0 MiB)",
            "[2026-12-11 06:23:03 +09:00] DATA D: removed 1 candidates totaling 5 bytes (0 MiB). Free after: 999 bytes (0 MiB)."
        ]);
        Assert.Equal("Cleanup complete", result?.Outcome);
        Assert.Null(result?.BeforeBytes);
        Assert.Equal(999, result?.AfterBytes);
    }
}
