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

    /// <summary>
    /// v0.2.1 task 1: a matching name never establishes ownership. Old files that look exactly like
    /// generated backups, share the prefix or belong to another database survive repeated compaction.
    /// </summary>
    [Fact]
    public void CompactionPreservesUntrackedBackups()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        Directory.CreateDirectory(backups);
        string[] names =
        [
            "maintenance-backup-20200101-000000-0123456789abcdef0123456789abcdef.db", // the precise generated format
            "maintenance-backup-20200102-000000-fedcba9876543210fedcba9876543210.db",
            "maintenance-backup-manual copy.db",                                      // same prefix
            "other-backup-20200101-000000-00112233445566778899aabbccddeeff.db",       // another database
        ];
        var hashes = new Dictionary<string, string>();
        for (int i = 0; i < names.Length; i++)
        {
            string path = Path.Combine(backups, names[i]);
            File.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes($"user data {i}"));
            File.SetCreationTimeUtc(path, new DateTime(2020, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc));
            hashes[path] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        }

        for (int run = 0; run < 3; run++)
            Assert.True(store.Compact(backups, _ => long.MaxValue, CancellationToken.None).Completed);

        foreach (var (path, hash) in hashes)
        {
            Assert.True(File.Exists(path), $"{Path.GetFileName(path)} was deleted");
            Assert.Equal(hash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        }
        AssertHealthy(store);
    }

    private static long[] Ids(SqliteSnapshotRepository store) => store.List().Select(snapshot => snapshot.Id).Order().ToArray();

    /// <summary>
    /// v0.2.1 task 5: another connection disables retention after automatic retention planned. The
    /// disable commits first, so nothing may be removed under the old authorization.
    /// </summary>
    [Fact]
    public void DisableBetweenPlanAndApplyPreservesHistory()
    {
        var (store, a, b, comparisons) = Fixture();
        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        long justSaved = store.Save(Snap(Path.Combine(_root, "alpha"), 400, ("x", 15, "X")));
        var before = Ids(store);
        var reports = store.ListComparisonsForManager().Select(row => row.Id).Order().ToArray();
        Assert.NotEmpty(store.PlanRetention(store.ReadRetentionPolicy(), Base.AddYears(2)).SnapshotIds); // retention would remove history

        var other = new SqliteSnapshotRepository(Database); // a second connection, as another window would use
        store.AfterRetentionPlanned = () => other.SaveRetentionPolicy(other.ReadRetentionPolicy() with { Enabled = false });
        var report = store.ApplyRetentionAfterSave(Base.AddYears(2));

        Assert.False(report?.Committed ?? false, report?.Message);
        Assert.Equal(before, Ids(store));
        Assert.Contains(justSaved, Ids(store));
        Assert.Equal(reports, store.ListComparisonsForManager().Select(row => row.Id).Order().ToArray());
        Assert.False(store.ReadRetentionPolicy().Enabled);
        AssertHealthy(store);
    }

    private static long[] ReportIds(SqliteSnapshotRepository store) => store.ListComparisonsForManager().Select(row => row.Id).Order().ToArray();

    public static TheoryData<string> CompetingChanges => new()
    {
        "max-age", "minimum", "disable-reenable-identical", "protect", "competing-removal", "new-comparison", "new-snapshot",
    };

    /// <summary>
    /// v0.2.1 task 5: any change committed by another connection between planning and removal makes
    /// automatic retention skip the cycle. Survivors, dependent reports and database health are checked.
    /// </summary>
    [Theory]
    [MemberData(nameof(CompetingChanges))]
    public void RetentionSkipsWhenAuthorizationOrHistoryChangesAfterPlanning(string change)
    {
        var (store, a, b, comparisons) = Fixture();
        if (change == "new-comparison") // a1-a2 is cached in the fixture; clear it so the competing writer adds it anew
            store.ApplyComparisonCachePrune(store.PlanComparisonCachePrune(null, [comparisons[0]]), CancellationToken.None);
        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        var planned = store.PlanRetention(store.ReadRetentionPolicy(), Base.AddYears(2)).SnapshotIds;
        Assert.Equal([a[1], b[0]], planned); // a1 is protected, a3 and b2 are the newest per root
        var other = new SqliteSnapshotRepository(Database);
        var expectedSnapshots = Ids(store).ToList();
        var expectedReports = ReportIds(store).ToList();
        store.AfterRetentionPlanned = () =>
        {
            switch (change)
            {
                case "max-age": other.SaveRetentionPolicy(new RetentionPolicy(true, 1000, 1)); break;
                case "minimum": other.SaveRetentionPolicy(new RetentionPolicy(true, 1, 2)); break;
                case "disable-reenable-identical":
                    other.SaveRetentionPolicy(new RetentionPolicy(false, 1, 1));
                    other.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
                    break;
                case "protect": other.SetProtected(b[0], true); break;
                case "competing-removal":
                    var removal = other.PlanSnapshotRemoval([b[0]]);
                    other.ApplySnapshotRemoval(removal, CancellationToken.None);
                    expectedSnapshots.Remove(b[0]);
                    expectedReports.RemoveAll(id => removal.DependentComparisonIds.Contains(id));
                    break;
                case "new-comparison":
                    expectedReports.Add(other.CompareAndStore(a[0], a[1]).Id); // depends on the planned candidate a2
                    break;
                case "new-snapshot":
                    expectedSnapshots.Add(other.Save(Snap(Path.Combine(_root, "beta"), 5, ("q", 130, "Q"))));
                    break;
            }
        };
        var report = store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.NotNull(report);
        Assert.False(report.Committed, report.Message);
        Assert.Contains("removed nothing", report.Message);
        Assert.Equal(expectedSnapshots.Order(), Ids(store));
        Assert.Equal(expectedReports.Order(), ReportIds(store));
        Assert.Equal(2, CountRows("snapshot_files", "snapshot_id", a[1])); // the planned candidate kept its rows
        AssertHealthy(store);
    }

    [Fact]
    public void RetentionWaitsOutABusyWriterAndRollsBackOnCancellation()
    {
        var (store, a, b, _) = Fixture();
        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        var before = Ids(store);
        var reports = ReportIds(store);

        // Another connection holds the write lock: nothing is removed and the cycle is skipped.
        using (var writer = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            writer.Open();
            store.BusyTimeoutSeconds = 1;
            SqliteTransaction? held = null;
            store.AfterRetentionPlanned = () => held = writer.BeginTransaction(deferred: false);
            var busy = store.ApplyRetentionAfterSave(Base.AddYears(2));
            Assert.False(busy!.Committed);
            Assert.Contains("busy", busy.Message);
            held!.Rollback();
        }
        Assert.Equal(before, Ids(store));

        // Cancellation before commit rolls every maintenance change back.
        store.BusyTimeoutSeconds = 30;
        using var cancel = new CancellationTokenSource();
        store.AfterRetentionPlanned = cancel.Cancel;
        Assert.Throws<OperationCanceledException>(() => store.ApplyRetentionAfterSave(Base.AddYears(2), cancel.Token));
        Assert.Equal(before, Ids(store));
        Assert.Equal(reports, ReportIds(store));
        AssertHealthy(store);

        // Unchanged authorization and history: exactly the reviewed set is removed and the commit is recorded.
        store.AfterRetentionPlanned = null;
        var applied = store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.True(applied!.Committed, applied.Message);
        Assert.Equal(before.Except([a[1], b[0]]).Order(), Ids(store));
        Assert.Equal(0, CountRows("snapshot_files", "snapshot_id", a[1]));
        var saved = store.SaveRetentionPolicy(new RetentionPolicy(false, 1, 1));
        Assert.NotNull(saved.LastAutomaticRemovalUtc); // a later disable reports the earlier commit, without undoing it
        AssertHealthy(store);
    }

    [Fact]
    public void EverySaveIncrementsTheRetentionRevisionAndCorruptSettingsDisable()
    {
        var (store, _, _, _) = Fixture();
        long first = store.SaveRetentionPolicy(new RetentionPolicy(true, 30, 2)).Revision;
        long second = store.SaveRetentionPolicy(new RetentionPolicy(true, 30, 2)).Revision;
        Assert.Equal(first + 1, second);
        Assert.Equal(second, store.ReadRetentionAuthorization().Revision);
        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE maintenance_settings SET value='x' WHERE key='retention.revision';";
            command.ExecuteNonQuery();
        }
        Assert.False(store.ReadRetentionAuthorization().Policy.Enabled);
        Assert.Null(store.ApplyRetentionAfterSave(Base.AddYears(2)));
    }

    public static TheoryData<int, int, string> IncompleteRetentionMutations => new()
    {
        { 30, 10, "DELETE FROM maintenance_settings WHERE key='retention.minimumPerRoot';" },
        { 3650, 1, "UPDATE maintenance_settings SET value='bad' WHERE key='retention.maxAgeDays';" },
    };

    /// <summary>
    /// v0.2.2 task 1: incomplete or malformed retention settings must never fall back to defaults
    /// while keeping the enabled flag active. Both five-snapshot fixtures must keep every snapshot,
    /// report, file row, issue, folder summary and shadow measurement intact.
    /// </summary>
    [Theory]
    [MemberData(nameof(IncompleteRetentionMutations))]
    public void IncompleteOrMalformedRetentionPolicyPreservesAllHistory(int maxAgeDays, int minimumPerRoot, string mutationSql)
    {
        var (store, a, _, _) = Fixture();
        store.SetProtected(a[0], false); // test-only: expose all five candidates across both roots
        store.SaveRetentionPolicy(new RetentionPolicy(true, maxAgeDays, minimumPerRoot));
        Assert.Empty(store.PlanRetention(store.ReadRetentionPolicy(), Base.AddYears(2)).SnapshotIds);

        var expectedSnapshots = Ids(store);
        var expectedReports = ReportIds(store);
        long expectedFiles = CountAllRows("snapshot_files");
        long expectedIssues = CountAllRows("snapshot_issues");
        long expectedSummaries = CountAllRows("comparison_folder_summaries");
        long expectedSummaryRuns = CountAllRows("comparison_folder_summary_runs");
        var expectedShadows = store.ListShadowStorageMeasurements().Select(m => m.Id).Order().ToArray();

        using (var other = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            other.Open();
            using var command = other.CreateCommand();
            command.CommandText = mutationSql;
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var report = store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.False(report?.Committed ?? false, report?.Message);
        Assert.Equal(RetentionAuthorizationState.Invalid, store.ReadRetentionAuthorization().State);
        Assert.False(store.ReadRetentionAuthorization().IsAuthorized);
        Assert.NotNull(store.ReadRetentionAuthorization().Reason);
        Assert.Null(ReadMaintenanceSetting("retention.lastAppliedUtc"));
        Assert.Equal(5, Ids(store).Length);
        Assert.Equal(expectedSnapshots, Ids(store));
        Assert.Equal(expectedReports, ReportIds(store));
        Assert.Equal(expectedFiles, CountAllRows("snapshot_files"));
        Assert.Equal(expectedIssues, CountAllRows("snapshot_issues"));
        Assert.Equal(expectedSummaries, CountAllRows("comparison_folder_summaries"));
        Assert.Equal(expectedSummaryRuns, CountAllRows("comparison_folder_summary_runs"));
        Assert.Equal(expectedShadows, store.ListShadowStorageMeasurements().Select(m => m.Id).Order().ToArray());
        AssertHealthy(store);
    }

    public static TheoryData<string, string> InvalidRetentionFieldMutations => new()
    {
        { "missing-enabled", "DELETE FROM maintenance_settings WHERE key='retention.enabled';" },
        { "missing-max-age", "DELETE FROM maintenance_settings WHERE key='retention.maxAgeDays';" },
        { "missing-minimum", "DELETE FROM maintenance_settings WHERE key='retention.minimumPerRoot';" },
        { "missing-revision", "DELETE FROM maintenance_settings WHERE key='retention.revision';" },
        { "empty-enabled", "UPDATE maintenance_settings SET value='' WHERE key='retention.enabled';" },
        { "word-enabled", "UPDATE maintenance_settings SET value='true' WHERE key='retention.enabled';" },
        { "out-of-range-enabled", "UPDATE maintenance_settings SET value='2' WHERE key='retention.enabled';" },
        { "empty-max-age", "UPDATE maintenance_settings SET value='' WHERE key='retention.maxAgeDays';" },
        { "bad-max-age", "UPDATE maintenance_settings SET value='abc' WHERE key='retention.maxAgeDays';" },
        { "zero-max-age", "UPDATE maintenance_settings SET value='0' WHERE key='retention.maxAgeDays';" },
        { "negative-max-age", "UPDATE maintenance_settings SET value='-5' WHERE key='retention.maxAgeDays';" },
        { "too-large-max-age", "UPDATE maintenance_settings SET value='36501' WHERE key='retention.maxAgeDays';" },
        { "overflow-max-age", "UPDATE maintenance_settings SET value='99999999999999999999' WHERE key='retention.maxAgeDays';" },
        { "leading-zero-max-age", "UPDATE maintenance_settings SET value='030' WHERE key='retention.maxAgeDays';" },
        { "empty-minimum", "UPDATE maintenance_settings SET value='' WHERE key='retention.minimumPerRoot';" },
        { "bad-minimum", "UPDATE maintenance_settings SET value='two' WHERE key='retention.minimumPerRoot';" },
        { "zero-minimum", "UPDATE maintenance_settings SET value='0' WHERE key='retention.minimumPerRoot';" },
        { "negative-minimum", "UPDATE maintenance_settings SET value='-1' WHERE key='retention.minimumPerRoot';" },
        { "too-large-minimum", "UPDATE maintenance_settings SET value='1001' WHERE key='retention.minimumPerRoot';" },
        { "overflow-minimum", "UPDATE maintenance_settings SET value='99999999999999999999' WHERE key='retention.minimumPerRoot';" },
        { "empty-revision", "UPDATE maintenance_settings SET value='' WHERE key='retention.revision';" },
        { "bad-revision", "UPDATE maintenance_settings SET value='rev' WHERE key='retention.revision';" },
        { "zero-revision", "UPDATE maintenance_settings SET value='0' WHERE key='retention.revision';" },
        { "negative-revision", "UPDATE maintenance_settings SET value='-2' WHERE key='retention.revision';" },
        { "overflow-revision", "UPDATE maintenance_settings SET value='9223372036854775808' WHERE key='retention.revision';" },
        { "empty-token", "UPDATE maintenance_settings SET value='' WHERE key='retention.token';" },
        { "bad-token", "UPDATE maintenance_settings SET value='not-a-hex-token!' WHERE key='retention.token';" },
        { "missing-token", "DELETE FROM maintenance_settings WHERE key='retention.token';" },
        { "one-char-token", "UPDATE maintenance_settings SET value='a' WHERE key='retention.token';" },
        { "31-char-token", "UPDATE maintenance_settings SET value='0123456789abcdef0123456789abcde' WHERE key='retention.token';" },
        { "33-char-token", "UPDATE maintenance_settings SET value='0123456789abcdef0123456789abcdef0' WHERE key='retention.token';" },
        { "non-hex-32-token", "UPDATE maintenance_settings SET value='zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz' WHERE key='retention.token';" },
        { "missing-revision-floor", "DELETE FROM maintenance_settings WHERE key='retention.revisionFloor';" },
        { "bad-revision-floor", "UPDATE maintenance_settings SET value='bad' WHERE key='retention.revisionFloor';" },
        { "inconsistent-revision-floor", "UPDATE maintenance_settings SET value='1' WHERE key='retention.revisionFloor'; UPDATE maintenance_settings SET value='5' WHERE key='retention.revision';" },
        { "higher-revision-floor", "UPDATE maintenance_settings SET value='1' WHERE key='retention.revision'; UPDATE maintenance_settings SET value='2' WHERE key='retention.revisionFloor';" },
        { "empty-format-version", "UPDATE maintenance_settings SET value='' WHERE key='retention.formatVersion';" },
        { "unknown-format-version", "UPDATE maintenance_settings SET value='99' WHERE key='retention.formatVersion';" },
        { "legacy-number-format-version", "UPDATE maintenance_settings SET value='1' WHERE key='retention.formatVersion';" },
        { "bad-format-version", "UPDATE maintenance_settings SET value='v2' WHERE key='retention.formatVersion';" },
        { "missing-token-and-floor-keeps-v2", "DELETE FROM maintenance_settings WHERE key IN ('retention.token', 'retention.revisionFloor');" },
        { "missing-version-and-token-keeps-floor", "DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'retention.token');" },
        { "delete-all-modern-markers", "DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'retention.token', 'retention.revisionFloor');" },
        { "unknown-retention-key", "INSERT INTO maintenance_settings (key, value) VALUES ('retention.futureFlag', '1');" },
    };

    [Theory]
    [MemberData(nameof(InvalidRetentionFieldMutations))]
    public void EveryInvalidOrMissingRetentionFieldPausesWithoutDeleting(string label, string mutationSql)
    {
        var (store, a, _, _) = Fixture();
        // Save an aggressive policy that would remove a[1] and b[0] if intact, while keeping protected a[0].
        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.NotEmpty(store.PlanRetention(store.ReadRetentionPolicy(), Base.AddYears(2)).SnapshotIds);

        var expectedSnapshots = Ids(store);
        var expectedReports = ReportIds(store);
        long expectedFiles = CountAllRows("snapshot_files");
        long expectedIssues = CountAllRows("snapshot_issues");

        ExecuteRawSql(mutationSql);

        var auth = store.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Invalid, auth.State);
        Assert.False(auth.IsAuthorized, label);
        Assert.False(auth.Policy.Enabled, label);
        Assert.False(string.IsNullOrWhiteSpace(auth.Reason), label);

        // Neither automatic retention nor a fresh snapshot save may remove history while paused.
        long newlySaved = store.Save(Snap(Path.Combine(_root, "alpha"), 10, ("n", 4, "N")));
        Assert.Null(store.ApplyRetentionAfterSave(Base.AddYears(2)));
        Assert.Null(ReadMaintenanceSetting("retention.lastAppliedUtc"));
        Assert.Equal(expectedSnapshots.Append(newlySaved).Order(), Ids(store));
        Assert.Equal(expectedReports, ReportIds(store));
        Assert.Equal(expectedFiles + 1, CountAllRows("snapshot_files"));
        Assert.Equal(expectedIssues + 1, CountAllRows("snapshot_issues")); // day 10 is even -> 1 issue

        // Manual snapshot management stays available while automatic retention is paused.
        var manualPlan = store.PlanSnapshotRemoval([newlySaved]);
        Assert.True(store.ApplySnapshotRemoval(manualPlan, CancellationToken.None).Committed);
        Assert.Equal(expectedSnapshots, Ids(store));
        Assert.True(store.ListForManager().Single(row => row.Id == a[0]).Protected);
        AssertHealthy(store);
    }

    public static TheoryData<string, string> PostPlanDamageMutations => new()
    {
        { "delete-minimum", "DELETE FROM maintenance_settings WHERE key='retention.minimumPerRoot';" },
        { "corrupt-max-age", "UPDATE maintenance_settings SET value='bad' WHERE key='retention.maxAgeDays';" },
        { "corrupt-enabled", "UPDATE maintenance_settings SET value='true' WHERE key='retention.enabled';" },
        { "corrupt-revision", "UPDATE maintenance_settings SET value='9223372036854775808' WHERE key='retention.revision';" },
        { "delete-revision", "DELETE FROM maintenance_settings WHERE key='retention.revision';" },
        { "delete-token", "DELETE FROM maintenance_settings WHERE key='retention.token';" },
        { "empty-token", "UPDATE maintenance_settings SET value='' WHERE key='retention.token';" },
        { "non-hex-token", "UPDATE maintenance_settings SET value='zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz' WHERE key='retention.token';" },
        { "one-char-token", "UPDATE maintenance_settings SET value='a' WHERE key='retention.token';" },
        { "31-char-token", "UPDATE maintenance_settings SET value='0123456789abcdef0123456789abcde' WHERE key='retention.token';" },
        { "33-char-token", "UPDATE maintenance_settings SET value='0123456789abcdef0123456789abcdef0' WHERE key='retention.token';" },
        { "delete-revision-floor", "DELETE FROM maintenance_settings WHERE key='retention.revisionFloor';" },
        { "corrupt-format-version", "UPDATE maintenance_settings SET value='99' WHERE key='retention.formatVersion';" },
        { "delete-token-and-floor", "DELETE FROM maintenance_settings WHERE key IN ('retention.token', 'retention.revisionFloor');" },
        { "delete-all-modern-markers", "DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'retention.token', 'retention.revisionFloor');" },
        { "higher-revision-floor", "UPDATE maintenance_settings SET value='2' WHERE key='retention.revisionFloor';" },
    };

    [Theory]
    [MemberData(nameof(PostPlanDamageMutations))]
    public void DamageAfterPlanningStopsRemovalUnderWriteLock(string label, string mutationSql)
    {
        var (store, a, b, _) = Fixture();
        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.Equal([a[1], b[0]], store.PlanRetention(store.ReadRetentionPolicy(), Base.AddYears(2)).SnapshotIds);

        var expectedSnapshots = Ids(store);
        var expectedReports = ReportIds(store);
        long expectedFiles = CountAllRows("snapshot_files");
        long expectedIssues = CountAllRows("snapshot_issues");

        store.AfterRetentionPlanned = () => ExecuteRawSql(mutationSql);
        var report = store.ApplyRetentionAfterSave(Base.AddYears(2));

        Assert.NotNull(report);
        Assert.False(report.Committed, $"{label}: {report.Message}");
        Assert.Contains("invalid", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(ReadMaintenanceSetting("retention.lastAppliedUtc"));
        Assert.Equal(expectedSnapshots, Ids(store));
        Assert.Equal(expectedReports, ReportIds(store));
        Assert.Equal(expectedFiles, CountAllRows("snapshot_files"));
        Assert.Equal(expectedIssues, CountAllRows("snapshot_issues"));
        AssertHealthy(store);
    }

    [Fact]
    public void TypedStatesLegacyReviewExplicitRecoveryAndRevisionOverflowPreventRevival()
    {
        var (store, a, b, _) = Fixture();

        // 1. Clean database is Unconfigured (off), never authorized.
        var unconfigured = store.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Unconfigured, unconfigured.State);
        Assert.False(unconfigured.IsAuthorized);
        Assert.False(unconfigured.Policy.Enabled);
        Assert.Equal(0, unconfigured.Revision);
        Assert.Null(store.ApplyRetentionAfterSave(Base.AddYears(2)));

        // 2. Legacy policy without retention.revision is paused (Invalid), preserves legacy values for review, and removes nothing.
        ExecuteRawSql("""
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.enabled', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.maxAgeDays', '45');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.minimumPerRoot', '3');
            """);
        var legacy = store.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Invalid, legacy.State);
        Assert.False(legacy.IsAuthorized);
        Assert.False(legacy.Policy.Enabled);
        Assert.Equal(45, legacy.Policy.MaxAgeDays);
        Assert.Equal(3, legacy.Policy.MinimumPerRoot);
        Assert.Contains("revision", legacy.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Null(store.ApplyRetentionAfterSave(Base.AddYears(2)));
        Assert.Equal(5, Ids(store).Length);

        // 3. Explicit save of disabled policy transitions cleanly to Disabled without requiring retention.lastAppliedUtc.
        var disabledSave = store.SaveRetentionPolicy(new RetentionPolicy(false, 45, 3));
        Assert.True(disabledSave.Revision >= 1);
        Assert.Null(disabledSave.LastAutomaticRemovalUtc);
        var disabled = store.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Disabled, disabled.State);
        Assert.False(disabled.IsAuthorized);
        Assert.False(disabled.Policy.Enabled);
        Assert.Null(store.ApplyRetentionAfterSave(Base.AddYears(2)));

        // 4. Corruption + re-save with identical policy after planning must not revive an earlier authorization.
        var enabledSave = store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        var other = new SqliteSnapshotRepository(Database);
        store.AfterRetentionPlanned = () =>
        {
            ExecuteRawSql("UPDATE maintenance_settings SET value='bad' WHERE key IN ('retention.revision', 'retention.revisionFloor');");
            other.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        };
        var afterCorruptResave = store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.NotNull(afterCorruptResave);
        Assert.False(afterCorruptResave.Committed, afterCorruptResave.Message);
        Assert.Equal(5, Ids(store).Length);

        // 5. Revision overflow (long.MaxValue): saving produces a valid fresh revision and token without throwing or reviving earlier plans.
        ExecuteRawSql($"UPDATE maintenance_settings SET value='{long.MaxValue}' WHERE key IN ('retention.revision', 'retention.revisionFloor');");
        Assert.Equal(RetentionAuthorizationState.Enabled, store.ReadRetentionAuthorization().State);
        store.AfterRetentionPlanned = () =>
        {
            var wrapped = other.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
            Assert.Equal(1, wrapped.Revision);
        };
        var afterOverflowSave = store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.NotNull(afterOverflowSave);
        Assert.False(afterOverflowSave.Committed, afterOverflowSave.Message);
        Assert.Equal(5, Ids(store).Length);

        // 6. Positive control: valid recovered retention removes only eligible unprotected history across both roots,
        // preserving protected baseline a[0] and newest per root (a[2] and b[1]).
        store.AfterRetentionPlanned = null;
        var applied = store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.NotNull(applied);
        Assert.True(applied.Committed, applied.Message);
        Assert.Equal(new[] { a[0], a[2], b[1] }.Order(), Ids(store));
        Assert.NotNull(ReadMaintenanceSetting("retention.lastAppliedUtc"));
        AssertHealthy(store);
    }

    [Fact]
    public void ModernSavesWriteFormatVersion2ValidLegacyAndT01RecordsWorkAndTokensStayRedacted()
    {
        // 1. Valid legacy v0.2.1 record (4 keys, no formatVersion/token/revisionFloor) is preserved and authorizes valid retention.
        var (legacyStore, la, lb, _) = Fixture();
        ExecuteRawSql("""
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.enabled', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.maxAgeDays', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.minimumPerRoot', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.revision', '2');
            """);
        var legacyAuth = legacyStore.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Enabled, legacyAuth.State);
        Assert.True(legacyAuth.IsAuthorized);
        Assert.Equal(SqliteSnapshotRepository.LegacyRevisionRetentionFormatVersion, legacyAuth.FormatVersion);
        Assert.Null(legacyAuth.Token);
        var legacyApplied = legacyStore.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.True(legacyApplied!.Committed, legacyApplied.Message);
        Assert.Equal(new[] { la[0], la[2], lb[1] }.Order(), Ids(legacyStore));
        AssertHealthy(legacyStore);

        // Explicit save upgrades legacy record to explicit formatVersion=2 with 32-char hex token.
        legacyStore.SaveRetentionPolicy(new RetentionPolicy(true, 30, 2));
        Assert.Equal("2", ReadMaintenanceSetting("retention.formatVersion"));
        string? savedToken = ReadMaintenanceSetting("retention.token");
        Assert.NotNull(savedToken);
        Assert.Equal(32, savedToken.Length);
        Assert.True(SqliteSnapshotRepository.IsValidRetentionToken(savedToken));

        // Token values must not appear in RetentionAuthorization.ToString(), Reason, or skip messages.
        var modernAuth = legacyStore.ReadRetentionAuthorization();
        Assert.Equal(SqliteSnapshotRepository.CurrentRetentionFormatVersion, modernAuth.FormatVersion);
        Assert.DoesNotContain(savedToken, modernAuth.ToString(), StringComparison.OrdinalIgnoreCase);

        // 2. Existing unversioned T01 record (token + revisionFloor, no formatVersion) is recognized and valid.
        string t01Db = Path.Combine(_root, "t01-unversioned.db");
        var t01Store = new SqliteSnapshotRepository(t01Db);
        string rootA = Path.Combine(_root, "t01-a");
        long s1 = t01Store.Save(Snap(rootA, 1, ("a", 10, "A")));
        long s2 = t01Store.Save(Snap(rootA, 2, ("b", 20, "B")));
        t01Store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        string? t01Token = ReadMaintenanceSetting("retention.token", t01Db);
        Assert.NotNull(t01Token);
        ExecuteRawSql("DELETE FROM maintenance_settings WHERE key='retention.formatVersion';", t01Db);
        var unversionedAuth = t01Store.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Enabled, unversionedAuth.State);
        Assert.True(unversionedAuth.IsAuthorized);
        Assert.Equal(SqliteSnapshotRepository.CurrentRetentionFormatVersion, unversionedAuth.FormatVersion);

        // Damaging an unversioned T01 record by deleting its token pauses it instead of downgrading to legacy.
        ExecuteRawSql("DELETE FROM maintenance_settings WHERE key='retention.token';", t01Db);
        var damagedUnversioned = t01Store.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Invalid, damagedUnversioned.State);
        Assert.False(damagedUnversioned.IsAuthorized);
        Assert.DoesNotContain(t01Token, damagedUnversioned.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Null(t01Store.ApplyRetentionAfterSave(Base.AddYears(2)));
        Assert.Equal(new[] { s1, s2 }, Ids(t01Store));

        // Explicit recovery cleans up unknown/damaged keys and restores valid formatVersion=2 authorization.
        ExecuteRawSql("INSERT INTO maintenance_settings (key, value) VALUES ('retention.unknownKey', 'x');", t01Db);
        t01Store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.Null(ReadMaintenanceSetting("retention.unknownKey", t01Db));
        Assert.Equal("2", ReadMaintenanceSetting("retention.formatVersion", t01Db));
        var recovered = t01Store.ApplyRetentionAfterSave(Base.AddYears(2));
        Assert.True(recovered!.Committed, recovered.Message);
        Assert.Equal([s2], Ids(t01Store));
        AssertHealthy(t01Store);
    }

    [Fact]
    public void RetentionPreviewCoordinatorRejectsStaleOutOfOrderRevertedAndCrossContextPreviews()
    {
        var coordinator = new RetentionPreviewCoordinator();
        coordinator.SetContext("db-a|v1");

        var safeDraft = new RetentionPolicy(true, 30, 10);
        var strictDraft = new RetentionPolicy(true, 1, 1);
        var disabledDraft = new RetentionPolicy(false, 1, 1);
        var emptyPlan = new SnapshotRemovalPlan([], [], [], 0, 0, "rev-empty");
        var deletePlan = new SnapshotRemovalPlan([1], [], [1], 2, 0, "rev-delete");

        // Disabling retention never requires a preview.
        Assert.True(coordinator.TryAuthorizeSave(disabledDraft, "db-a|v1", out var disablePolicy));
        Assert.Equal(disabledDraft, disablePolicy);

        // 1. Reviewer scenario: preview 30/10 starts, draft changes to 1/1, stale 30/10 finishes -> rejected.
        var reqSafe = coordinator.BeginPreview(safeDraft);
        coordinator.Invalidate(); // user edits to 1/1
        Assert.False(coordinator.TryComplete(reqSafe, emptyPlan, strictDraft));
        Assert.Null(coordinator.CompletedPreview);
        Assert.False(coordinator.TryAuthorizeSave(strictDraft, "db-a|v1", out _));

        // 2. Editing away and back to the original 30/10 values still invalidates the pending request.
        var reqReverted = coordinator.BeginPreview(safeDraft);
        coordinator.Invalidate(); // edited to 1/1
        coordinator.Invalidate(); // edited back to 30/10
        Assert.False(coordinator.TryComplete(reqReverted, emptyPlan, safeDraft));
        Assert.False(coordinator.TryAuthorizeSave(safeDraft, "db-a|v1", out _));

        // 3. Concurrent previews completing out of order: newer 1/1 finishes first, older 30/10 finishes later and is ignored.
        var olderReq = coordinator.BeginPreview(safeDraft);
        coordinator.Invalidate(); // user edits to 1/1
        var newerReq = coordinator.BeginPreview(strictDraft);
        Assert.True(coordinator.TryComplete(newerReq, deletePlan, strictDraft));
        Assert.False(coordinator.TryComplete(olderReq, emptyPlan, strictDraft)); // late completion ignored
        Assert.False(coordinator.TryFail(olderReq)); // late error ignored and does not clear newer valid preview
        Assert.Equal(deletePlan, coordinator.CompletedPreview!.Plan);
        Assert.True(coordinator.TryAuthorizeSave(strictDraft, "db-a|v1", out var authorizedStrict));
        Assert.Equal(strictDraft, authorizedStrict);
        // Revalidation before saving refuses a mismatched draft.
        Assert.False(coordinator.TryAuthorizeSave(safeDraft, "db-a|v1", out _));

        // 4. Current preview failure clears authorization.
        var failingReq = coordinator.BeginPreview(strictDraft);
        Assert.True(coordinator.TryFail(failingReq));
        Assert.Null(coordinator.CompletedPreview);
        Assert.False(coordinator.TryAuthorizeSave(strictDraft, "db-a|v1", out _));

        // 5. Refresh or repository switch invalidates both pending and completed previews.
        var preRefreshReq = coordinator.BeginPreview(strictDraft);
        coordinator.SetContext("db-a|v2");
        Assert.False(coordinator.TryComplete(preRefreshReq, deletePlan, strictDraft));
        var v2Req = coordinator.BeginPreview(strictDraft);
        Assert.True(coordinator.TryComplete(v2Req, deletePlan, strictDraft));
        Assert.False(coordinator.TryAuthorizeSave(strictDraft, "db-b|v1", out _));

        // 6. Preview taken while checkbox is unchecked cannot authorize saving an enabled policy.
        var uncheckedPreviewReq = coordinator.BeginPreview(disabledDraft);
        Assert.True(coordinator.TryComplete(uncheckedPreviewReq, deletePlan, disabledDraft));
        Assert.False(coordinator.TryAuthorizeSave(strictDraft, "db-a|v2", out _));
    }

    /// <summary>
    /// v0.2.2 T01 follow-up (P1): removing retention.formatVersion, retention.token and retention.revisionFloor
    /// together from a modern policy must never silently downgrade the database back to legacy authorization.
    /// </summary>
    [Fact]
    public void ModernPolicyCannotDowngradeWhenAllMarkersDisappear()
    {
        string dbPath = Path.Combine(_root, "downgrade-guard.db");
        string scanRoot = Path.Combine(_root, "downgrade-root");
        var store = new SqliteSnapshotRepository(dbPath);
        long oldId = store.Save(new DiskSnapshot(0, scanRoot, Path.GetPathRoot(scanRoot)!,
            Base.AddYears(-6), Base.AddYears(-6).AddMinutes(1), 1_000_000_000, 500_000_000, 500_000_000,
            [new FileRecord(Path.Combine(scanRoot, "a.bin"), 10, 10, "A", 1, Base.AddYears(-6))], []));
        long recentId = store.Save(new DiskSnapshot(0, scanRoot, Path.GetPathRoot(scanRoot)!,
            Base, Base.AddMinutes(1), 1_000_000_000, 499_000_000, 499_000_000,
            [new FileRecord(Path.Combine(scanRoot, "a.bin"), 10, 10, "A", 1, Base),
             new FileRecord(Path.Combine(scanRoot, "b.bin"), 20, 20, "B", 1, Base)], []));
        long comparisonId = store.CompareAndStore(oldId, recentId).Id;

        store.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));

        // Second connection removes all three modern metadata fields while leaving enabled, age, minimum and revision intact.
        ExecuteRawSql(
            "DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'retention.token', 'retention.revisionFloor');",
            dbPath);

        // Reopen the database before testing the next scan.
        SqliteConnection.ClearAllPools();
        var reopened = new SqliteSnapshotRepository(dbPath);

        var auth = reopened.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Invalid, auth.State);
        Assert.False(auth.IsAuthorized);
        Assert.False(auth.Policy.Enabled);
        Assert.False(string.IsNullOrWhiteSpace(auth.Reason));

        long thirdId = reopened.Save(new DiskSnapshot(0, scanRoot, Path.GetPathRoot(scanRoot)!,
            Base.AddMinutes(5), Base.AddMinutes(6), 1_000_000_000, 498_000_000, 498_000_000,
            [new FileRecord(Path.Combine(scanRoot, "c.bin"), 30, 30, "C", 1, Base.AddMinutes(5))], []));
        var report = reopened.ApplyRetentionAfterSave(Base.AddMinutes(6));
        Assert.Null(report);
        Assert.Equal(new[] { oldId, recentId, thirdId }, Ids(reopened));
        Assert.Equal(new[] { comparisonId }, ReportIds(reopened));
        Assert.Null(ReadMaintenanceSetting("retention.lastAppliedUtc", dbPath));
        AssertHealthy(reopened);

        // Explicit recovery via SaveRetentionPolicy restores valid v2 authorization with matching revision/floor.
        var recoveredSave = reopened.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.Equal("2", ReadMaintenanceSetting("database.minRetentionFormatVersion", dbPath));
        Assert.Equal("2", ReadMaintenanceSetting("retention.formatVersion", dbPath));
        Assert.Equal(recoveredSave.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ReadMaintenanceSetting("retention.revisionFloor", dbPath));
        var applied = reopened.ApplyRetentionAfterSave(Base.AddMinutes(6));
        Assert.True(applied!.Committed, applied.Message);
        Assert.Equal(new[] { recentId, thirdId }, Ids(reopened));
        AssertHealthy(reopened);
    }

    [Fact]
    public void DatabaseRetentionFormatFloorMigrationReopenInterruptedWritesAndRevisionFloorRecovery()
    {
        // 1. Pre-migration unversioned T01 database (token + revisionFloor, no formatVersion, no database floor)
        //    migrates atomically and idempotently without modifying policy rows, then blocks silent downgrade.
        string t01Path = Path.Combine(_root, "migrate-t01.db");
        string t01Root = Path.Combine(_root, "migrate-t01-root");
        var initialT01 = new SqliteSnapshotRepository(t01Path);
        long t1 = initialT01.Save(Snap(t01Root, 1, ("a", 10, "A")));
        long t2 = initialT01.Save(Snap(t01Root, 2, ("b", 20, "B")));
        initialT01.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        // Simulate pre-migration state: remove formatVersion and database floor, leaving unversioned T01 rows.
        ExecuteRawSql("DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'database.minRetentionFormatVersion');", t01Path);
        SqliteConnection.ClearAllPools();

        var migrated1 = new SqliteSnapshotRepository(t01Path);
        Assert.Equal("2", ReadMaintenanceSetting("database.minRetentionFormatVersion", t01Path));
        Assert.Null(ReadMaintenanceSetting("retention.formatVersion", t01Path)); // migration did not rewrite policy rows
        Assert.Equal(RetentionAuthorizationState.Enabled, migrated1.ReadRetentionAuthorization().State);

        // Repeated migration / reopen is idempotent.
        SqliteConnection.ClearAllPools();
        var migrated2 = new SqliteSnapshotRepository(t01Path);
        Assert.Equal("2", ReadMaintenanceSetting("database.minRetentionFormatVersion", t01Path));
        Assert.Equal(RetentionAuthorizationState.Enabled, migrated2.ReadRetentionAuthorization().State);

        // Removing all remaining modern markers after migration cannot downgrade the DB to legacy.
        ExecuteRawSql("DELETE FROM maintenance_settings WHERE key IN ('retention.token', 'retention.revisionFloor');", t01Path);
        SqliteConnection.ClearAllPools();
        var afterWipe = new SqliteSnapshotRepository(t01Path);
        Assert.Equal(RetentionAuthorizationState.Invalid, afterWipe.ReadRetentionAuthorization().State);
        Assert.Null(afterWipe.ApplyRetentionAfterSave(Base.AddYears(2)));
        Assert.Equal(new[] { t1, t2 }, Ids(afterWipe));

        // Disabling never lowers database.minRetentionFormatVersion.
        afterWipe.SaveRetentionPolicy(new RetentionPolicy(false, 30, 2));
        Assert.Equal("2", ReadMaintenanceSetting("database.minRetentionFormatVersion", t01Path));
        Assert.Equal(RetentionAuthorizationState.Disabled, afterWipe.ReadRetentionAuthorization().State);

        // 2. Pre-migration damaged T01 database gets the floor recorded without auto-repairing or enabling.
        string damagedT01Path = Path.Combine(_root, "migrate-damaged-t01.db");
        var damagedInit = new SqliteSnapshotRepository(damagedT01Path);
        damagedInit.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        ExecuteRawSql("""
            DELETE FROM maintenance_settings WHERE key IN ('retention.formatVersion', 'database.minRetentionFormatVersion');
            UPDATE maintenance_settings SET value='a' WHERE key='retention.token';
            """, damagedT01Path);
        SqliteConnection.ClearAllPools();
        var damagedMigrated = new SqliteSnapshotRepository(damagedT01Path);
        Assert.Equal("2", ReadMaintenanceSetting("database.minRetentionFormatVersion", damagedT01Path));
        Assert.Equal("a", ReadMaintenanceSetting("retention.token", damagedT01Path)); // not repaired
        Assert.Equal(RetentionAuthorizationState.Invalid, damagedMigrated.ReadRetentionAuthorization().State);

        // 3. Genuine pre-migration legacy v0.2.1 database remains valid across repeated reopens.
        string legacyPath = Path.Combine(_root, "genuine-legacy.db");
        string legacyRoot = Path.Combine(_root, "genuine-legacy-root");
        var legacyInit = new SqliteSnapshotRepository(legacyPath);
        long l1 = legacyInit.Save(Snap(legacyRoot, 1, ("x", 10, "X")));
        long l2 = legacyInit.Save(Snap(legacyRoot, 2, ("y", 20, "Y")));
        ExecuteRawSql("""
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.enabled', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.maxAgeDays', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.minimumPerRoot', '1');
            INSERT INTO maintenance_settings (key, value) VALUES ('retention.revision', '2');
            """, legacyPath);
        SqliteConnection.ClearAllPools();
        var legacyReopen1 = new SqliteSnapshotRepository(legacyPath);
        SqliteConnection.ClearAllPools();
        var legacyReopen2 = new SqliteSnapshotRepository(legacyPath);
        Assert.Null(ReadMaintenanceSetting("database.minRetentionFormatVersion", legacyPath));
        var legacyAuth = legacyReopen2.ReadRetentionAuthorization();
        Assert.Equal(RetentionAuthorizationState.Enabled, legacyAuth.State);
        Assert.Equal(SqliteSnapshotRepository.LegacyRevisionRetentionFormatVersion, legacyAuth.FormatVersion);
        Assert.True(legacyReopen2.ApplyRetentionAfterSave(Base.AddYears(2))!.Committed);
        Assert.Equal([l2], Ids(legacyReopen2));

        // 4. Interrupted write (rolled-back SQLite transaction) leaves no partial authorization behind.
        string interruptedPath = Path.Combine(_root, "interrupted-write.db");
        var interruptedStore = new SqliteSnapshotRepository(interruptedPath);
        using (var conn = new SqliteConnection($"Data Source={interruptedPath};Pooling=False"))
        {
            conn.Open();
            using var tx = conn.BeginTransaction(deferred: false);
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO maintenance_settings (key, value) VALUES ('database.minRetentionFormatVersion', '2');
                    INSERT INTO maintenance_settings (key, value) VALUES ('retention.enabled', '1');
                    INSERT INTO maintenance_settings (key, value) VALUES ('retention.maxAgeDays', '1');
                    """;
                cmd.ExecuteNonQuery();
            }
            tx.Rollback();
        }
        Assert.Equal(RetentionAuthorizationState.Unconfigured, interruptedStore.ReadRetentionAuthorization().State);
        Assert.Null(ReadMaintenanceSetting("database.minRetentionFormatVersion", interruptedPath));

        // 5. Corrupt or future database.minRetentionFormatVersion pauses retention and refuses lowering a future floor.
        string floorGuardPath = Path.Combine(_root, "floor-guard.db");
        var floorGuardStore = new SqliteSnapshotRepository(floorGuardPath);
        floorGuardStore.SaveRetentionPolicy(new RetentionPolicy(true, 30, 2));
        ExecuteRawSql("UPDATE maintenance_settings SET value='bad' WHERE key='database.minRetentionFormatVersion';", floorGuardPath);
        Assert.Equal(RetentionAuthorizationState.Invalid, floorGuardStore.ReadRetentionAuthorization().State);
        ExecuteRawSql("UPDATE maintenance_settings SET value='3' WHERE key='database.minRetentionFormatVersion';", floorGuardPath);
        Assert.Equal(RetentionAuthorizationState.Invalid, floorGuardStore.ReadRetentionAuthorization().State);
        Assert.Throws<InvalidOperationException>(() => floorGuardStore.SaveRetentionPolicy(new RetentionPolicy(false, 30, 2)));
        Assert.Equal("3", ReadMaintenanceSetting("database.minRetentionFormatVersion", floorGuardPath));

        // 6. Revision-floor mismatch in BOTH directions is rejected, and recovery advances monotonically with equality.
        string mismatchPath = Path.Combine(_root, "floor-mismatch.db");
        var mismatchStore = new SqliteSnapshotRepository(mismatchPath);
        mismatchStore.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        ExecuteRawSql("UPDATE maintenance_settings SET value='1' WHERE key='retention.revision'; UPDATE maintenance_settings SET value='2' WHERE key='retention.revisionFloor';", mismatchPath);
        Assert.Equal(RetentionAuthorizationState.Invalid, mismatchStore.ReadRetentionAuthorization().State);
        var recoveredHigher = mismatchStore.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.Equal(3, recoveredHigher.Revision);
        Assert.Equal("3", ReadMaintenanceSetting("retention.revisionFloor", mismatchPath));
        Assert.Equal(RetentionAuthorizationState.Enabled, mismatchStore.ReadRetentionAuthorization().State);

        ExecuteRawSql("UPDATE maintenance_settings SET value='5' WHERE key='retention.revision'; UPDATE maintenance_settings SET value='2' WHERE key='retention.revisionFloor';", mismatchPath);
        Assert.Equal(RetentionAuthorizationState.Invalid, mismatchStore.ReadRetentionAuthorization().State);
        var recoveredLower = mismatchStore.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.Equal(6, recoveredLower.Revision);
        Assert.Equal("6", ReadMaintenanceSetting("retention.revisionFloor", mismatchPath));
        Assert.Equal(RetentionAuthorizationState.Enabled, mismatchStore.ReadRetentionAuthorization().State);

        // Overflow recovery wraps both revision and floor equally to 1 with a fresh 32-char token.
        ExecuteRawSql($"UPDATE maintenance_settings SET value='{long.MaxValue}' WHERE key IN ('retention.revision', 'retention.revisionFloor');", mismatchPath);
        string? beforeOverflowToken = ReadMaintenanceSetting("retention.token", mismatchPath);
        var wrapped = mismatchStore.SaveRetentionPolicy(new RetentionPolicy(true, 1, 1));
        Assert.Equal(1, wrapped.Revision);
        Assert.Equal("1", ReadMaintenanceSetting("retention.revisionFloor", mismatchPath));
        string? afterOverflowToken = ReadMaintenanceSetting("retention.token", mismatchPath);
        Assert.True(SqliteSnapshotRepository.IsValidRetentionToken(afterOverflowToken));
        Assert.NotEqual(beforeOverflowToken, afterOverflowToken);
        AssertHealthy(mismatchStore);
    }

    private void ExecuteRawSql(string sql, string? database = null)
    {
        using var connection = new SqliteConnection($"Data Source={database ?? Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string? ReadMaintenanceSetting(string key, string? database = null)
    {
        using var connection = new SqliteConnection($"Data Source={database ?? Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM maintenance_settings WHERE key=$k;";
        command.Parameters.AddWithValue("$k", key);
        return command.ExecuteScalar() as string;
    }

    private long CountAllRows(string table, string? database = null)
    {
        using var connection = new SqliteConnection($"Data Source={database ?? Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    private static void LimitPages(SqliteConnection connection, int pages)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA max_page_count={pages};";
        command.ExecuteScalar();
    }

    /// <summary>
    /// v0.2.1 section 7, disk exhaustion (simulation): SQLite is limited to a few pages so the backup write
    /// or VACUUM runs out of space part-way. A preflight refusal and a mid-operation failure are reported
    /// differently; old backups and committed history stay readable.
    /// </summary>
    [Fact]
    public void StorageFaultsDuringBackupOrVacuumKeepHistoryAndOldBackups()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        string older = store.BackupTo(backups);
        string olderHash = Hash(older);
        var history = store.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray();
        long pages = store.MeasureStorage().PageCount;

        var preflight = store.Compact(backups, _ => 1024, CancellationToken.None);
        Assert.False(preflight.Completed);
        Assert.Contains("Not enough free space", preflight.Message);

        store.ConfigureBackupDestination = connection => LimitPages(connection, 2);
        var backupFull = store.Compact(backups, _ => long.MaxValue, CancellationToken.None);
        store.ConfigureBackupDestination = null;
        Assert.False(backupFull.Completed);
        Assert.Contains("backup could not be created", backupFull.Message);
        Assert.Equal([older], Directory.GetFiles(backups).Select(Path.GetFullPath)); // no partial file is left behind

        // VACUUM fails after the verified backup with SQLITE_FULL (13), as on a disk that filled up. SQLite's
        // VACUUM is atomic, so the database must be unchanged afterwards.
        store.ConfigureVacuumConnection = _ => throw new SqliteException("database or disk is full (simulated)", 13);
        var vacuumFull = store.Compact(backups, _ => long.MaxValue, CancellationToken.None);
        store.ConfigureVacuumConnection = null;
        Assert.False(vacuumFull.Completed);
        Assert.Contains("the disk is full", vacuumFull.Message);
        Assert.NotNull(vacuumFull.BackupPath); // the verified backup written before VACUUM is kept

        Assert.Equal(history, store.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray());
        Assert.Equal(pages, store.MeasureStorage().PageCount);
        AssertHealthy(store);
        Assert.Equal(olderHash, Hash(older));
        foreach (string backup in new[] { older, vacuumFull.BackupPath! })
        {
            SqliteConnection.ClearAllPools();
            string copy = Path.Combine(_root, "restore-" + Guid.NewGuid().ToString("N") + ".db");
            File.Copy(backup, copy);
            var restored = new SqliteSnapshotRepository(copy);
            Assert.Equal(history, restored.List().Select(snapshot => (snapshot.Id, snapshot.FileCount)).ToArray());
            AssertHealthy(restored);
        }
    }

    private static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void BackupPruningIsOffByDefaultAndRejectsZeroOrInvalidCounts()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        Assert.Null(store.ReadBackupKeepCount());
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SaveBackupKeepCount(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SaveBackupKeepCount(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SaveBackupKeepCount(SqliteSnapshotRepository.MaximumBackupKeepCount + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.PlanBackupPrune(backups, 0));
        Assert.Null(store.ReadBackupKeepCount());

        // A corrupt saved value reads as off rather than as a guess.
        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO maintenance_settings (key, value) VALUES ('backups.keep', 'zero');";
            command.ExecuteNonQuery();
        }
        Assert.Null(store.ReadBackupKeepCount());
        store.SaveBackupKeepCount(3);
        Assert.Equal(3, store.ReadBackupKeepCount());
        store.SaveBackupKeepCount(null);
        Assert.Null(store.ReadBackupKeepCount());
    }

    [Fact]
    public void ExplicitPruneDeletesOnlyReviewedCatalogedBackupsAndKeepsTheNewest()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        var made = Enumerable.Range(0, 4).Select(_ => store.BackupTo(backups)).ToList();
        string manual = Path.Combine(backups, "maintenance-backup-20200101-000000-0123456789abcdef0123456789abcdef.db");
        File.Copy(made[0], manual);
        string manualHash = Hash(manual);

        Assert.Equal(4, store.ListManagedBackups(backups).Count);
        var plan = store.PlanBackupPrune(backups, keep: 2);
        Assert.Equal(made.Take(2).Select(path => path.ToUpperInvariant()), plan.Candidates.Select(item => item.Path.ToUpperInvariant())); // oldest first
        Assert.Equal(made[3], plan.NewestRetained!.Path, ignoreCase: true);
        Assert.Equal(plan.Candidates.Sum(item => item.SizeBytes), plan.TotalBytes);

        // Reviewing alone deletes nothing; cancelling before applying deletes nothing.
        Assert.All(made, path => Assert.True(File.Exists(path)));
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => store.ApplyBackupPrune(plan, cancelled.Token));
            Assert.All(made, path => Assert.True(File.Exists(path)));
        }

        var applied = store.ApplyBackupPrune(store.PlanBackupPrune(backups, keep: 2), CancellationToken.None);
        Assert.True(applied.Completed, applied.Message);
        Assert.False(File.Exists(made[0]));
        Assert.False(File.Exists(made[1]));
        Assert.True(File.Exists(made[2]));
        Assert.True(File.Exists(made[3]));
        Assert.Equal(manualHash, Hash(manual)); // a copy is never adopted, even byte-identical to a managed backup
        Assert.Equal(2, store.ListManagedBackups(backups).Count);

        // keep=1 still keeps the newest verified recovery point.
        store.ApplyBackupPrune(store.PlanBackupPrune(backups, keep: 1), CancellationToken.None);
        Assert.True(File.Exists(made[3]));
        Assert.Empty(store.PlanBackupPrune(backups, keep: 1).Candidates);
    }

    [Fact]
    public void PruneRefusesMovedReplacedLinkedOrChangedBackups()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        var made = Enumerable.Range(0, 6).Select(_ => store.BackupTo(backups)).ToList();

        // A second hard link makes the file unsafe to delete by name.
        string link = Path.Combine(_root, "linked.db");
        Assert.True(CreateHardLinkW(link, made[3], IntPtr.Zero));
        // Moved away: missing, never followed.
        string moved = Path.Combine(_root, "moved.db");
        File.Move(made[0], moved);
        // Replaced by another file with the same name.
        File.Delete(made[1]);
        File.WriteAllBytes(made[1], [1, 2, 3]);
        string replacedHash = Hash(made[1]);
        // Same identity and size, different contents.
        var bytes = File.ReadAllBytes(made[2]);
        using (var stream = new FileStream(made[2], FileMode.Open, FileAccess.Write))
        {
            stream.Position = bytes.Length - 1;
            stream.WriteByte((byte)(bytes[^1] ^ 0xFF));
        }
        string rewrittenHash = Hash(made[2]);

        var listed = store.ListManagedBackups(backups).ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(BackupStatus.Missing, listed[made[0]].Status);
        Assert.Equal(BackupStatus.Changed, listed[made[1]].Status);
        Assert.Equal(BackupStatus.Unsafe, listed[made[3]].Status);

        var plan = store.PlanBackupPrune(backups, keep: 1);
        Assert.DoesNotContain(plan.Candidates, item => item.Path.Equals(made[0], StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Candidates, item => item.Path.Equals(made[1], StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Candidates, item => item.Path.Equals(made[2], StringComparison.OrdinalIgnoreCase)); // size and identity match
        var report = store.ApplyBackupPrune(plan, CancellationToken.None);

        // The fingerprint check through the delete handle stops the action at the rewritten file.
        Assert.False(report.Completed);
        Assert.Contains("contents changed", report.Message);
        Assert.Equal(rewrittenHash, Hash(made[2]));
        Assert.Equal(replacedHash, Hash(made[1]));
        Assert.True(File.Exists(moved));
        Assert.True(File.Exists(made[3]));
        Assert.True(File.Exists(link));
        Assert.True(File.Exists(made[4]));
        Assert.True(File.Exists(made[5]));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr security);

    [Fact]
    public void PruneNeverDeletesWhenTheNewestRecoveryPointNoLongerVerifies()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        var made = Enumerable.Range(0, 3).Select(_ => store.BackupTo(backups)).ToList();
        var plan = store.PlanBackupPrune(backups, keep: 1);
        Assert.Equal(2, plan.Candidates.Count);

        using (var stream = new FileStream(made[2], FileMode.Open, FileAccess.Write))
        {
            stream.Position = 100;
            stream.WriteByte(0xEE);
        }
        Assert.Throws<InvalidOperationException>(() => store.ApplyBackupPrune(plan, CancellationToken.None));
        Assert.All(made, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void DatabasesSharingABackupFolderNeverManageEachOthersBackups()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        var other = new SqliteSnapshotRepository(Path.Combine(_root, "other.db"));
        other.Save(Snap(Path.Combine(_root, "gamma"), 1, ("g", 1, "G")));
        var mine = Enumerable.Range(0, 3).Select(_ => store.BackupTo(backups)).ToList();
        var theirs = Enumerable.Range(0, 3).Select(_ => other.BackupTo(backups)).ToList();
        Assert.NotEqual(store.DatabaseId, other.DatabaseId);

        store.ApplyBackupPrune(store.PlanBackupPrune(backups, keep: 1), CancellationToken.None);
        Assert.All(theirs, path => Assert.True(File.Exists(path)));
        Assert.Equal(3, other.ListManagedBackups(backups).Count);
        Assert.Single(store.ListManagedBackups(backups));
    }

    [Fact]
    public void ACopiedDatabaseOrMissingCatalogManagesNothing()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        var made = Enumerable.Range(0, 3).Select(_ => store.BackupTo(backups)).ToList();

        // A copy carries the same identity and catalog but sits at another path: it owns nothing.
        SqliteConnection.ClearAllPools();
        string copyPath = Path.Combine(_root, "copy.db");
        File.Copy(Database, copyPath);
        var copy = new SqliteSnapshotRepository(copyPath);
        Assert.Equal(store.DatabaseId, copy.DatabaseId);
        Assert.Empty(copy.ListManagedBackups(backups));
        Assert.Empty(copy.PlanBackupPrune(backups, keep: 1).Candidates);

        // A plan reviewed before the catalog disappeared is refused.
        var plan = store.PlanBackupPrune(backups, keep: 1);
        Assert.Equal(2, plan.Candidates.Count);
        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM backup_catalog;";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidOperationException>(() => store.ApplyBackupPrune(plan, CancellationToken.None));
        Assert.Empty(store.ListManagedBackups(backups));
        Assert.All(made, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void ACrashBeforeRegistrationOrAFailedBackupLeavesEverythingUnmanaged()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        string earlier = store.BackupTo(backups);
        store.BeforeBackupRegistration = _ => throw new IOException("simulated crash before the catalog write");
        Assert.Throws<IOException>(() => store.BackupTo(backups));
        store.BeforeBackupRegistration = null;
        var files = Directory.GetFiles(backups);
        Assert.Equal(2, files.Length); // the verified file of the "crashed" backup stays on disk
        Assert.Single(store.ListManagedBackups(backups)); // but unmanaged

        // A failed compaction never prunes anything.
        var refused = store.Compact(backups, _ => 1024, CancellationToken.None);
        Assert.False(refused.Completed);
        Assert.Equal(files.Order(), Directory.GetFiles(backups).Order());
        Assert.True(File.Exists(earlier));
    }

    [Fact]
    public void CompactionKeepsEveryBackupAndAnyRetainedBackupRestores()
    {
        var (store, _, _, _) = Fixture();
        string backups = Path.Combine(_root, "backups");
        var reports = Enumerable.Range(0, 3).Select(_ => store.Compact(backups, _ => long.MaxValue, CancellationToken.None)).ToList();
        Assert.All(reports, report => Assert.True(report.Completed, report.Message));
        Assert.All(reports, report => Assert.Contains("No older backup was removed", report.Message));
        Assert.Equal(3, Directory.GetFiles(backups).Length);
        Assert.Equal(3, store.ListManagedBackups(backups).Count);

        var expected = store.List().Select(snapshot => (snapshot.Id, snapshot.RootPath, snapshot.FileCount)).ToArray();
        string fresh = Path.Combine(_root, "restored", "restored.db");
        Directory.CreateDirectory(Path.GetDirectoryName(fresh)!);
        File.Copy(reports[0].BackupPath!, fresh);
        SqliteConnection.ClearAllPools();
        var restored = new SqliteSnapshotRepository(fresh);
        Assert.Equal(expected, restored.List().Select(snapshot => (snapshot.Id, snapshot.RootPath, snapshot.FileCount)).ToArray());
        AssertHealthy(restored);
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
