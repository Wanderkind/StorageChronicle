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

    // ---- T03: immediate history refresh ---------------------------------------------------------

    private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;

    private static long Count(SqliteSnapshotRepository store, string volume)
    {
        using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM volume_measurements WHERE volume_root=$v;";
        command.Parameters.AddWithValue("$v", volume);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>26 C: readings a day apart and a few D: readings, as in the reported window.</summary>
    private SqliteSnapshotRepository SeededHistory(string name = "history.db")
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, name));
        for (int i = 0; i < 26; i++)
            store.RecordVolumeMeasurement(new("C:\\", Base.AddDays(i), (20 + i) * GiB, 500 * GiB, FreeSpaceRecorder.Source));
        for (int i = 0; i < 3; i++)
            store.RecordVolumeMeasurement(new("D:\\", Base.AddDays(i * 5), (100 + i) * GiB, 1000 * GiB, FreeSpaceRecorder.Source));
        return store;
    }

    /// <summary>
    /// The same-window scenario on the state the dashboard renders from: the drive list and the
    /// selection stay identical, yet every part of the view moves to the new reading.
    /// </summary>
    [Fact]
    public void RecordSameDriveUpdatesHistoryViewWithoutASelectionChange()
    {
        var store = SeededHistory();
        var before = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), "C:\\");
        Assert.Equal((26, "C:\\"), (before.ReadingCount, before.SelectedDrive));

        var first = store.RecordVolumeMeasurement(new("C:\\", Base.AddDays(26), 60 * GiB, 500 * GiB, FreeSpaceRecorder.Source));
        var after = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), before.SelectedDrive);
        Assert.Equal(before.Drives, after.Drives);                 // nothing a selection event could react to
        Assert.Equal(before.SelectedDrive, after.SelectedDrive);
        Assert.Equal(27, after.ReadingCount);
        Assert.Equal((first.SampleId, Base.AddDays(26), 60 * GiB), (after.Latest!.SampleId, after.Latest.ObservedUtc, after.Latest.FreeBytes));
        Assert.Equal(after.Latest, after.NewestFirst[0]);          // table, latest label and last marker are the same reading
        Assert.Equal(after.Latest, after.Series!.Points[^1]);

        var second = store.RecordVolumeMeasurement(new("C:\\", Base.AddDays(27), 61 * GiB, 500 * GiB, FreeSpaceRecorder.Source));
        var again = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), after.SelectedDrive);
        Assert.Equal(28, again.ReadingCount);
        Assert.Equal(second.SampleId, again.Latest!.SampleId);
        Assert.NotEqual(first.SampleId, second.SampleId);
        Assert.Equal(28, Count(store, "C:\\"));
        Assert.Equal(3, Count(store, "D:\\"));
    }

    [Fact]
    public void IdenticalValuesAndSubSecondReadingsStayDistinctAndOrdered()
    {
        var store = SeededHistory();
        var t = Base.AddDays(30);
        var a = store.RecordVolumeMeasurement(new("C:\\", t, 45 * GiB, 500 * GiB, FreeSpaceRecorder.Source));
        var b = store.RecordVolumeMeasurement(new("C:\\", t.AddMilliseconds(400), 45 * GiB, 500 * GiB, FreeSpaceRecorder.Source)); // same value, same second
        var c = store.RecordVolumeMeasurement(new("C:\\", t.AddMilliseconds(400), 45 * GiB, 500 * GiB, FreeSpaceRecorder.Source)); // identical timestamp
        var view = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), "C:\\");
        Assert.Equal(29, view.ReadingCount);
        Assert.Equal([a.SampleId, b.SampleId, c.SampleId], view.Series!.Points.TakeLast(3).Select(point => point.SampleId));
        Assert.Equal(c.SampleId, view.Latest!.SampleId); // the later row wins an exact tie, every time
        Assert.Equal(3, view.Series.Points.TakeLast(3).Select(point => point.SampleId).Distinct().Count());

        // A snapshot that ends at the same instant sorts before the recorded reading, deterministically.
        var tie = new[]
        {
            new VolumeMeasurement("C:\\", t, 1, null, "Recorded", "m:7"),
            new VolumeMeasurement("C:\\", t, 2, null, "Snapshot #3 end", "s:3:end"),
            new VolumeMeasurement("C:\\", t, 3, null, "Snapshot #3 start", "s:3:start"),
            new VolumeMeasurement("C:\\", t, 4, null, "Recorded", "m:10"),
        };
        Assert.Equal(["s:3:start", "s:3:end", "m:7", "m:10"], DashboardSummary.BuildSeries("C:\\", tie).Points.Select(point => point.SampleId));
        Assert.Equal(["s:3:start", "s:3:end", "m:7", "m:10"], DashboardSummary.BuildSeries("C:\\", tie.Reverse()).Points.Select(point => point.SampleId));
    }

    [Fact]
    public void SelectionIsKeptWhenPossibleAndEmptyHistoryIsExplicit()
    {
        var empty = FreeSpaceHistory.Build([], null);
        Assert.Equal((0, null, null), (empty.ReadingCount, empty.SelectedDrive, empty.Latest));
        Assert.Empty(empty.Drives);
        Assert.Empty(empty.NewestFirst);

        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "first.db"));
        var only = store.RecordVolumeMeasurement(new("C:\\", Base, 0, 500 * GiB, FreeSpaceRecorder.Source)); // a genuine zero
        var one = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), empty.SelectedDrive);
        Assert.Equal((1, "C:\\", only.SampleId, 0L), (one.ReadingCount, one.SelectedDrive, one.Latest!.SampleId, one.Latest.FreeBytes));
        Assert.False(one.Series!.CanDrawLine); // one reading is a dot

        var seeded = SeededHistory();
        var all = seeded.ListVolumeMeasurements();
        Assert.Equal(["C:\\", "D:\\"], FreeSpaceHistory.Drives(all));
        Assert.Equal("D:\\", FreeSpaceHistory.Build(all, "D:\\").SelectedDrive);
        Assert.Equal(3, FreeSpaceHistory.Build(all, "d:\\").ReadingCount);            // selection survives a case difference
        Assert.Equal("C:\\", FreeSpaceHistory.Build(all, "E:\\").SelectedDrive);       // a drive without readings falls back
        Assert.Equal("D:\\", FreeSpaceHistory.ReconcileSelection(["C:\\", "D:\\"], "D:\\"));
        Assert.Null(FreeSpaceHistory.ReconcileSelection([], "C:\\"));
    }

    [Fact]
    public void RecordingAttemptsEachDistinctDriveOnceAndKeepsPerDriveOutcomes()
    {
        var store = SeededHistory();
        var when = Base.AddDays(40);
        var probes = new List<string>();
        var result = FreeSpaceRecorder.Record(["C:\\", "c:\\", "D:\\", "E:\\", "F:\\", "G:\\", " "],
            mount =>
            {
                probes.Add(mount);
                return mount switch
                {
                    "C:\\" => VolumeProbe.Measured(0, 500 * GiB),                      // a genuine zero is a reading
                    "D:\\" => VolumeProbe.NotMeasured("not connected"),                 // unavailable is not zero
                    "E:\\" => throw new IOException("the device is not ready"),
                    "F:\\" => new VolumeProbe(null, null, null),                        // no value and no reason
                    _ => VolumeProbe.Measured(7 * GiB, 10 * GiB),
                };
            },
            () => when,
            measurement => measurement.VolumeRoot == "G:\\" ? throw new IOException("disk I/O error") : store.RecordVolumeMeasurement(measurement));

        Assert.Equal(["C:\\", "D:\\", "E:\\", "F:\\", "G:\\"], probes); // one attempt per distinct drive
        Assert.Equal((5, 1, true), (result.Attempted, result.SavedCount, result.AnySaved));
        Assert.Equal([DriveRecordStatus.Saved, DriveRecordStatus.Unavailable, DriveRecordStatus.Unavailable, DriveRecordStatus.Unavailable, DriveRecordStatus.Failed],
            result.Outcomes.Select(outcome => outcome.Status));
        var saved = result.For("c:\\")!.Saved!;
        Assert.Equal((0L, when, FreeSpaceRecorder.Source), (saved.FreeBytes, saved.ObservedUtc, saved.Source));
        Assert.StartsWith("m:", saved.SampleId);
        Assert.Equal(27, Count(store, "C:\\"));
        Assert.Equal(3, Count(store, "D:\\"));                           // nothing stored for an unavailable drive
        Assert.Equal(0, Count(store, "G:\\"));                           // nor for a failed write
        var view = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), "C:\\");
        Assert.Equal((saved.SampleId, 0L), (view.Latest!.SampleId, view.Latest.FreeBytes)); // zero is plotted, unknown is not
        Assert.Equal(3, FreeSpaceHistory.Build(store.ListVolumeMeasurements(), "D:\\").ReadingCount);
    }

    [Fact]
    public void AWriteFailureStoresNothingAndLeavesThePreviousHistory()
    {
        var store = SeededHistory();
        var before = store.ListVolumeMeasurements();
        var result = FreeSpaceRecorder.Record(["C:\\", "D:\\"], _ => VolumeProbe.Measured(GiB, 2 * GiB), () => Base.AddDays(50),
            _ => throw new SqliteException("database is locked", 5));
        Assert.Equal((2, 0, false), (result.Attempted, result.SavedCount, result.AnySaved));
        Assert.All(result.Outcomes, outcome => Assert.Equal(DriveRecordStatus.Failed, outcome.Status));
        Assert.Equal(before, store.ListVolumeMeasurements());
        string text = FreeSpaceRecorder.Describe(result, "C:\\", Invariant, TimeZoneInfo.Utc);
        Assert.StartsWith("Nothing was recorded.", text);
        Assert.Contains("C: was not recorded (could not be saved: ", text);
        Assert.Contains("D: was not recorded", text);
        Assert.Contains("0 of 2 drives saved", text);
        Assert.EndsWith("The history shown is from before this attempt.", text);
    }

    [Fact]
    public void FeedbackNamesTheSelectedDriveTimeValueAndEveryOtherOutcome()
    {
        var at = DateTimeOffset.Parse("2026-12-01T14:32:08.4000000Z");
        DriveRecordOutcome Saved(string root, double gib) =>
            new(root, DriveRecordStatus.Saved, new(root, at, (long)(gib * GiB), 500 * GiB, FreeSpaceRecorder.Source, "m:1"), null);
        var both = new RecordingResult([Saved("C:\\", 18.5), Saved("D:\\", 250)]);
        Assert.Equal("C: recorded at 14:32:08 · 18.50 GiB free · 2 of 2 drives saved.", FreeSpaceRecorder.Describe(both, "C:\\", Invariant, TimeZoneInfo.Utc));
        Assert.Equal("D: recorded at 14:32:08 · 250.00 GiB free · 2 of 2 drives saved.", FreeSpaceRecorder.Describe(both, "d:\\", Invariant, TimeZoneInfo.Utc));

        var partial = new RecordingResult([Saved("C:\\", 18.5), new("D:\\", DriveRecordStatus.Unavailable, null, "not connected")]);
        Assert.Equal("C: recorded at 14:32:08 · 18.50 GiB free · 1 of 2 drives saved. D: was not recorded (unavailable: not connected).",
            FreeSpaceRecorder.Describe(partial, "C:\\", Invariant, TimeZoneInfo.Utc));
        // With the failed drive selected, both outcomes are still named and the save is not hidden.
        Assert.Equal("D: was not recorded (unavailable: not connected) · 1 of 2 drives saved. C: recorded at 14:32:08 · 18.50 GiB free.",
            FreeSpaceRecorder.Describe(partial, "D:\\", Invariant, TimeZoneInfo.Utc));

        var zero = new RecordingResult([Saved("C:\\", 0)]);
        Assert.Equal("C: recorded at 14:32:08 · 0.00 GiB free · 1 of 1 drives saved.", FreeSpaceRecorder.Describe(zero, "C:\\", Invariant, TimeZoneInfo.Utc));
        Assert.Equal("1 of 1 drives saved. C: recorded at 14:32:08 · 0.00 GiB free. E: was not part of this recording.",
            FreeSpaceRecorder.Describe(zero, "E:\\", Invariant, TimeZoneInfo.Utc));
        Assert.Equal("1 of 1 drives saved. C: recorded at 14:32:08 · 0.00 GiB free.", FreeSpaceRecorder.Describe(zero, null, Invariant, TimeZoneInfo.Utc));
        Assert.Equal("Nothing was recorded: no connected drive was found.", FreeSpaceRecorder.Describe(new([]), "C:\\", Invariant, TimeZoneInfo.Utc));
        // The local time of the reading is shown, not UTC.
        var seoul = TimeZoneInfo.CreateCustomTimeZone("fixture+9", TimeSpan.FromHours(9), "fixture+9", "fixture+9");
        Assert.StartsWith("C: recorded at 23:32:08", FreeSpaceRecorder.Describe(both, "C:\\", Invariant, seoul));
    }

    [Fact]
    public void DelayedAndOutOfOrderReadsNeverReplaceNewerHistory()
    {
        var loads = new HistoryLoadTracker();
        long refresh = loads.Begin();      // a refresh reads before the recording commits
        long afterCommit = loads.Begin();  // the read that follows the commit
        Assert.True(loads.TryApply(afterCommit));
        Assert.False(loads.TryApply(refresh));        // the slow earlier read arrives late and is dropped
        Assert.True(loads.IsShown(refresh));          // its caller can still report that current data is on screen
        Assert.False(loads.ShouldReportFailure(refresh)); // and a late failure of it stays silent

        // In order, both are shown; neither is skipped.
        var ordered = new HistoryLoadTracker();
        long a = ordered.Begin(), b = ordered.Begin();
        Assert.True(ordered.TryApply(a));
        Assert.True(ordered.TryApply(b));
        Assert.False(ordered.TryApply(b));

        // A failure is reported only for the newest read, and only while nothing newer is shown.
        // These two reads merely overlap: no reading was committed between them.
        var failing = new HistoryLoadTracker();
        long older = failing.Begin(), newest = failing.Begin();
        Assert.False(failing.ShouldReportFailure(older));
        Assert.True(failing.ShouldReportFailure(newest));
        Assert.True(failing.TryApply(older));          // with no commit in between, the older read still shows what it has
        Assert.True(failing.ShouldReportFailure(newest));
        long retry = failing.Begin();
        Assert.False(failing.ShouldReportFailure(newest)); // superseded by the retry
        Assert.True(failing.TryApply(retry));
        Assert.False(failing.ShouldReportFailure(retry));
    }

    [Fact]
    public void ReadingHistoryNeverWritesAndReturnsRowIdentity()
    {
        var (store, _, _) = Fixture();
        long rows = Count(store, "C:\\");
        var first = store.ListVolumeMeasurements();
        for (int i = 0; i < 5; i++)
        {
            var again = store.ListVolumeMeasurements();
            Assert.Equal(first, again);
            _ = FreeSpaceHistory.Build(again, i % 2 == 0 ? "C:\\" : "D:\\");
        }
        Assert.Equal(rows, Count(store, "C:\\"));
        Assert.All(first, item => Assert.Matches(@"\A(m:\d+|s:\d+:(start|end))\z", item.SampleId!));
        Assert.Equal(first.Count, first.Select(item => item.SampleId).Distinct().Count());
        Assert.Equal(first.OrderBy(item => item.ObservedUtc).Select(item => item.ObservedUtc), first.Select(item => item.ObservedUtc));
    }

    // ---- T03 review findings R1–R4 --------------------------------------------------------------

    private static VolumeMeasurement Stored(string root, long row, int minute, long gib = 30) =>
        new(root, Base.AddMinutes(minute), gib * GiB, 500 * GiB, FreeSpaceRecorder.Source, "m:" + row);

    /// <summary>R1: once a reading is committed, a read that started earlier can no longer be shown or reported.</summary>
    [Fact]
    public void AReadThatPredatesACommitIsObsoleteEvenWhenTheNewerReadFails()
    {
        var loads = new HistoryLoadTracker();
        long refresh = loads.Begin();          // reads one row and is held
        loads.Commit();                        // the recording commits a second row
        long afterCommit = loads.Begin();      // the post-commit read, which then fails
        Assert.True(loads.ShouldReportFailure(afterCommit));
        Assert.True(loads.IsObsolete(refresh));
        Assert.False(loads.TryApply(refresh));             // its stale success must not be shown
        Assert.False(loads.IsShown(refresh));
        Assert.False(loads.ShouldReportFailure(refresh));  // nor its stale error
        long retry = loads.Begin();
        Assert.False(loads.IsObsolete(retry));
        Assert.True(loads.TryApply(retry));

        // A read that began before the commit but is the newest one is obsolete too.
        var late = new HistoryLoadTracker();
        long before = late.Begin();
        late.Commit();
        Assert.False(late.TryApply(before));
        Assert.False(late.ShouldReportFailure(before));
    }

    /// <summary>R1: the exact review sequence on the state the dashboard uses.</summary>
    [Fact]
    public void AStaleReadCannotResolveAPendingSave()
    {
        var saves = new SavedReadingTracker();
        var first = Stored("C:\\", 1, 0, 20);
        var second = Stored("C:\\", 2, 10);

        long refresh = saves.Loads.Begin();                 // has read only the first row
        saves.Committed(1, second);                         // attempt 1 commits m:2
        long afterCommit = saves.Loads.Begin();
        Assert.True(saves.Loads.ShouldReportFailure(afterCommit));
        saves.ReadFailed();                                 // the post-commit reload fails
        Assert.True(saves.NeedsRetry);
        Assert.Equal([second], saves.Pending.Select(reading => reading.Measurement));

        Assert.False(saves.Loads.TryApply(refresh));        // the stale success is released: not shown
        Assert.False(saves.Loads.ShouldReportFailure(refresh)); // had it failed instead: not reported
        Assert.True(saves.NeedsRetry);                      // recovery is still pending either way
        Assert.Single(saves.Pending);

        // Even a current read does not confirm the save unless it contains that row for that drive.
        long wrong = saves.Loads.Begin();
        Assert.True(saves.Loads.TryApply(wrong));
        Assert.Empty(saves.ReadApplied([first]).Shown);
        Assert.Empty(saves.ReadApplied([first, second with { VolumeRoot = "D:\\" }]).Shown);
        Assert.Empty(saves.ReadApplied([first, second with { SampleId = "s:2:end" }]).Shown);
        Assert.True(saves.NeedsRetry);
        Assert.Single(saves.Pending);

        long retry = saves.Loads.Begin();
        Assert.True(saves.Loads.TryApply(retry));
        var recovered = saves.ReadApplied([first, second]).Recovered;
        Assert.Equal((1, "m:2"), (recovered.Single().Attempt, recovered.Single().Measurement.SampleId));
        Assert.False(saves.NeedsRetry);
        Assert.Empty(saves.Pending);
    }

    /// <summary>R3: a later failed attempt never takes over, or discards, an earlier unresolved save.</summary>
    [Fact]
    public void RetryDisplayRecoversTheAttemptThatSavedNotTheOneThatFailed()
    {
        var saves = new SavedReadingTracker();
        var a = Stored("C:\\", 2, 10, 30);
        var a2 = Stored("C:\\", 3, 20, 31);
        saves.Committed(1, a);
        saves.Loads.Begin();
        saves.ReadFailed();                                  // attempt 1 saved; its reload failed
        saves.Committed(2, a2);
        saves.Loads.Begin();
        saves.ReadFailed();                                  // attempt 2 saved; its reload failed too
        Assert.Equal([1, 2], saves.Unshown.Select(reading => reading.Attempt));

        // Attempt 3 fails every write: nothing is committed and nothing pending is touched.
        var failed = new RecordingResult([new("C:\\", DriveRecordStatus.Failed, null, "database is locked")]);
        string failedText = FreeSpaceRecorder.Describe(failed, "C:\\", Invariant, TimeZoneInfo.Utc);
        string waiting = FreeSpaceRecorder.DescribeFeedback(3, failedText, saves.Unshown, [], Invariant, TimeZoneInfo.Utc);
        Assert.StartsWith("Nothing was recorded. C: was not recorded (could not be saved: database is locked) · 0 of 1 drives saved.", waiting);
        Assert.DoesNotContain("History could not reload", waiting);     // attempt 3 saved nothing
        Assert.Contains("Saved earlier and not shown yet: C: recorded at 00:10:00 · 30.00 GiB free; C: recorded at 00:20:00 · 31.00 GiB free.", waiting);
        Assert.EndsWith("Retry display reads the stored history again and records nothing.", waiting);

        long retry = saves.Loads.Begin();
        Assert.True(saves.Loads.TryApply(retry));
        var recovered = saves.ReadApplied([Stored("C:\\", 1, 0, 20), a, a2]).Recovered;
        Assert.Equal([(1, "m:2"), (2, "m:3")], recovered.Select(reading => (reading.Attempt, reading.Measurement.SampleId!)));
        Assert.False(saves.NeedsRetry);
        string shown = FreeSpaceRecorder.DescribeFeedback(3, failedText, saves.Unshown, recovered, Invariant, TimeZoneInfo.Utc);
        Assert.StartsWith("Nothing was recorded.", shown);               // the failed attempt is still a failure
        Assert.DoesNotContain("History reloaded.", shown);               // which belongs to the latest attempt only
        Assert.Contains("Now shown from an earlier recording: C: recorded at 00:10:00 · 30.00 GiB free; C: recorded at 00:20:00 · 31.00 GiB free.", shown);
        Assert.DoesNotContain("Retry display", shown);

        // The attempt that saved keeps its own wording through failure and recovery.
        string saved = FreeSpaceRecorder.Describe(new RecordingResult([new("C:\\", DriveRecordStatus.Saved, a, null)]), "C:\\", Invariant, TimeZoneInfo.Utc);
        Assert.StartsWith("Saved. History could not reload. C: recorded at 00:10:00",
            FreeSpaceRecorder.DescribeFeedback(1, saved, [new(1, a)], [], Invariant, TimeZoneInfo.Utc));
        Assert.Equal("C: recorded at 00:10:00 · 30.00 GiB free · 1 of 1 drives saved. History reloaded.",
            FreeSpaceRecorder.DescribeFeedback(1, saved, [], [new(1, a)], Invariant, TimeZoneInfo.Utc));
        Assert.Equal("C: recorded at 00:10:00 · 30.00 GiB free · 1 of 1 drives saved.",
            FreeSpaceRecorder.DescribeFeedback(1, saved, [], [], Invariant, TimeZoneInfo.Utc));
    }

    /// <summary>R3: a later successful attempt shows the earlier save as well, and says so once.</summary>
    [Fact]
    public void ALaterSuccessfulReadConfirmsEarlierPendingSavesToo()
    {
        var saves = new SavedReadingTracker();
        var a = Stored("C:\\", 2, 10);
        var b = Stored("C:\\", 3, 20, 31);
        saves.Committed(1, a);
        saves.Loads.Begin();
        saves.ReadFailed();
        saves.Committed(2, b);
        Assert.True(saves.HasUnsettled);                     // b is committed and no read has settled it yet
        Assert.Equal(["m:2"], saves.Unshown.Select(reading => reading.Measurement.SampleId));
        long read = saves.Loads.Begin();
        Assert.True(saves.Loads.TryApply(read));
        var confirmation = saves.ReadApplied([a, b]);
        Assert.Equal(["m:2", "m:3"], confirmation.Shown.Select(reading => reading.Measurement.SampleId));
        Assert.Equal(["m:2"], confirmation.Recovered.Select(reading => reading.Measurement.SampleId)); // only a was ever in doubt
        Assert.Empty(saves.Pending);
        Assert.Empty(saves.ReadApplied([a, b]).Shown);       // reported once, not on every later read
        saves.Committed(3, a);
        saves.Committed(3, a);                               // the same row is never tracked twice
        Assert.Single(saves.Pending);

        // A save that is shown at once was never in doubt, so nothing is "recovered".
        var direct = new SavedReadingTracker();
        direct.Committed(1, a);
        long now = direct.Loads.Begin();
        Assert.True(direct.Loads.TryApply(now));
        var shownAtOnce = direct.ReadApplied([a]);
        Assert.Equal((1, 0), (shownAtOnce.Shown.Count, shownAtOnce.Recovered.Count));
        Assert.Empty(direct.Pending);
        Assert.False(direct.NeedsRetry);
    }

    /// <summary>
    /// R2: the drive on screen is stored and reported while a slower drive is still held. The slow drive is
    /// released only after the first outcome has arrived, so the order is proven without any timing.
    /// </summary>
    [Theory]
    [InlineData("C:\\", "D:\\")]
    [InlineData("D:\\", "C:\\")]
    public async Task TheOnScreenDriveIsStoredBeforeASlowDriveIsReleased(string onScreen, string slow)
    {
        var store = SeededHistory($"slow-{onScreen[0]}.db");
        long before = Count(store, onScreen);
        using var slowReached = new ManualResetEventSlim();
        using var releaseSlow = new ManualResetEventSlim();
        var outcomes = new System.Collections.Concurrent.ConcurrentQueue<DriveRecordOutcome>();
        using var firstOutcome = new ManualResetEventSlim();
        var recording = new FreeSpaceRecording(RecordingCandidates.FromMounts(["C:\\", "D:\\"]),
            _ => VolumeProbe.Measured(40 * GiB, 500 * GiB), () => Base.AddDays(60),
            measurement =>
            {
                if (measurement.VolumeRoot == slow)
                {
                    slowReached.Set();
                    Assert.True(releaseSlow.Wait(TimeSpan.FromSeconds(30)));
                }
                return store.RecordVolumeMeasurement(measurement);
            },
            priorityMount: onScreen, onOutcome: outcome => { outcomes.Enqueue(outcome); firstOutcome.Set(); });

        var running = recording.RunAsync();
        Assert.True(firstOutcome.Wait(TimeSpan.FromSeconds(30)));
        Assert.True(slowReached.Wait(TimeSpan.FromSeconds(30)));        // the slow drive is inside its write, not finished
        Assert.False(running.IsCompleted);
        var first = Assert.Single(outcomes);
        Assert.Equal((onScreen, DriveRecordStatus.Saved), (first.VolumeRoot, first.Status));
        Assert.Equal(before + 1, Count(store, onScreen));               // committed and readable now
        var view = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), onScreen);
        Assert.Equal(first.Saved!.SampleId, view.Latest!.SampleId);     // what the dashboard would draw
        long slowBefore = Count(store, slow);

        releaseSlow.Set();
        var result = await running;
        Assert.Equal((2, 2), (result.Attempted, result.SavedCount));
        Assert.Equal(["C:\\", "D:\\"], result.Outcomes.Select(outcome => outcome.VolumeRoot)); // reported in drive order, whatever finished first
        Assert.Equal(slowBefore + 1, Count(store, slow));
        Assert.Equal(before + 1, Count(store, onScreen));               // exactly one row per drive
    }

    /// <summary>R2: a slow drive that finally fails leaves the on-screen drive's one row and its own outcome.</summary>
    [Fact]
    public async Task ASlowDriveThatFailsDoesNotAffectTheDriveAlreadyStored()
    {
        var store = SeededHistory("slow-fails.db");
        using var release = new ManualResetEventSlim();
        using var cDone = new ManualResetEventSlim();
        var recording = new FreeSpaceRecording(RecordingCandidates.FromMounts(["D:\\", "C:\\"]), // the on-screen drive is last in the list
            _ => VolumeProbe.Measured(40 * GiB, 500 * GiB), () => Base.AddDays(61),
            measurement =>
            {
                if (measurement.VolumeRoot != "D:\\")
                    return store.RecordVolumeMeasurement(measurement);
                Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
                throw new IOException("the device is not ready");
            },
            priorityMount: "C:\\", onOutcome: outcome => { if (outcome.VolumeRoot == "C:\\") cDone.Set(); });
        var running = recording.RunAsync();
        Assert.True(cDone.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(27, Count(store, "C:\\"));
        release.Set();
        var result = await running;
        Assert.Equal([DriveRecordStatus.Failed, DriveRecordStatus.Saved], result.Outcomes.Select(outcome => outcome.Status));
        Assert.Equal((27L, 3L), (Count(store, "C:\\"), Count(store, "D:\\")));
        Assert.Equal("C: recorded at 00:00:00 · 40.00 GiB free · 1 of 2 drives saved. D: was not recorded (could not be saved: the device is not ready).",
            FreeSpaceRecorder.Describe(result, "C:\\", Invariant, TimeZoneInfo.Utc));
    }

    /// <summary>R2: when the selection moves during a recording, the newly selected drive may write at once.</summary>
    [Fact]
    public async Task ChangingTheOnScreenDriveLetsItWriteWithoutWaitingForTheFirstOne()
    {
        var store = SeededHistory("reprioritize.db");
        using var cProbing = new ManualResetEventSlim();
        using var releaseC = new ManualResetEventSlim();
        using var dDone = new ManualResetEventSlim();
        var recording = new FreeSpaceRecording(RecordingCandidates.FromMounts(["C:\\", "D:\\"]),
            mount =>
            {
                if (mount == "C:\\")
                {
                    cProbing.Set();
                    Assert.True(releaseC.Wait(TimeSpan.FromSeconds(30))); // the on-screen drive is slow to answer
                }
                return VolumeProbe.Measured(40 * GiB, 500 * GiB);
            },
            () => Base.AddDays(62), store.RecordVolumeMeasurement,
            priorityMount: "C:\\", onOutcome: outcome => { if (outcome.VolumeRoot == "D:\\") dDone.Set(); });
        var running = recording.RunAsync();
        Assert.True(cProbing.Wait(TimeSpan.FromSeconds(30)));
        Assert.False(dDone.Wait(TimeSpan.FromMilliseconds(300)));       // D: waits its turn behind the on-screen drive
        Assert.Equal(3, Count(store, "D:\\"));
        recording.Prioritize("D:\\");                                    // the user selects D:
        Assert.True(dDone.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal((26L, 4L), (Count(store, "C:\\"), Count(store, "D:\\")));
        releaseC.Set();
        var result = await running;
        Assert.Equal(2, result.SavedCount);
        Assert.Equal((27L, 4L), (Count(store, "C:\\"), Count(store, "D:\\")));
    }

    /// <summary>
    /// R4: the production profile-to-mount resolution. A drive that is not connected, or whose lookup
    /// throws, is named with its reason; the other drives are still recorded once each.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableEnrolledDrivesAreNamedAndNeverStopTheOthers(bool concurrent)
    {
        var store = SeededHistory($"profiles-{concurrent}.db");
        var enrolled = DateTimeOffset.MinValue;
        var profiles = new[]
        {
            new DriveProfile("System", DriveRole.System, null, "C:", "C:\\", enrolled),
            new DriveProfile("VolumeA", DriveRole.Extra, "\\\\?\\Volume{aaaa}\\|1|NTFS", "Fixture USB", "E:\\", enrolled),    // lookup throws, before D:
            new DriveProfile("Data", DriveRole.Data, null, "D:", "D:\\", enrolled),
            new DriveProfile("VolumeB", DriveRole.Extra, "\\\\?\\Volume{bbbb}\\|2|NTFS", "Fixture backup", "F:\\", enrolled), // not connected
            new DriveProfile("VolumeC", DriveRole.Extra, "\\\\?\\Volume{cccc}\\|3|NTFS", "Fixture twin", "G:\\", enrolled),   // resolves to D: again
            new DriveProfile("VolumeD", DriveRole.Extra, null, "No identity\r\nsecond line", "H:\\", enrolled),               // no volume identity
        };
        var lookups = new System.Collections.Concurrent.ConcurrentBag<string>();
        string? Find(string volumeId)
        {
            lookups.Add(volumeId);
            return volumeId switch
            {
                var id when id.Contains("aaaa") => throw new System.ComponentModel.Win32Exception(5),
                var id when id.Contains("bbbb") => null,
                var id when id.Contains("cccc") => "d:\\",
                _ => throw new InvalidOperationException("unexpected lookup"),
            };
        }
        var probed = new System.Collections.Concurrent.ConcurrentBag<string>();
        var recording = new FreeSpaceRecording(RecordingCandidates.FromProfiles(profiles, Find),
            mount => { probed.Add(mount.ToUpperInvariant()); return VolumeProbe.Measured(40 * GiB, 500 * GiB); },
            () => Base.AddDays(70), store.RecordVolumeMeasurement, priorityMount: "C:\\");
        var result = concurrent ? await recording.RunAsync() : recording.Run();

        Assert.Equal(3, lookups.Count);                                  // one lookup per identified added drive
        Assert.Equal(["C:\\", "D:\\"], probed.Order());                  // each connected drive probed once; old letters E: F: G: H: never used
        Assert.Equal((5, 2), (result.Attempted, result.SavedCount));     // the twin of D: is the same drive, not a sixth
        var byName = result.Outcomes.ToDictionary(outcome => outcome.VolumeRoot, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DriveRecordStatus.Saved, byName["C:\\"].Status);
        Assert.Equal(DriveRecordStatus.Saved, byName["D:\\"].Status);
        Assert.Equal((DriveRecordStatus.Unavailable, false), (byName["Fixture USB"].Status, byName["Fixture USB"].Located));
        Assert.StartsWith("could not be located: ", byName["Fixture USB"].Reason);
        Assert.Equal((DriveRecordStatus.Unavailable, "not connected", false),
            (byName["Fixture backup"].Status, byName["Fixture backup"].Reason, byName["Fixture backup"].Located));
        Assert.Equal("could not be located: the drive has no stored volume identity", byName["No identitysecond line"].Reason);
        Assert.Null(result.For("E:\\"));                                 // an unlocated drive never answers for its old letter
        Assert.Null(result.For("F:\\"));
        Assert.Equal((27L, 4L), (Count(store, "C:\\"), Count(store, "D:\\"))); // one row each, no duplicate for the twin
        foreach (string letter in new[] { "E:\\", "F:\\", "G:\\", "H:\\", "d:\\" })
            Assert.Equal(letter == "d:\\" ? 4 : 0, CountAnyCase(store, letter));   // nothing fabricated for unavailable drives

        string text = FreeSpaceRecorder.Describe(result, "C:\\", Invariant, TimeZoneInfo.Utc);
        Assert.StartsWith("C: recorded at 00:00:00 · 40.00 GiB free · 2 of 5 drives saved. Fixture USB was not recorded (unavailable: could not be located: ", text);
        Assert.Contains("Fixture backup was not recorded (unavailable: not connected).", text);
        Assert.DoesNotContain("D: ", text);                              // a saved secondary drive needs no line of its own
        Assert.DoesNotContain("E:", text);
    }

    private static long CountAnyCase(SqliteSnapshotRepository store, string volume)
    {
        using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM volume_measurements WHERE upper(volume_root)=upper($v);";
        command.Parameters.AddWithValue("$v", volume);
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void ProgressFeedbackLeadsWithTheSelectedDriveAndSaysWorkIsPending()
    {
        var c = new DriveRecordOutcome("C:\\", DriveRecordStatus.Saved, Stored("C:\\", 5, 10), null);
        var usb = new DriveRecordOutcome("Fixture USB", DriveRecordStatus.Unavailable, null, "not connected", Located: false);
        Assert.Equal("Recording free space…", FreeSpaceRecorder.DescribeProgress([], "C:\\", false, Invariant, TimeZoneInfo.Utc));
        Assert.Equal("C: recorded at 00:10:00 · 30.00 GiB free. Fixture USB was not recorded (unavailable: not connected). Still recording other drives…",
            FreeSpaceRecorder.DescribeProgress([usb, c], "c:\\", false, Invariant, TimeZoneInfo.Utc));
        Assert.Equal("C: recorded at 00:10:00 · 30.00 GiB free. A saved reading is not shown yet because history could not reload. Still recording other drives…",
            FreeSpaceRecorder.DescribeProgress([c], "C:\\", true, Invariant, TimeZoneInfo.Utc));
    }

    // ---- T03 review findings R5–R6 --------------------------------------------------------------

    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(10);

    private static DriveProfile Usb(string name, string enrolledMount, string tag)
    {
        string volumeId = $"\\\\?\\Volume{{{tag}}}\\|{tag}|NTFS";
        return new(DriveProfile.KeyFor(volumeId), DriveRole.Extra, volumeId, name, enrolledMount, DateTimeOffset.MinValue);
    }

    private static readonly DriveProfile SystemC = new("System", DriveRole.System, null, "C:", "C:\\", DateTimeOffset.MinValue);

    /// <summary>
    /// A recording over scripted profiles in which every lookup, probe and write can be held and observed.
    /// Nothing is timed: a test waits for a point to be reached, then releases it.
    /// </summary>
    private sealed class GatedRecording : IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ManualResetEventSlim> _events = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _held = new(StringComparer.OrdinalIgnoreCase);
        public System.Collections.Concurrent.ConcurrentQueue<string> Probed { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> Written { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<DriveRecordOutcome> Outcomes { get; } = new();
        public FreeSpaceRecording Recording { get; }
        public Task<RecordingResult> Running { get; private set; } = Task.FromResult(new RecordingResult([]));

        private int _writers;
        public int MaxConcurrentWrites;

        public GatedRecording(SqliteSnapshotRepository store, IEnumerable<DriveProfile> profiles, Func<string, string?> find, string? selected,
            IEnumerable<string> hold, Func<string, VolumeProbe>? probe = null, Func<string, string?>? writeError = null)
        {
            foreach (string point in hold)
                _held.Add(point);
            Recording = new FreeSpaceRecording(
                RecordingCandidates.FromProfiles(profiles, id => { Pass("resolve-" + id[11..15]); return find(id); }),
                mount =>
                {
                    Probed.Enqueue(mount);
                    Pass("probe-" + mount[..1]);
                    return probe?.Invoke(mount) ?? VolumeProbe.Measured(40 * GiB, 500 * GiB);
                },
                () => Base.AddDays(80),
                measurement =>
                {
                    // Counted for the whole time a drive holds the turn, including while it is held at its gate.
                    int now = Interlocked.Increment(ref _writers);
                    int seen;
                    while (now > (seen = Volatile.Read(ref MaxConcurrentWrites)) && Interlocked.CompareExchange(ref MaxConcurrentWrites, now, seen) != seen) { }
                    try
                    {
                        Pass("write-" + measurement.VolumeRoot[..1]);
                        if (writeError?.Invoke(measurement.VolumeRoot) is { } error)
                            throw new IOException(error);
                        Written.Enqueue(measurement.VolumeRoot);
                        return store.RecordVolumeMeasurement(measurement);
                    }
                    finally { Interlocked.Decrement(ref _writers); }
                },
                selected, outcome => { Outcomes.Enqueue(outcome); Event("done-" + outcome.VolumeRoot[..1]).Set(); })
            {
                // "ready-X": drive X has its reading and waits for its turn. "writing-X": it was given the turn.
                Trace = (stage, mount) => Event(stage + "-" + mount[..1] + ":reached").Set(),
            };
        }

        private ManualResetEventSlim Event(string name) => _events.GetOrAdd(name, _ => new ManualResetEventSlim());

        private void Pass(string point)
        {
            Event(point + ":reached").Set();
            if (_held.Contains(point))
                Assert.True(Event(point + ":release").Wait(TimeSpan.FromSeconds(60)), $"{point} was never released");
        }

        public void Start() => Running = Recording.RunAsync();
        public bool Reached(string point) => Event(point + ":reached").Wait(GateWait);
        public bool HasReached(string point) => Event(point + ":reached").IsSet;
        public bool Done(string letter) => Event("done-" + letter).Wait(GateWait);
        public void Release(params string[] points) { foreach (string point in points) Event(point + ":release").Set(); }

        public void Dispose()
        {
            foreach (string point in _held) // never leave a worker waiting, whatever the test did
                Event(point + ":release").Set();
            try { Running.Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
        }
    }

    /// <summary>
    /// R5: two enrolled drives whose letters were swapped since enrollment. E: is on screen. The drive now
    /// mounted at E: must reach its write while the drive that used to be E: is still held.
    /// </summary>
    [Fact]
    public async Task AReassignedLetterGivesPriorityToTheDriveNowAtThatLetter()
    {
        var store = SeededHistory("swapped.db");
        var a = Usb("USB A", "E:\\", "aaaa");   // enrolled as E:, now F:
        var b = Usb("USB B", "F:\\", "bbbb");   // enrolled as F:, now E:
        using var run = new GatedRecording(store, [a, b], id => id.Contains("aaaa") ? "F:\\" : "E:\\", "E:\\",
            ["probe-E", "probe-F", "write-E", "write-F"]);
        run.Start();
        Assert.True(run.Reached("probe-E"));
        Assert.True(run.Reached("probe-F"));
        run.Release("probe-E");
        Assert.True(run.Reached("write-E"), "the drive now at E: must reach its write while F: is held");
        Assert.False(run.HasReached("write-F"));
        run.Release("write-E");
        Assert.True(run.Done("E"));
        Assert.Equal((1L, 0L), (Count(store, "E:\\"), Count(store, "F:\\")));   // E: is stored; F: is still held
        Assert.False(run.Running.IsCompleted);
        var first = Assert.Single(run.Outcomes);
        Assert.Equal(("E:\\", DriveRecordStatus.Saved), (first.VolumeRoot, first.Status));
        Assert.Equal(first.Saved!.SampleId, FreeSpaceHistory.Build(store.ListVolumeMeasurements(), "E:\\").Latest!.SampleId);

        run.Release("probe-F", "write-F");
        var result = await run.Running;
        Assert.Equal((2, 2), (result.Attempted, result.SavedCount));
        Assert.Equal((1L, 1L), (Count(store, "E:\\"), Count(store, "F:\\")));   // exactly one row per drive
        Assert.Equal(["F:\\", "E:\\"], result.Outcomes.Select(outcome => outcome.VolumeRoot)); // reported in profile order
    }

    /// <summary>R5: a drive that moved to a letter no profile mentions still goes first when that letter is on screen.</summary>
    [Fact]
    public async Task ADriveAtALetterNoProfileMentionsStillGoesFirstWhenSelected()
    {
        var store = SeededHistory("moved.db");
        using var run = new GatedRecording(store, [SystemC, Usb("USB A", "E:\\", "aaaa")], _ => "G:\\", "G:\\", ["probe-G"]);
        run.Start();
        Assert.True(run.Reached("probe-G"));
        Assert.True(run.Reached("probe-C"));      // C: has answered and now waits for the drive on screen
        run.Release("probe-G");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["G:\\", "C:\\"], run.Written);
        Assert.Equal(2, result.SavedCount);
        Assert.DoesNotContain("E:\\", run.Probed);  // the enrolled letter is never used
    }

    /// <summary>R5: the selection moves to a drive whose lookup is still held. That drive writes first once it resolves.</summary>
    [Fact]
    public async Task ASelectionMadeDuringAHeldLookupIsHonouredWhenTheLookupFinishes()
    {
        var store = SeededHistory("held-lookup.db");
        using var run = new GatedRecording(store, [SystemC, Usb("USB A", "E:\\", "aaaa")], _ => "F:\\", "C:\\", ["resolve-aaaa", "probe-C"]);
        run.Start();
        Assert.True(run.Reached("resolve-aaaa"));
        Assert.True(run.Reached("probe-C"));
        run.Recording.Prioritize("F:\\");          // the user selects F: while its lookup is held
        run.Release("probe-C");
        run.Release("resolve-aaaa");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["F:\\", "C:\\"], run.Written);
        Assert.Equal(2, result.SavedCount);
    }

    /// <summary>R5: with several probes pending, the latest selection decides who writes first.</summary>
    [Fact]
    public async Task TheLatestSelectionWinsWhileSeveralProbesArePending()
    {
        var store = SeededHistory("several.db");
        var data = new DriveProfile("Data", DriveRole.Data, null, "D:", "D:\\", DateTimeOffset.MinValue);
        using var run = new GatedRecording(store, [SystemC, data, Usb("USB A", "E:\\", "aaaa")], _ => "E:\\", "C:\\", ["probe-C", "probe-D", "probe-E"]);
        run.Start();
        Assert.True(run.Reached("probe-C"));
        Assert.True(run.Reached("probe-D"));
        Assert.True(run.Reached("probe-E"));
        run.Recording.Prioritize("D:\\");
        run.Recording.Prioritize("E:\\");          // the last selection is E:
        run.Release("probe-C", "probe-D");
        run.Release("probe-E");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal("E:\\", run.Written.First());
        Assert.Equal(3, result.SavedCount);
        Assert.Equal((27L, 4L, 1L), (Count(store, "C:\\"), Count(store, "D:\\"), Count(store, "E:\\")));
    }

    /// <summary>R5: when the drive on screen cannot be found, cannot be measured or is not part of the request, the others still finish.</summary>
    [Theory]
    [InlineData("lookup fails")]
    [InlineData("not connected")]
    [InlineData("cannot be measured")]
    [InlineData("not enrolled")]
    public async Task TheOtherDrivesFinishWhenTheSelectedDriveCannotBeRecorded(string why)
    {
        var store = SeededHistory($"selected-{why.Replace(' ', '-')}.db");
        string? Find(string id) => why switch
        {
            "lookup fails" => throw new System.ComponentModel.Win32Exception(5),
            "not connected" => null,
            _ => "E:\\",
        };
        string selected = why == "not enrolled" ? "Z:\\" : "E:\\";
        using var run = new GatedRecording(store, [SystemC, Usb("USB A", "E:\\", "aaaa")], Find, selected, ["resolve-aaaa"],
            mount => mount == "E:\\" && why == "cannot be measured" ? VolumeProbe.NotMeasured("the device is not ready") : VolumeProbe.Measured(40 * GiB, 500 * GiB));
        run.Start();
        Assert.True(run.Reached("resolve-aaaa"));
        Assert.True(run.Reached("probe-C"));
        Assert.Empty(run.Written);                 // until the lookup answers, the held drive could still be the one on screen
        run.Release("resolve-aaaa");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(27, Count(store, "C:\\"));    // C: is recorded in every case
        Assert.Equal(why is "not enrolled" ? 2 : 1, result.SavedCount);
        Assert.Equal(2, result.Attempted);
        if (why is "lookup fails" or "not connected")
        {
            Assert.DoesNotContain("E:\\", run.Probed);   // an unverified letter is never probed
            Assert.Equal(0, Count(store, "E:\\"));
        }
    }

    /// <summary>R5: two profiles that resolve to the selected mount give one attempt, which still goes first.</summary>
    [Fact]
    public async Task DuplicateProfilesAtTheSelectedMountAreRecordedOnceAndFirst()
    {
        var store = SeededHistory("twin.db");
        using var run = new GatedRecording(store, [SystemC, Usb("USB A", "E:\\", "aaaa"), Usb("USB twin", "G:\\", "bbbb")],
            id => id.Contains("aaaa") ? "F:\\" : "f:\\", "F:\\", ["probe-F"]);
        run.Start();
        Assert.True(run.Reached("probe-F"));
        Assert.True(run.Reached("probe-C"));
        run.Release("probe-F");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["F:\\", "C:\\"], run.Written);
        Assert.Equal((2, 2), (result.Attempted, result.SavedCount));
        Assert.Equal((1L, 27L), (CountAnyCase(store, "F:\\"), Count(store, "C:\\")));
        Assert.Single(run.Probed, mount => mount == "F:\\");
    }

    /// <summary>R5: with nothing on screen, no drive waits for another.</summary>
    [Fact]
    public async Task WithNoSelectionNoDriveWaitsForAnother()
    {
        var store = SeededHistory("no-selection.db");
        using var run = new GatedRecording(store, [SystemC, Usb("USB A", "E:\\", "aaaa")], _ => "E:\\", null, ["probe-E"]);
        run.Start();
        Assert.True(run.Reached("probe-E"));
        Assert.True(run.Done("C"));                // C: finishes while E: is still held
        run.Release("probe-E");
        Assert.Equal(2, (await run.Running.WaitAsync(GateWait)).SavedCount);
    }

    // R6: the production loading path, through a real drives.json in a temporary folder.

    private string SettingsFolder(string name) => Directory.CreateDirectory(Path.Combine(_root.FullName, name)).FullName;

    private static string SettingsFile(string folder) => Path.Combine(folder, DriveProfileSet.FileName);

    /// <summary>Writes valid settings with the production writer: C:, D: and one enrolled USB drive last seen at E:.</summary>
    private static DriveProfile WriteValidSettings(string folder)
    {
        var usb = Usb("Fixture USB", "E:\\", "cccc");
        var data = new DriveProfile("Data", DriveRole.Data, null, "D:", "D:\\", DateTimeOffset.MinValue);
        new DriveProfileSet(DriveProfileSet.CurrentVersion, "test", [SystemC, data, usb]).Save(folder);
        return usb;
    }

    /// <summary>Every file in the folder by name (case-insensitive) with its exact bytes, so any file added, changed or removed shows up.</summary>
    private static Dictionary<string, string> Snapshot(string folder) =>
        new DirectoryInfo(folder).GetFiles().ToDictionary(file => file.Name, file => Convert.ToHexString(File.ReadAllBytes(file.FullName)), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AnAbsentSettingsFileGivesTheDefaultsWithoutAWarning()
    {
        string folder = SettingsFolder("absent");
        var load = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: true);
        Assert.Null(load.Failure);
        Assert.False(load.Limited);
        Assert.Null(load.Warning);
        Assert.Null(load.RecordingNote);
        Assert.Equal([("System", "C:\\"), ("Data", "D:\\")], load.Profiles.Select(profile => (profile.Key, profile.Mount)));
        Assert.Equal(["System"], DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: false).Profiles.Select(profile => profile.Key));
        Assert.Null(DriveProfileSource.Load(Path.Combine(folder, "missing-folder"), "C:\\", true).Failure);   // not even the folder exists yet
        Assert.Empty(Directory.GetFileSystemEntries(folder));                                                  // loading creates nothing
    }

    [Fact]
    public void ValidSettingsLoadEveryEnrolledDriveWithoutAWarning()
    {
        string folder = SettingsFolder("valid");
        var usb = WriteValidSettings(folder);
        var load = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: false); // the file decides, not the defaults
        Assert.Null(load.Failure);
        Assert.Null(load.Warning);
        Assert.Equal(["System", "Data", usb.Key], load.Profiles.Select(profile => profile.Key));
        Assert.Equal(usb.VolumeId, load.Profiles[2].VolumeId);
    }

    public static TheoryData<string, string> UnusableSettings => new()
    {
        { "missing identity", "An enrolled drive is missing its volume identity." },
        { "blank identity", "An enrolled drive is missing its volume identity." },
        { "malformed", "The DiskJanitor drive profiles are unreadable. Enrolled drives are paused." },
        { "empty file", "The DiskJanitor drive profiles are unreadable. Enrolled drives are paused." },
        { "unknown property", "The DiskJanitor drive profiles are unreadable. Enrolled drives are paused." },
        { "unsupported version", "Unsupported DiskJanitor drive profile version." },
        { "no profiles", "Unsupported DiskJanitor drive profile version." },
        { "wrong role", "A DiskJanitor drive profile has the wrong role." },
        { "bad mount", "A DiskJanitor drive profile is invalid." },
        { "duplicate key", "A DiskJanitor drive profile is invalid." },
        { "json null", "Empty drive profiles." },
    };

    /// <summary>
    /// R6: settings that exist but cannot be used are reported, never replaced by silent defaults. Nothing
    /// from the rejected file is trusted, and neither the file nor its backup is touched.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnusableSettings))]
    public void UnusableSettingsAreReportedAndNeverSilentlyReplacedByDefaults(string damage, string reason)
    {
        string folder = SettingsFolder("unusable-" + damage.Replace(' ', '-'));
        var usb = WriteValidSettings(folder);
        WriteValidSettings(folder);                                    // the second save keeps a verified backup
        string file = SettingsFile(folder);
        string valid = File.ReadAllText(file);
        string identity = System.Text.Json.JsonSerializer.Serialize(usb.VolumeId);
        Assert.Contains(identity, valid);
        File.WriteAllText(file, damage switch
        {
            "missing identity" => valid.Replace(identity, "null"),
            "blank identity" => valid.Replace(identity, "\"  \""),
            "malformed" => valid[..(valid.Length / 2)],
            "empty file" => "",
            "unknown property" => valid.Replace("\"version\"", "\"surprise\": 1, \"version\""),
            "unsupported version" => valid.Replace("\"version\": 1", "\"version\": 2"),
            "no profiles" => "{ \"version\": 1, \"migratedFrom\": null, \"profiles\": null }",
            "wrong role" => valid.Replace("\"role\": \"Extra\"", "\"role\": \"Data\""),
            "bad mount" => valid.Replace("\"E:\\\\\"", "\"E:\\\\Files\\\\\""),
            "duplicate key" => valid.Replace("\"key\": \"Data\"", "\"key\": \"System\""),
            "json null" => "null",
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        });
        Assert.NotEqual(valid, File.ReadAllText(file));                // the damage really was applied
        var before = Snapshot(folder);
        Assert.Contains(DriveProfileSet.FileName + ".bak", before.Keys);

        var load = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: true);

        Assert.Equal(reason, load.Failure);
        Assert.True(load.Limited);
        Assert.Equal([("System", "C:\\"), ("Data", "D:\\")], load.Profiles.Select(profile => (profile.Key, profile.Mount)));
        Assert.DoesNotContain(load.Profiles, profile => profile.Role == DriveRole.Extra || profile.Mount == "E:\\");  // nothing from the rejected file
        Assert.Equal($"Enrolled drive settings could not be loaded: {reason} Only C: and D: can be shown and recorded until drives.json can be read again. The settings file has not been changed.", load.Warning);
        Assert.Equal("Enrolled drives were not recorded: their settings could not be loaded. This recording covered only C: and D:.", load.RecordingNote);
        Assert.Equal("C:", DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: false).Scope);
        Assert.Equal(before, Snapshot(folder));                        // settings and backup byte-identical, nothing added

        // Recording under this load: the old letter E: is never probed, and the count is of what was really covered.
        var store = SeededHistory("unusable-" + damage.Replace(' ', '-') + ".db");
        var probed = new List<string>();
        var result = new FreeSpaceRecording(RecordingCandidates.FromProfiles(load.Profiles, _ => throw new InvalidOperationException("no lookup may happen")),
            mount => { probed.Add(mount); return VolumeProbe.Measured(40 * GiB, 500 * GiB); }, () => Base.AddDays(90), store.RecordVolumeMeasurement, "C:\\").Run();
        Assert.Equal(["C:\\", "D:\\"], probed);
        Assert.Equal((2, 2), (result.Attempted, result.SavedCount));
        Assert.Equal(0, Count(store, "E:\\"));
        Assert.Equal("C: recorded at 00:00:00 · 40.00 GiB free · 2 of 2 drives saved. " + load.RecordingNote,
            FreeSpaceRecorder.Describe(result, "C:\\", Invariant, TimeZoneInfo.Utc) + " " + load.RecordingNote);

        // Putting valid settings back clears the failure on the next load.
        File.WriteAllText(file, valid);
        var restored = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: true);
        Assert.Null(restored.Failure);
        Assert.Null(restored.Warning);
        Assert.Equal(usb.Key, restored.Profiles[^1].Key);
    }

    /// <summary>R6: a settings file that cannot be opened is a failure too, and loads again once it can be read.</summary>
    [Fact]
    public void SettingsThatCannotBeReadAreReportedUntilTheyCanBeReadAgain()
    {
        string folder = SettingsFolder("locked");
        var usb = WriteValidSettings(folder);
        var before = Snapshot(folder);
        using (File.Open(SettingsFile(folder), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // another program holds the file
        {
            var load = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: false);
            Assert.NotNull(load.Failure);
            Assert.Equal(["System"], load.Profiles.Select(profile => profile.Key));
            Assert.StartsWith("Enrolled drive settings could not be loaded: ", load.Warning);
            Assert.EndsWith(" Only C: can be shown and recorded until drives.json can be read again. The settings file has not been changed.", load.Warning);
            Assert.Equal("Enrolled drives were not recorded: their settings could not be loaded. This recording covered only C:.", load.RecordingNote);
        }
        var readable = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: false);
        Assert.Null(readable.Failure);
        Assert.Equal(usb.Key, readable.Profiles[^1].Key);
        Assert.Equal(before, Snapshot(folder));

        // A folder where the settings file should be is not "absent" either.
        string blocked = SettingsFolder("blocked");
        Directory.CreateDirectory(SettingsFile(blocked));
        Assert.NotNull(DriveProfileSource.Load(blocked, "C:\\", true).Failure);
    }

    /// <summary>R6: valid settings with a disconnected drive load cleanly; the drive is then named by the resolver, as before.</summary>
    [Fact]
    public void ValidSettingsWithADisconnectedDriveLoadCleanlyAndNameTheDrive()
    {
        string folder = SettingsFolder("disconnected");
        var usb = WriteValidSettings(folder);
        var load = DriveProfileSource.Load(folder, "C:\\", dataDrivePresent: true);
        Assert.Null(load.Failure);
        var store = SeededHistory("disconnected.db");
        var looked = new List<string>();
        var probed = new List<string>();
        var result = new FreeSpaceRecording(RecordingCandidates.FromProfiles(load.Profiles, id => { looked.Add(id); return null; }),
            mount => { probed.Add(mount); return VolumeProbe.Measured(40 * GiB, 500 * GiB); }, () => Base.AddDays(91), store.RecordVolumeMeasurement, "C:\\").Run();
        Assert.Equal([usb.VolumeId!], looked);
        Assert.Equal(["C:\\", "D:\\"], probed);                         // the letter stored at enrollment is not probed
        Assert.Equal((3, 2), (result.Attempted, result.SavedCount));
        Assert.Equal("C: recorded at 00:00:00 · 40.00 GiB free · 2 of 3 drives saved. Fixture USB was not recorded (unavailable: not connected).",
            FreeSpaceRecorder.Describe(result, "C:\\", Invariant, TimeZoneInfo.Utc));
        Assert.Equal(0, Count(store, "E:\\"));
    }

    // ---- T03 review finding R8: the latest selection decides who gets the next write ---------------

    /// <summary>Drives that are each their own profile, found at their own letter: E:, F:, G: ...</summary>
    private static (DriveProfile[] Profiles, Func<string, string?> Find) Drives(params char[] letters) =>
        (letters.Select(letter => Usb("USB " + letter, letter + ":\\", new string(char.ToLowerInvariant(letter), 4))).ToArray(),
            id => char.ToUpperInvariant(id[11]) + ":\\");

    private static void AssertEachWrittenOnce(GatedRecording run, SqliteSnapshotRepository store, RecordingResult result, params char[] letters)
    {
        Assert.Equal(1, run.MaxConcurrentWrites);                        // writes never overlap
        Assert.Equal(letters.Length, result.SavedCount);
        Assert.Equal(letters.Length, run.Written.Count);                 // nobody wrote twice
        foreach (char letter in letters)
            Assert.Equal(1, Count(store, letter + ":\\"));
    }

    /// <summary>
    /// R8, the review's sequence. E: is on screen and finishes. F: is inside its write. G: becomes ready and
    /// waits behind F:. Only then is Z: selected, and Z: becomes ready too. When F: finishes, the next write
    /// must go to Z:, although G: has been waiting longer.
    /// </summary>
    [Fact]
    public async Task ADriveSelectedAfterAnotherWasQueuedStillGetsTheNextWrite()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "queued.db"));
        var (profiles, find) = Drives('E', 'F', 'G', 'Z');
        using var run = new GatedRecording(store, profiles, find, "E:\\", ["write-F", "probe-G", "write-G", "probe-Z", "write-Z"]);
        run.Start();
        Assert.True(run.Done("E"));                    // the drive on screen is stored
        Assert.True(run.Reached("write-F"));           // F: holds the turn
        Assert.True(run.Reached("probe-G"));
        Assert.True(run.Reached("probe-Z"));
        run.Release("probe-G");
        Assert.True(run.Reached("ready-G"));           // G: waits behind F:
        run.Recording.Prioritize("Z:\\");              // the user selects Z:
        run.Release("probe-Z");
        Assert.True(run.Reached("ready-Z"));           // Z: waits too, after G:
        run.Release("write-F");
        Assert.True(run.Reached("write-Z"), "the newly selected drive must get the next write");
        Assert.False(run.HasReached("writing-G"));     // G: has not been given the turn
        Assert.Equal(0, Count(store, "G:\\"));
        run.Release("write-Z");
        Assert.True(run.Done("Z"));
        Assert.Equal((1L, 0L), (Count(store, "Z:\\"), Count(store, "G:\\")));
        var latest = FreeSpaceHistory.Build(store.ListVolumeMeasurements(), "Z:\\").Latest!;
        Assert.Equal(run.Outcomes.Single(outcome => outcome.VolumeRoot == "Z:\\").Saved!.SampleId, latest.SampleId);
        Assert.False(run.Running.IsCompleted);         // G: is still to come
        Assert.True(run.Reached("write-G"));
        run.Release("write-G");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["E:\\", "F:\\", "Z:\\", "G:\\"], run.Written);
        AssertEachWrittenOnce(run, store, result, 'E', 'F', 'G', 'Z');
    }

    /// <summary>R8: with several drives already waiting, the last of several quick selections decides, then the rest follow in order.</summary>
    [Fact]
    public async Task TheLastOfSeveralSelectionsDecidesAmongDrivesAlreadyWaiting()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "several-queued.db"));
        var (profiles, find) = Drives('F', 'G', 'H', 'Z');
        using var run = new GatedRecording(store, profiles, find, null, ["write-F", "probe-G", "probe-H", "probe-Z"]);
        run.Start();
        Assert.True(run.Reached("write-F"));           // with nothing selected F: takes the turn and is held in it
        foreach (string probe in new[] { "probe-G", "probe-H", "probe-Z" })
            Assert.True(run.Reached(probe));
        run.Release("probe-G", "probe-H", "probe-Z");
        foreach (string ready in new[] { "ready-G", "ready-H", "ready-Z" })
            Assert.True(run.Reached(ready));           // all three wait behind F:
        foreach (string selection in new[] { "G:\\", "Z:\\", "F:\\", "G:\\", "H:\\" })
            run.Recording.Prioritize(selection);       // the user ends on H:
        run.Release("write-F");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["F:\\", "H:\\", "G:\\", "Z:\\"], run.Written);   // H: first, then the others in drive order
        AssertEachWrittenOnce(run, store, result, 'F', 'G', 'H', 'Z');
    }

    /// <summary>R8: going back to a drive that has already finished holds nobody; the waiting drives follow in drive order.</summary>
    [Fact]
    public async Task SelectingADriveThatHasAlreadyFinishedHoldsNobody()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "back.db"));
        var (profiles, find) = Drives('E', 'F', 'G', 'Z');
        using var run = new GatedRecording(store, profiles, find, "E:\\", ["write-F", "probe-G", "probe-Z"]);
        run.Start();
        Assert.True(run.Done("E"));
        Assert.True(run.Reached("write-F"));
        run.Release("probe-G", "probe-Z");
        Assert.True(run.Reached("ready-G"));
        Assert.True(run.Reached("ready-Z"));
        run.Recording.Prioritize("Z:\\");
        run.Recording.Prioritize("E:\\");              // back to E:, which finished long ago
        run.Release("write-F");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["E:\\", "F:\\", "G:\\", "Z:\\"], run.Written);
        AssertEachWrittenOnce(run, store, result, 'E', 'F', 'G', 'Z');
    }

    /// <summary>
    /// R8: the selection moves to a drive that then turns out to be unavailable, or whose lookup fails, or
    /// that is not there at all, or to nothing. The drive that was waiting writes once that is known, never before.
    /// </summary>
    [Theory]
    [InlineData("cannot be measured")]
    [InlineData("lookup fails")]
    [InlineData("not connected")]
    [InlineData("nothing selected")]
    public async Task AWaitingDriveFollowsASelectionThatCannotBeRecorded(string why)
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, $"queued-{why.Replace(' ', '-')}.db"));
        var (profiles, find) = Drives('F', 'G', 'Z');
        string? Find(string id) => !id.Contains("zzzz") ? find(id) : why switch
        {
            "lookup fails" => throw new System.ComponentModel.Win32Exception(5),
            "not connected" => null,
            _ => "Z:\\",
        };
        using var run = new GatedRecording(store, profiles, Find, "F:\\", ["write-F", "probe-G", "resolve-zzzz", "probe-Z"],
            mount => mount == "Z:\\" && why == "cannot be measured" ? VolumeProbe.NotMeasured("the device is not ready") : VolumeProbe.Measured(40 * GiB, 500 * GiB));
        run.Start();
        Assert.True(run.Reached("write-F"));
        Assert.True(run.Reached("resolve-zzzz"));
        run.Release("probe-G");
        Assert.True(run.Reached("ready-G"));           // G: waits behind F:
        run.Recording.Prioritize(why == "nothing selected" ? null : "Z:\\");
        run.Release("write-F");
        Assert.True(run.Done("F"));
        if (why == "nothing selected")
            Assert.True(run.Done("G"));                // nothing is on screen, so G: need not wait for Z:
        else
            Assert.False(run.HasReached("writing-G")); // Z: could still be the drive on screen
        run.Release("resolve-zzzz", "probe-Z");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal((1L, 1L), (Count(store, "F:\\"), Count(store, "G:\\")));
        Assert.Equal(1, run.MaxConcurrentWrites);
        Assert.Equal(3, result.Attempted);
        Assert.Equal(why == "nothing selected" ? 3 : 2, result.SavedCount);
        if (why != "nothing selected")
        {
            Assert.Equal(0, Count(store, "Z:\\"));
            var order = run.Outcomes.ToList();
            Assert.True(order.FindIndex(outcome => outcome.Status == DriveRecordStatus.Unavailable) < order.FindIndex(outcome => outcome.VolumeRoot == "G:\\"),
                "G: wrote before the selected drive's outcome was known");
        }
    }

    /// <summary>R8: when the drive holding the turn fails its write, the turn still passes to the selected drive, then to the rest.</summary>
    [Fact]
    public async Task AFailedWriteStillPassesTheTurnToTheSelectedDrive()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "writer-fails.db"));
        var (profiles, find) = Drives('F', 'G', 'Z');
        using var run = new GatedRecording(store, profiles, find, null, ["write-F", "probe-G", "probe-Z"],
            writeError: mount => mount == "F:\\" ? "database is locked" : null);
        run.Start();
        Assert.True(run.Reached("write-F"));
        run.Release("probe-G", "probe-Z");
        Assert.True(run.Reached("ready-G"));
        Assert.True(run.Reached("ready-Z"));
        run.Recording.Prioritize("Z:\\");
        run.Release("write-F");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["Z:\\", "G:\\"], run.Written);
        Assert.Equal((3, 2), (result.Attempted, result.SavedCount));
        Assert.Equal(DriveRecordStatus.Failed, result.For("F:\\")!.Status);
        Assert.Equal((0L, 1L, 1L), (Count(store, "F:\\"), Count(store, "G:\\"), Count(store, "Z:\\")));
        Assert.Equal(1, run.MaxConcurrentWrites);
    }

    /// <summary>R8: two profiles at the newly selected mount still give one write, and it is the next one.</summary>
    [Fact]
    public async Task DuplicateProfilesAtTheNewlySelectedMountGetTheNextWriteOnce()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "queued-twin.db"));
        var (profiles, find) = Drives('F', 'G', 'Z');
        var twin = Usb("USB twin", "Q:\\", "tttt");
        using var run = new GatedRecording(store, [.. profiles, twin], id => id.Contains("tttt") ? "z:\\" : find(id), null, ["write-F", "probe-G", "probe-Z"]);
        run.Start();
        Assert.True(run.Reached("write-F"));
        run.Release("probe-G");
        Assert.True(run.Reached("ready-G"));
        run.Recording.Prioritize("z:");                // spelled differently from the stored root
        run.Release("probe-Z");
        Assert.True(run.Reached("ready-Z"));
        run.Release("write-F");
        var result = await run.Running.WaitAsync(GateWait);
        Assert.Equal(["F:\\", "Z:\\", "G:\\"], run.Written);
        Assert.Equal((3, 3), (result.Attempted, result.SavedCount));
        Assert.Equal(1, CountAnyCase(store, "Z:\\"));
        Assert.Single(run.Probed, mount => mount == "Z:\\");
        Assert.DoesNotContain("Q:\\", run.Probed);
        Assert.Equal(1, run.MaxConcurrentWrites);
    }

    /// <summary>
    /// R8: no deadlock, starvation or lost wake-up. Many requests, each with eight drives, random slow, failing
    /// and missing drives and a second thread changing the selection the whole time. Every request must finish,
    /// write each recordable drive exactly once and never let two writes overlap.
    /// </summary>
    [Fact]
    public async Task EveryDriveIsWrittenOnceHoweverTheSelectionMoves()
    {
        var store = new SqliteSnapshotRepository(Path.Combine(_root.FullName, "storm.db"));
        char[] letters = ['E', 'F', 'G', 'H', 'I', 'J', 'K', 'L'];
        string[] selections = [.. letters.Select(letter => letter + ":\\"), "Z:\\"];
        var (profiles, find) = Drives(letters);
        var random = new Random(20261221);
        long expected = 0;
        for (int round = 0; round < 150; round++)
        {
            char missing = letters[random.Next(letters.Length)];
            char failing = letters[random.Next(letters.Length)];
            int seed = random.Next();
            int writers = 0, overlap = 0;
            var written = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var recording = new FreeSpaceRecording(
                RecordingCandidates.FromProfiles(profiles, id => { var mount = find(id)!; Thread.SpinWait(seed % 2000); return mount[0] == missing ? null : mount; }),
                mount => { if (mount[0] % 3 == seed % 3) Thread.Yield(); return VolumeProbe.Measured(40 * GiB, 500 * GiB); },
                () => Base.AddDays(100).AddSeconds(round),
                measurement =>
                {
                    if (Interlocked.Increment(ref writers) > 1) Interlocked.Exchange(ref overlap, 1);
                    try
                    {
                        if (measurement.VolumeRoot[0] == failing) throw new IOException("disk I/O error");
                        written.Enqueue(measurement.VolumeRoot);
                        return store.RecordVolumeMeasurement(measurement);
                    }
                    finally { Interlocked.Decrement(ref writers); }
                },
                selections[random.Next(selections.Length)]);
            using var stop = new CancellationTokenSource();
            var chooser = Task.Run(() =>
            {
                var choose = new Random(seed);
                while (!stop.IsCancellationRequested)
                {
                    recording.Prioritize(choose.Next(10) == 0 ? null : selections[choose.Next(selections.Length)]);
                    Thread.Yield(); // thousands of changes per request, without monopolising the lock on a busy machine
                }
            });
            RecordingResult result;
            try { result = await recording.RunAsync().WaitAsync(TimeSpan.FromSeconds(60)); } // a deadlock or lost wake-up fails here
            finally
            {
                stop.Cancel();
                await chooser;
            }
            int recordable = letters.Count(letter => letter != missing && letter != failing);
            Assert.Equal(0, overlap);
            Assert.Equal(letters.Length, result.Attempted);
            Assert.Equal(recordable, result.SavedCount);
            Assert.Equal(recordable, written.Count);
            Assert.Equal(recordable, written.Distinct().Count());
            expected += recordable;
        }
        Assert.Equal(expected, letters.Sum(letter => Count(store, letter + ":\\")));
    }
}
