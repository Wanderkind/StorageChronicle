using Microsoft.Data.Sqlite;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DashboardTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sc-dashboard-");
    private static readonly DateTimeOffset Base = DateTimeOffset.Parse("2026-11-01T00:00:00Z");
    private const long GiB = CleanupPolicy.GiB;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(true);
    }

    private static DiskSnapshot Snap(string root, string volume, DateTimeOffset when, long? freeBefore, long? freeAfter, params (string Name, long Size)[] files) =>
        new(0, root, volume, when, when.AddMinutes(10), 500 * GiB, freeBefore, freeAfter,
            files.Select(file => new FileRecord(Path.Combine(root, file.Name), file.Size, file.Size, file.Name, 1, when)).ToArray(), []);

    /// <summary>Two volumes, irregular times, a missing reading, two comparable snapshots and an unrelated root.</summary>
    private (SqliteSnapshotRepository Store, string RootC, string RootD) Fixture()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "dashboard.db"));
        string rootC = Path.Combine(_root.FullName, "c-root");
        string rootD = Path.Combine(_root.FullName, "d-root");
        string other = Path.Combine(_root.FullName, "unrelated");
        store.Save(Snap(rootC, "C:\\", Base, 30 * GiB, 29 * GiB, ("a\\x.bin", 100), ("b\\y.bin", 100)));
        store.Save(Snap(rootD, "D:\\", Base.AddHours(5), 100 * GiB, null, ("q.bin", 10)));                  // missing end reading
        store.Save(Snap(rootC, "C:\\", Base.AddDays(1).AddHours(3), 28 * GiB, 27 * GiB, ("a\\x.bin", 5000), ("a\\sub\\z.bin", 4000), ("b\\y.bin", 300)));
        store.Save(Snap(other, "C:\\", Base.AddDays(9), 20 * GiB, 20 * GiB, ("only.bin", 1)));             // unrelated root, single snapshot
        store.RecordVolumeMeasurement(new("C:\\", Base.AddDays(9).AddHours(1), 19 * GiB, 500 * GiB, "Dashboard refresh"));
        return (store, rootC, rootD);
    }

    [Fact]
    public void FreeSpaceHistoryUsesOnlyStoredMeasurementsAndShowsGaps()
    {
        var (store, _, _) = Fixture();
        var measurements = store.ListVolumeMeasurements();
        var c = DashboardSummary.BuildSeries("C:\\", measurements);
        Assert.Equal([30, 29, 28, 27, 20, 20, 19], c.Points.Select(point => point.FreeBytes / GiB));
        Assert.True(c.Points[4].GapBefore);   // eight days without a reading
        Assert.False(c.Points[1].GapBefore);
        Assert.True(c.CanDrawLine);
        var d = DashboardSummary.BuildSeries("D:\\", measurements);
        Assert.Single(d.Points);
        Assert.Equal(1, d.MissingMeasurements);
        Assert.False(d.CanDrawLine); // one reading is not a trend
        Assert.Empty(DashboardSummary.BuildSeries("E:\\", measurements).Points);
    }

    [Fact]
    public void GrowthUsesTheLatestComparablePairAndNeverDoubleCounts()
    {
        var (store, rootC, _) = Fixture();
        var pair = Assert.Single(store.LatestComparablePairs()); // D: and the unrelated root have one snapshot each
        Assert.Equal(rootC, pair.RootPath);
        Assert.Null(pair.ComparisonId); // computing it is offered, never done automatically
        var comparison = store.CompareAndStore(pair.BaselineId, pair.CurrentId);
        store.BuildFolderSummary(comparison.Id);
        pair = Assert.Single(store.LatestComparablePairs());
        Assert.True(pair.HasFolderSummary);

        var folders = store.ReadFolderPage(comparison.Id, 0, 100, true).Folders;
        Assert.Contains(folders, folder => folder.FolderPath == Path.Combine(rootC, "a", "sub"));
        var top = DashboardSummary.TopGrowth(folders, 5);
        // a\sub is inside a, so listing it too would count its growth twice.
        Assert.Equal([Path.Combine(rootC, "a"), Path.Combine(rootC, "b")], top.Select(folder => folder.FolderPath));
    }

    [Fact]
    public void PreviewEvidenceIsLabelledByAgeAndVolume()
    {
        var now = Base.AddDays(10);
        Assert.Equal("Preview needed.", DashboardSummary.DescribePreview("System", null, "v", now).Message);
        var summary = new CleanupPreviewSummary(1, "System", "v", now.AddHours(-2), 12, 3 * GiB, 2 * GiB, true);
        Assert.Equal(PreviewEvidenceState.Current, DashboardSummary.DescribePreview("System", summary, "v", now).State);
        Assert.Equal(PreviewEvidenceState.Stale, DashboardSummary.DescribePreview("System", summary with { CreatedUtc = now.AddDays(-3) }, "v", now).State);
        Assert.Equal(PreviewEvidenceState.PreviewNeeded, DashboardSummary.DescribePreview("System", summary, "other", now).State);
        Assert.Equal(PreviewEvidenceState.PreviewNeeded, DashboardSummary.DescribePreview("System", summary with { Complete = false }, "v", now).State);

        string state = Path.Combine(_root.FullName, "state");
        CleanupPreviewSummaries.Save(state, summary);
        Assert.Equal(summary, CleanupPreviewSummaries.Read(state, "System"));
        Assert.Null(CleanupPreviewSummaries.Read(state, "Data"));
    }

    [Fact]
    public void AutomaticCheckStatesAreDistinct()
    {
        var signIn = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        var on = new DiskJanitorSchedule(true, 30);
        Assert.Equal(AutomaticCheckState.Disconnected, DashboardSummary.DescribeSchedule("E", on, signIn, null, false, signIn).State);
        Assert.Equal(AutomaticCheckState.Off, DashboardSummary.DescribeSchedule("C", on with { Enabled = false }, signIn, null, true, signIn).State);
        Assert.Equal(AutomaticCheckState.Unavailable, DashboardSummary.DescribeSchedule("C", null, signIn, null, true, signIn).State);
        Assert.Equal(AutomaticCheckState.Unavailable, DashboardSummary.DescribeSchedule("C", on, null, null, true, signIn).State);
        var scheduled = DashboardSummary.DescribeSchedule("C", on, signIn, null, true, signIn.AddMinutes(10));
        Assert.Equal((AutomaticCheckState.Scheduled, signIn.AddMinutes(30)), (scheduled.State, scheduled.NextUtc));
        Assert.Equal(AutomaticCheckState.Overdue, DashboardSummary.DescribeSchedule("C", on, signIn, null, true, signIn.AddHours(2)).State);
    }

    [Fact]
    public void EmptyAndSingleSnapshotDatabasesAreHandled()
    {
        var empty = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "empty.db"));
        Assert.Empty(empty.ListVolumeMeasurements());
        Assert.Empty(empty.LatestComparablePairs());
        Assert.Null(empty.LatestSnapshot());
        Assert.Empty(DashboardSummary.TopGrowth([], 5));
        var single = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "single.db"));
        single.Save(Snap(Path.Combine(_root.FullName, "s"), "C:\\", Base, 5 * GiB, 5 * GiB, ("f", 1)));
        Assert.Empty(single.LatestComparablePairs());
        Assert.Equal(2, DashboardSummary.BuildSeries("C:\\", single.ListVolumeMeasurements()).Points.Count);
    }

    [Fact]
    public void AnInaccessibleDatabaseFailsWithoutCreatingData()
    {
        string blocked = Path.Combine(_root.FullName, "not-a-folder");
        File.WriteAllText(blocked, "x");
        Assert.ThrowsAny<Exception>(() => new SqliteSnapshotRepository(Path.Combine(blocked, "db.sqlite")));
    }
}
