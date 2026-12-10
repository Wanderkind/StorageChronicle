using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DiskJanitorTests
{
    [Fact]
    public void UsesTheCurrentUsersLocalDataOrRegisteredInstall()
    {
        string localData = Path.Combine(Path.GetTempPath(), "Another User", "AppData", "Local");
        string customInstall = Path.Combine(Path.GetTempPath(), "DiskJanitor at another location");
        Assert.Equal(Path.Combine(localData, "DiskJanitor"), DiskJanitorPaths.Resolve(localData));
        Assert.Equal(customInstall, DiskJanitorPaths.Resolve(localData, customInstall));
        Assert.Throws<ArgumentException>(() => DiskJanitorPaths.Resolve(localData, @"relative\location"));
    }

    [Fact]
    public void ShowsHistoryFromANonCSystemDrive()
    {
        string[] lines =
        [
            "[2026-12-10 20:00:04 +09:00] INFO E: free before: 14000000000 bytes (sample). Force=False WhatIf=False Scheduled=True Manual=False",
            "[2026-12-10 20:00:05 +09:00] INFO E: free after run: 14000000020 bytes (sample)"
        ];
        var last = Assert.IsType<DiskJanitorRun>(DiskJanitorRun.ParseLastCompleted(lines));
        Assert.Equal("E:", last.Drive);
        Assert.Equal(14000000020, last.AfterBytes);
    }

    [Theory]
    [InlineData(0, 15, 20)]
    [InlineData(15, 15, 20)]
    [InlineData(8, 20, 20)]
    public void RejectsInvalidThresholdOrder(int urgent, int preventive, int target)
    {
        Assert.Throws<ArgumentException>(() => new DiskJanitorSettings(urgent, preventive, target).Validate());
    }

    [Fact]
    public void SavedSettingsUseTheSharedJsonNames()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new DiskJanitorSettings(9, 17, 25);
            Assert.Equal(DiskJanitorSettings.Default, DiskJanitorSettings.Read(root.FullName));
            settings.Save(root.FullName);
            Assert.Equal(settings, DiskJanitorSettings.Read(root.FullName));
            var json = File.ReadAllText(Path.Combine(root.FullName, "settings.json"));
            Assert.Contains("\"urgentGiB\": 9", json);
            Assert.Contains("\"preventiveGiB\": 17", json);
            Assert.Contains("\"targetGiB\": 25", json);
            Assert.Empty(Directory.GetFiles(root.FullName, "*.tmp"));
        }
        finally
        {
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    [Fact]
    public void IncompleteOrMalformedSettingsAreRejected()
    {
        var root = Directory.CreateTempSubdirectory();
        var file = Path.Combine(root.FullName, "settings.json");
        try
        {
            File.WriteAllText(file, """{"urgentGiB":8,"preventiveGiB":15,"targetGiB":"20"}""");
            Assert.Throws<InvalidDataException>(() => DiskJanitorSettings.Read(root.FullName));
            File.WriteAllText(file, """{"urgentGiB":8}""");
            Assert.Throws<InvalidDataException>(() => DiskJanitorSettings.Read(root.FullName));
            File.WriteAllText(file, """{"urgentGiB":3,"urgentGiB":8,"preventiveGiB":15,"targetGiB":20}""");
            Assert.Throws<InvalidDataException>(() => DiskJanitorSettings.Read(root.FullName));
        }
        finally
        {
            File.Delete(file);
            root.Delete();
        }
    }

    [Fact]
    public void IgnoresPreviewsFixturesAndInterruptedRuns()
    {
        string[] lines =
        [
            "[2026-12-10 20:00:00 +09:00] INFO C: free before: 16000000000 bytes (sample). Force=False WhatIf=False Scheduled=True",
            "[2026-12-10 20:00:01 +09:00] OK C: is at or above 15 GiB. Free after: 16000000000 bytes (sample).",
            "[2026-12-10 20:01:00 +09:00] INFO C: free before: 16000000000 bytes (sample). Force=False WhatIf=True Scheduled=False Manual=True",
            "[2026-12-10 20:01:01 +09:00] INFO C: free after run: 16000000000 bytes (sample)",
            "[2026-12-10 20:02:00 +09:00] INFO C: free before: 16000000000 bytes (sample). Force=True WhatIf=False Scheduled=False",
            "[2026-12-10 20:02:01 +09:00] INFO Fixture-only installer test at C:\\test.",
            "[2026-12-10 20:02:02 +09:00] INFO C: free after run: 16000100000 bytes (sample)",
            "[2026-12-10 20:03:00 +09:00] INFO C: free before: 16000000000 bytes (sample). Force=False WhatIf=False Scheduled=False Manual=True"
        ];
        var last = Assert.IsType<DiskJanitorRun>(DiskJanitorRun.ParseLastCompleted(lines));
        Assert.Equal("Scheduled", last.Source);
        Assert.Equal("OK", last.Outcome);
        Assert.Equal(16000000000, last.AfterBytes);
    }

    [Fact]
    public void ReportsManualCleanupAndPreventiveDeferrals()
    {
        string[] lines =
        [
            "[2026-12-10 20:00:00 +09:00] INFO C: free before: 14000000000 bytes (sample). Force=False WhatIf=False Scheduled=True",
            "[2026-12-10 20:00:03 +09:00] DEFER Preventive cleanup | running on battery. Free after check: 14000000000 bytes (sample)."
        ];
        Assert.Equal("Deferred", DiskJanitorRun.ParseLastCompleted(lines)?.Outcome);
        string[] manual =
        [
            "[2026-12-10 20:00:04 +09:00] INFO C: free before: 14000000000 bytes (sample). Force=False WhatIf=False Scheduled=False Manual=True",
            "[2026-12-10 20:00:05 +09:00] REMOVED C:\\cache | 20 bytes",
            "[2026-12-10 20:00:06 +09:00] INFO C: free after run: 14000000020 bytes (sample)"
        ];
        var last = Assert.IsType<DiskJanitorRun>(DiskJanitorRun.ParseLastCompleted(lines.Concat(manual)));
        Assert.Equal("Manual", last.Source);
        Assert.Equal("Cleanup complete", last.Outcome);
        Assert.Equal(14000000020, last.AfterBytes);
    }
}
