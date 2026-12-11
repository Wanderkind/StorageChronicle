using Microsoft.Data.Sqlite;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class SnapshotMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "StorageChronicleMaintenance-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "maintenance.db");
    private static readonly DateTimeOffset Base = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    public SnapshotMaintenanceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    private static DiskSnapshot Snap(string root, int day, params (string Name, long Size, string Identity)[] files) =>
        new(0, root, Path.GetPathRoot(root)!, Base.AddDays(day), Base.AddDays(day).AddMinutes(1), 1_000_000_000,
            500_000_000 - day, 500_000_000 - day * 10,
            files.Select(file => new FileRecord(Path.Combine(root, file.Name), file.Size, file.Size, file.Identity, 1, Base)).ToArray(),
            day % 2 == 0 ? [new ScanIssue(Path.Combine(root, "locked"), "ACCESS_DENIED", "fixture", IssueSeverity.Error)] : []);

    /// <summary>Two scan roots, a protected baseline, shared comparisons with folder summaries and shadow history.</summary>
    private (SqliteSnapshotRepository Store, long[] A, long[] B, long[] Comparisons) Fixture()
    {
        var store = new SqliteSnapshotRepository(Database);
        string rootA = Path.Combine(_root, "alpha");
        string rootB = Path.Combine(_root, "beta");
        long a1 = store.Save(Snap(rootA, 1, ("x", 10, "X"), ("y", 20, "Y")));
        long a2 = store.Save(Snap(rootA, 2, ("x", 15, "X"), ("z", 5, "Z")));
        long a3 = store.Save(Snap(rootA, 3, ("x", 15, "X"), ("z", 50, "Z"), ("w", 1, "W")));
        long b1 = store.Save(Snap(rootB, 1, ("q", 100, "Q")));
        long b2 = store.Save(Snap(rootB, 4, ("q", 120, "Q")));
        var c12 = store.CompareAndStore(a1, a2);
        store.BuildFolderSummary(c12.Id);
        var c23 = store.CompareAndStore(a2, a3);
        store.BuildFolderSummary(c23.Id);
        var c13 = store.CompareAndStore(a1, a3);
        var cb = store.CompareAndStore(b1, b2);
        store.SaveShadowStorageMeasurement(new ShadowStorageMeasurement(0, Base, ShadowProbeStatus.Complete, null,
            [new ShadowStorageArea(@"\\?\Volume{a}\", @"\\?\Volume{a}\", "C:", "C:", 1, 2, 3)]));
        store.SetProtected(a1, true);
        return (store, [a1, a2, a3], [b1, b2], [c12.Id, c23.Id, c13.Id, cb.Id]);
    }

    private static void AssertHealthy(SqliteSnapshotRepository store)
    {
        Assert.Equal(["ok"], store.IntegrityCheck());
        Assert.Empty(store.ForeignKeyCheck());
    }

    [Fact]
    public void ManagerRowsShowRootCoverageProtectionAndDependents()
    {
        var (store, a, b, _) = Fixture();
        var rows = store.ListForManager().ToDictionary(row => row.Id);
        Assert.True(rows[a[0]].Protected);
        Assert.Equal(2, rows[a[0]].DependentComparisons);   // c12 and c13
        Assert.Equal(2, rows[a[2]].DependentComparisons);   // c23 and c13
        Assert.Equal(1, rows[b[0]].DependentComparisons);
        Assert.Equal(2, rows[a[0]].FileCount);
        Assert.Equal(0, rows[a[0]].ErrorCount);
        Assert.Equal(1, rows[a[1]].ErrorCount);
        AssertHealthy(store);
    }

    [Fact]
    public void RemovingASnapshotRemovesOnlyItsHistoryAndDependentReports()
    {
        var (store, a, b, comparisons) = Fixture();
        var known = store.LoadComparison(comparisons[3]);
        var plan = store.PlanSnapshotRemoval([a[1]]);
        Assert.Equal([a[1]], plan.SnapshotIds);
        Assert.Equal([comparisons[0], comparisons[1]], plan.DependentComparisonIds.Order());

        var report = store.ApplySnapshotRemoval(plan, CancellationToken.None);
        Assert.True(report.Committed);

        Assert.DoesNotContain(store.List(), snapshot => snapshot.Id == a[1]);
        Assert.Contains(store.List(), snapshot => snapshot.Id == a[0]);
        Assert.Throws<KeyNotFoundException>(() => store.LoadComparison(comparisons[0]));
        Assert.Equal(known.ChangeCount, store.LoadComparison(comparisons[3]).ChangeCount);
        Assert.Equal(comparisons[2], store.LoadComparison(comparisons[2]).Id); // a1 -> a3 does not depend on a2
        Assert.Single(store.ListShadowStorageMeasurements());
        Assert.Equal(0, CountRows("snapshot_files", "snapshot_id", a[1]));
        Assert.Equal(0, CountRows("snapshot_issues", "snapshot_id", a[1]));
        Assert.Equal(0, CountRows("comparison_folder_summaries", "comparison_id", comparisons[0]));
        Assert.Equal(0, CountRows("comparison_folder_summary_runs", "comparison_id", comparisons[1]));
        Assert.Equal(0, CountRows("comparison_changes", "comparison_id", comparisons[1]));
        AssertHealthy(store);
    }

    [Fact]
    public void ProtectedSnapshotsMustBeUnprotectedFirst()
    {
        var (store, a, _, _) = Fixture();
        var error = Assert.Throws<InvalidOperationException>(() => store.PlanSnapshotRemoval([a[0]]));
        Assert.Contains("protected", error.Message);
        store.SetProtected(a[0], false);
        Assert.Single(store.PlanSnapshotRemoval([a[0]]).SnapshotIds);
    }

    [Fact]
    public void CompetingEditsInvalidateAPlan()
    {
        var (store, a, _, _) = Fixture();
        var plan = store.PlanSnapshotRemoval([a[2]]);
        store.SetProtected(a[2], true);
        Assert.Throws<InvalidOperationException>(() => store.ApplySnapshotRemoval(plan, CancellationToken.None));
        Assert.Contains(store.List(), snapshot => snapshot.Id == a[2]);
        AssertHealthy(store);
    }

    [Fact]
    public void DuplicateMissingAndEmptySelectionsAreRejected()
    {
        var (store, a, _, _) = Fixture();
        Assert.Throws<ArgumentException>(() => store.PlanSnapshotRemoval([a[1], a[1]]));
        Assert.Throws<ArgumentException>(() => store.PlanSnapshotRemoval([]));
        Assert.Throws<KeyNotFoundException>(() => store.PlanSnapshotRemoval([999]));
        var empty = new SqliteSnapshotRepository(Path.Combine(_root, "empty.db"));
        Assert.Empty(empty.ListForManager());
        Assert.Empty(empty.PlanRetention(new RetentionPolicy(true, 1, 1), Base.AddYears(1)).SnapshotIds);
        AssertHealthy(empty);
    }

    [Fact]
    public void CancellationAndFaultsRollBackTheWholeRemoval()
    {
        var (store, a, _, comparisons) = Fixture();
        var plan = store.PlanSnapshotRemoval([a[1]]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.ApplySnapshotRemoval(plan, cancelled.Token));
        Assert.Contains(store.List(), snapshot => snapshot.Id == a[1]);
        Assert.Equal(store.LoadComparison(comparisons[0]).Id, comparisons[0]);

        // A busy writer in another connection makes the removal fail without partial changes.
        using (var other = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            other.Open();
            using var hold = other.BeginTransaction(System.Data.IsolationLevel.Serializable);
            using (var write = other.CreateCommand())
            {
                write.Transaction = hold;
                write.CommandText = "UPDATE snapshots SET root_path=root_path WHERE id=-1;";
                write.ExecuteNonQuery();
            }
            store.BusyTimeoutSeconds = 1;
            Assert.ThrowsAny<SqliteException>(() => store.ApplySnapshotRemoval(store.PlanSnapshotRemoval([a[1]]), CancellationToken.None));
        }
        store.BusyTimeoutSeconds = 30;
        Assert.Contains(store.List(), snapshot => snapshot.Id == a[1]);
        AssertHealthy(store);
    }

    [Fact]
    public void RetentionKeepsTheNewestPerRootAndProtectedBaselines()
    {
        var (store, a, b, _) = Fixture();
        Assert.False(store.ReadRetentionPolicy().Enabled); // existing profiles start with automatic deletion off

        // Day 3 is the newest A snapshot. With a cutoff at day 2, only strictly older snapshots qualify.
        var now = Base.AddDays(2 + 30);
        var preview = store.PlanRetention(new RetentionPolicy(true, 30, 1), now);
        Assert.Equal([b[0]], preview.SnapshotIds);
        Assert.DoesNotContain(a[0], preview.SnapshotIds); // protected
        Assert.DoesNotContain(a[1], preview.SnapshotIds); // cutoff equality keeps it
        Assert.DoesNotContain(a[2], preview.SnapshotIds); // newest per root
        Assert.DoesNotContain(b[1], preview.SnapshotIds);

        // The conservative default keeps the newest two per root and every protected baseline.
        var conservative = store.PlanRetention(RetentionPolicy.ConservativeDefault with { Enabled = true, MaxAgeDays = 1 }, Base.AddYears(1));
        Assert.Empty(conservative.SnapshotIds);

        // Disabled retention never deletes, even after a save.
        Assert.Null(store.ApplyRetentionAfterSave(Base.AddYears(1)));
        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        var report = store.ApplyRetentionAfterSave(Base.AddYears(1));
        Assert.NotNull(report);
        Assert.True(report.Committed);
        var remaining = store.List().Select(snapshot => snapshot.Id).ToHashSet();
        Assert.Equal(new HashSet<long> { a[0], a[2], b[1] }, remaining);
        store.SaveRetentionPolicy(store.ReadRetentionPolicy() with { Enabled = false });
        Assert.False(store.ReadRetentionPolicy().Enabled);
        AssertHealthy(store);
    }

    [Fact]
    public void MigrationIsAdditiveAndIdempotent()
    {
        var (store, a, b, comparisons) = Fixture();
        var before = store.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray();
        SqliteConnection.ClearAllPools();
        var again = new SqliteSnapshotRepository(Database);
        var twice = new SqliteSnapshotRepository(Database);
        Assert.Equal(before, twice.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray());
        Assert.True(twice.ListForManager().Single(row => row.Id == a[0]).Protected);
        Assert.Equal(comparisons.Length, twice.ListComparisonsForManager().Count);
        AssertHealthy(again);
    }

    [Fact]
    public void LegacyDatabaseWithoutMaintenanceTablesUpgrades()
    {
        string legacy = Path.Combine(_root, "legacy.db");
        using (var connection = new SqliteConnection($"Data Source={legacy};Pooling=False"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE snapshots (id INTEGER PRIMARY KEY AUTOINCREMENT, root_path TEXT NOT NULL, volume_root TEXT NOT NULL,
                    started_utc TEXT NOT NULL, finished_utc TEXT NOT NULL, volume_capacity_bytes INTEGER NULL,
                    free_bytes_before INTEGER NULL, free_bytes_after INTEGER NULL);
                CREATE TABLE snapshot_files (snapshot_id INTEGER NOT NULL, path TEXT NOT NULL, logical_bytes INTEGER NOT NULL,
                    allocated_bytes INTEGER NULL, file_identity TEXT NULL, hardlink_count INTEGER NULL, last_write_utc TEXT NOT NULL,
                    PRIMARY KEY (snapshot_id, path));
                CREATE TABLE snapshot_issues (issue_id INTEGER PRIMARY KEY AUTOINCREMENT, snapshot_id INTEGER NOT NULL,
                    path TEXT NOT NULL, code TEXT NOT NULL, detail TEXT NOT NULL, severity INTEGER NOT NULL);
                INSERT INTO snapshots VALUES (1, 'C:\legacy', 'C:\', '2025-01-01T00:00:00.0000000+00:00', '2025-01-01T00:01:00.0000000+00:00', 100, 50, 49);
                INSERT INTO snapshot_files VALUES (1, 'C:\legacy\a', 5, 8, 'A', 1, '2025-01-01T00:00:00.0000000+00:00');
                """;
            create.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var store = new SqliteSnapshotRepository(legacy);
        new SqliteSnapshotRepository(legacy);
        var row = Assert.Single(store.ListForManager());
        Assert.False(row.Protected);
        var plan = store.PlanSnapshotRemoval([1]);
        store.ApplySnapshotRemoval(plan, CancellationToken.None);
        Assert.Empty(store.List());
        Assert.Equal(0, CountRows("snapshot_files", "snapshot_id", 1, legacy));
        AssertHealthy(store);
    }

    [Fact]
    public void ComparisonCachesCanBeClearedAndRegeneratedFromUnchangedSnapshots()
    {
        var (store, a, _, comparisons) = Fixture();
        var original = store.LoadComparison(comparisons[1]);
        var originalPage = store.ReadComparisonPage(comparisons[1], 0, 100).Changes.Select(change => (change.Kind, change.PrimaryPath)).ToArray();
        int snapshotsBefore = store.List().Count;

        var plan = store.PlanComparisonCachePrune(null, [comparisons[1]]);
        Assert.Equal([comparisons[1]], plan.ComparisonIds);
        store.ApplyComparisonCachePrune(plan, CancellationToken.None);
        Assert.Throws<KeyNotFoundException>(() => store.LoadComparison(comparisons[1]));
        Assert.Equal(snapshotsBefore, store.List().Count);

        var regenerated = store.CompareAndStore(a[1], a[2]);
        Assert.Equal(original.ChangeCount, regenerated.ChangeCount);
        Assert.Equal(original.KnownAllocatedDeltaBytes, regenerated.KnownAllocatedDeltaBytes);
        Assert.Equal(originalPage, store.ReadComparisonPage(regenerated.Id, 0, 100).Changes.Select(change => (change.Kind, change.PrimaryPath)).ToArray());

        var byAge = store.PlanComparisonCachePrune(DateTimeOffset.UtcNow.AddDays(1), null);
        Assert.Contains(comparisons[0], byAge.ComparisonIds);
        AssertHealthy(store);
    }

    [Fact]
    public void StorageReportSeparatesFileSizeFromReusablePages()
    {
        var (store, a, _, _) = Fixture();
        var before = store.MeasureStorage();
        Assert.True(before.DatabaseBytes > 0);
        store.SetProtected(a[0], false);
        store.ApplySnapshotRemoval(store.PlanSnapshotRemoval([a[0], a[1]]), CancellationToken.None);
        var after = store.MeasureStorage();
        Assert.True(after.ReusableBytes >= 0);
        Assert.Equal(after.PageSize * after.FreePages, after.ReusableBytes);
    }

    [Fact]
    public void CompactionBacksUpVerifiesAndReportsPhysicalSizes()
    {
        var (store, a, b, _) = Fixture();
        store.SetProtected(a[0], false);
        store.ApplySnapshotRemoval(store.PlanSnapshotRemoval([a[0], a[1]]), CancellationToken.None);
        var expected = store.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray();
        string backups = Path.Combine(_root, "backups");

        var report = store.Compact(backups, _ => long.MaxValue, CancellationToken.None);
        Assert.True(report.Completed, report.Message);
        Assert.NotNull(report.BackupPath);
        Assert.True(File.Exists(report.BackupPath));
        Assert.True(report.After.DatabaseBytes <= report.Before.DatabaseBytes);
        Assert.Equal(expected, store.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray());
        AssertHealthy(store);

        // The verified backup reopens with the same history.
        SqliteConnection.ClearAllPools();
        var restored = new SqliteSnapshotRepository(report.BackupPath!);
        Assert.Equal(expected, restored.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray());
        AssertHealthy(restored);
    }

    [Fact]
    public void CompactionRefusesWithoutConservativeFreeSpaceOrWhileBusy()
    {
        var (store, _, _, _) = Fixture();
        var sizes = store.MeasureStorage();
        string backups = Path.Combine(_root, "backups");
        var lowSpace = store.Compact(backups, _ => 1024, CancellationToken.None);
        Assert.False(lowSpace.Completed);
        Assert.Contains("free space", lowSpace.Message);
        Assert.False(Directory.Exists(backups) && Directory.EnumerateFiles(backups).Any());

        using var reader = new SqliteConnection($"Data Source={Database};Pooling=False");
        reader.Open();
        using var transaction = reader.BeginTransaction();
        using (var read = reader.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT count(*) FROM snapshots;";
            read.ExecuteScalar();
        }
        store.BusyTimeoutSeconds = 1;
        var busy = store.Compact(backups, _ => long.MaxValue, CancellationToken.None);
        Assert.False(busy.Completed);
        Assert.Equal(sizes.PageCount, store.MeasureStorage().PageCount);
    }

    private long CountRows(string table, string column, long id, string? database = null)
    {
        using var connection = new SqliteConnection($"Data Source={database ?? Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table} WHERE {column}=$id;";
        command.Parameters.AddWithValue("$id", id);
        try { return (long)command.ExecuteScalar()!; }
        catch (SqliteException) { return 0; }
    }
}
