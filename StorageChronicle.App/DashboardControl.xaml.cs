using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// The opening overview. Each panel loads on its own from stored evidence; a failing panel shows its
/// own message and never blocks the others. Obsolete loads are cancelled and their results ignored.
/// Nothing here scans, previews, cleans, compares or asks for elevation.
/// <para>
/// Free-space history has one path to the screen: <see cref="ApplyHistory"/> builds one immutable view
/// and <see cref="ShowHistory"/> renders the summary, latest reading, table and chart from it. It runs
/// after every successful read, whether or not the drive selection changed. Only Record free space now
/// inserts a reading; refreshing, retrying the display, navigating and resizing are read-only.
/// </para>
/// <para>
/// Recording works on every drive independently (<see cref="FreeSpaceRecording"/>). Each committed
/// reading is shown as soon as it is stored, so a slow drive never delays the drive on screen. A
/// committed reading stays "saved, not shown" until a read that started after its commit contains
/// that row (<see cref="SavedReadingTracker"/>); reads that started earlier are ignored.
/// </para>
/// </summary>
public partial class DashboardControl : UserControl
{
    private SqliteSnapshotRepository? _repository;
    private CancellationTokenSource? _refresh;
    private int _version;
    private IReadOnlyList<VolumeMeasurement> _measurements = [];
    private FreeSpaceHistoryView _history = FreeSpaceHistoryView.Empty;
    private readonly SavedReadingTracker _saves = new();
    private readonly List<SavedReading> _recovered = [];
    private ActiveRecording? _active;
    private FinishedRecording? _last;
    private string? _historyReadError;
    private bool _rebinding;
    private bool _historyRefreshQueued;
    private int _viewVersion;
    private int _feedbackSequence;
    private int _attempts;
    private int _readsStarted, _readsApplied, _readsIgnored, _readsFailed;
    private long _driveSettingsLoads, _driveSettingsShown;
    private ComparablePair? _pair;

    private enum HistoryRead { Refresh, AfterRecord, Retry }

    /// <summary>One recording request while it runs: what has finished so far and the reads its commits started.</summary>
    private sealed class ActiveRecording(int attempt)
    {
        public int Attempt { get; } = attempt;
        public Stopwatch Watch { get; } = Stopwatch.StartNew();
        public HashSet<DriveRecordOutcome> Seen { get; } = new(ReferenceEqualityComparer.Instance);
        public List<DriveRecordOutcome> Finished { get; } = [];
        public List<Task> Reloads { get; } = [];
        public List<string> Shown { get; } = [];
        public FreeSpaceRecording? Work { get; set; }
        public RecordingStep? Step { get; set; }
        public string? CoverageNote { get; set; }
        public long? SelectedShownMs { get; set; }
        public long? LastShownMs { get; set; }
        public bool Completed { get; set; }
    }

    /// <summary>The latest finished request. <see cref="Selected"/> is fixed so later re-rendering cannot reword it.</summary>
    /// <summary><see cref="CoverageNote"/> says which drives the request could not cover; it is part of the result, not a detail.</summary>
    private sealed record FinishedRecording(int Attempt, RecordingResult? Result, string? Failure, string? Selected, long? DisplayMs, string? CoverageNote);

    public DashboardControl()
    {
        InitializeComponent();
        // A chart that was hidden or had no size when its history changed draws the newest state once it is visible.
        ChartCanvas.IsVisibleChanged += (_, e) => { if (e.NewValue is true) DrawChart(); };
    }

    public event EventHandler<string>? OpenDriveRequested;
    public event EventHandler<(long Baseline, long Current)>? CompareRequested;
    public event EventHandler? OpenManagerRequested;

    internal void Attach(SqliteSnapshotRepository? repository) => _repository = repository;

    internal void ShowDatabaseError(string message)
    {
        GrowthText.Text = ActivityText.Text = StorageText.Text = SeriesText.Text = "Snapshot database unavailable: " + message;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    /// <summary>
    /// Asks for a read-only history reload after stored history changed elsewhere (a saved snapshot or
    /// removed history). Requests made in the same dispatcher turn are combined into one read.
    /// </summary>
    internal void RequestHistoryRefresh()
    {
        if (_repository is null || _historyRefreshQueued) return;
        _historyRefreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            _historyRefreshQueued = false;
            await ReloadHistoryAsync(HistoryRead.Refresh);
        }));
    }

    /// <summary>Rereads stored evidence. Never records, scans or cleans.</summary>
    internal async Task RefreshAsync(bool includeHistory = true)
    {
        _refresh?.Cancel();
        _refresh = new CancellationTokenSource();
        var token = _refresh.Token;
        int version = ++_version;
        bool Current() => version == _version && !token.IsCancellationRequested;
        DashboardStatusText.Text = "Reading stored evidence…";
        var janitor = TryJanitor();
        var store = _repository;

        var drives = LoadPanel(async () =>
        {
            if (janitor is null) { DrivesList.ItemsSource = null; return; }
            long settingsLoad = ++_driveSettingsLoads;
            var load = await Task.Run(() => DashboardData.Drives(janitor), token);
            ShowDriveSettings(settingsLoad, load);
            var now = DateTime.UtcNow;
            var cards = await Task.Run(() => load.Profiles.Select(profile => DashboardData.LoadDrive(profile, janitor, now)).ToList(), token);
            if (Current()) DrivesList.ItemsSource = cards;
        }, message =>
        {
            // An obsolete refresh must not replace a newer refresh's drives or status.
            if (!Current()) return;
            DrivesList.ItemsSource = null;
            DashboardStatusText.Text = "Drives unavailable: " + message;
        });

        // History has its own ordering (see HistoryLoadTracker), so a read that belongs to an older
        // refresh can never replace readings shown by a newer read or by a recording.
        Task history = includeHistory ? ReloadHistoryAsync(HistoryRead.Refresh, token) : Task.CompletedTask;

        var growth = LoadPanel(async () =>
        {
            if (store is null) return;
            var pairs = await Task.Run(store.LatestComparablePairs, token);
            if (!Current()) return;
            _pair = pairs.FirstOrDefault();
            ComparePairButton.Visibility = Visibility.Collapsed;
            GrowthGrid.ItemsSource = null;
            if (_pair is not { } pair)
            {
                GrowthText.Text = "Take two snapshots of the same folder to see which folders grew.";
                return;
            }
            string coverage = pair.BaselineErrors + pair.CurrentErrors == 0 ? "no read errors" : $"{pair.BaselineErrors + pair.CurrentErrors:N0} read errors, so totals may be incomplete";
            string label = $"{pair.RootPath} · snapshot #{pair.BaselineId} ({pair.BaselineUtc.ToLocalTime():g}) → #{pair.CurrentId} ({pair.CurrentUtc.ToLocalTime():g}) · {coverage}.";
            if (pair.ComparisonId is not { } comparison || !pair.HasFolderSummary)
            {
                GrowthText.Text = label + " This pair has not been compared yet.";
                ComparePairButton.Content = $"Compare #{pair.BaselineId} → #{pair.CurrentId}…";
                ComparePairButton.Visibility = Visibility.Visible;
                return;
            }
            var page = await Task.Run(() => store.ReadFolderPage(comparison, 0, 200, true), token);
            if (!Current()) return;
            var top = DashboardSummary.TopGrowth(page.Folders, 8);
            GrowthText.Text = label + " Folders below never overlap, so their growth can be read separately.";
            GrowthGrid.ItemsSource = top.Select(folder => new GrowthRow(folder.FolderPath, "+" + DashboardData.Format(folder.KnownNetDeltaBytes),
                folder.UnknownGroups > 0 ? $"{folder.UnknownGroups:N0} changes of unknown size" : "")).ToList();
            if (top.Count == 0) GrowthText.Text = label + " No folder grew.";
        }, message => { if (Current()) GrowthText.Text = "Folder growth unavailable: " + message; });

        var activity = LoadPanel(async () =>
        {
            if (store is null) return;
            var latest = await Task.Run(store.LatestSnapshot, token);
            if (!Current()) return;
            ActivityText.Text = latest is null
                ? "No snapshot has been taken yet."
                : $"Last snapshot: #{latest.Id} of {latest.RootPath} at {latest.FinishedUtc.ToLocalTime():g} · {latest.FileCount:N0} files" +
                  (latest.ErrorCount > 0 ? $" · {latest.ErrorCount:N0} read errors" : "") + ". Cleanup history is shown on each drive above.";
        }, message => { if (Current()) ActivityText.Text = "Recent activity unavailable: " + message; });

        var storage = LoadPanel(async () =>
        {
            if (store is null) return;
            var size = await Task.Run(store.MeasureStorage, token);
            if (!Current()) return;
            StorageText.Text = $"{store.DatabasePath}\nDatabase {Mib(size.DatabaseBytes)}" +
                (size.WalBytes + size.JournalBytes > 0 ? $" · sidecar files {Mib(size.WalBytes + size.JournalBytes)}" : "") +
                $" · {Mib(size.ReusableBytes)} reusable inside the file. Manage history and compaction in Snapshot manager; never delete the live database.";
        }, message => { if (Current()) StorageText.Text = "Database storage unavailable: " + message; });

        await Task.WhenAll(drives, history, growth, activity, storage);
        if (Current())
            DashboardStatusText.Text = $"Updated {DateTime.Now:t} from stored evidence. Nothing was scanned or cleaned.";
    }

    /// <summary>
    /// Shows or clears the warning that enrolled drive settings could not be loaded. Only a settings load
    /// changes it, and only a newer load than the one shown, so refreshing other panels, a failed panel or
    /// an older load that finishes late can neither erase nor resurrect it.
    /// </summary>
    private void ShowDriveSettings(long loadId, DriveProfileLoad load)
    {
        if (loadId <= _driveSettingsShown)
            return;
        _driveSettingsShown = loadId;
        string warning = load.Warning ?? "";
        bool changed = warning != DriveSettingsWarningText.Text;
        DriveSettingsWarningText.Text = warning;
        DriveSettingsWarningText.Visibility = warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // On the always-visible status line, because a collapsed warning is absent from the automation tree.
        AutomationProperties.SetItemStatus(DashboardStatusText, FormattableString.Invariant(
            $"settings={(load.Limited ? "failed" : "loaded")};load={loadId};drives={load.Profiles.Count}"));
        if (changed && warning.Length > 0)
            Announcer.Announce(DriveSettingsWarningText);
    }

    private static string Mib(long bytes) => (bytes / 1048576d).ToString("N1") + " MiB";

    private static JanitorEnvironment? TryJanitor()
    {
        try { return JanitorEnvironment.Current; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static async Task LoadPanel(Func<Task> load, Action<string> fail)
    {
        try { await load(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            fail(ex.Message);
        }
    }

    private static bool IsLoadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
        or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception;

    // ---- Free-space history: read, apply, render ------------------------------------------------

    /// <summary>
    /// Reads stored history off the UI thread and shows it. It never writes: Retry display and Refresh
    /// both end up here. A read that started before the latest commit is ignored whether it succeeds
    /// or fails, so it can neither replace newer readings nor clear or raise a warning.
    /// </summary>
    private async Task ReloadHistoryAsync(HistoryRead kind, CancellationToken token = default, string? fixtureError = null)
    {
        if (_repository is not { } store)
            return;
        long id = _saves.Loads.Begin();
        _readsStarted++;
        var janitor = TryJanitor();
        try
        {
            var measurements = await Task.Run(() => ReadHistory(store, janitor, kind, fixtureError), token);
            if (!_saves.Loads.TryApply(id))
            {
                _readsIgnored++; // newer readings are shown, or a reading was committed after this read began
                return;
            }
            _readsApplied++;
            ApplyHistory(measurements);
            var confirmation = _saves.ReadApplied(measurements);
            _recovered.AddRange(confirmation.Recovered);
            if (_active is { } active && confirmation.Shown.Count > 0)
            {
                active.Shown.AddRange(confirmation.Shown.Select(reading => reading.Measurement.SampleId!));
                active.LastShownMs = active.Watch.ElapsedMilliseconds;
                if (confirmation.Shown.Any(reading => reading.Attempt == active.Attempt &&
                    string.Equals(reading.Measurement.VolumeRoot, SeriesChoice.SelectedItem as string, StringComparison.OrdinalIgnoreCase)))
                    active.SelectedShownMs ??= active.LastShownMs;
            }
            _historyReadError = null;
            HistoryStateChanged();
        }
        catch (OperationCanceledException)
        {
            _readsIgnored++;
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            if (!_saves.Loads.ShouldReportFailure(id))
            {
                _readsIgnored++; // a stale failure never hides newer readings, their feedback or a pending warning
                return;
            }
            _readsFailed++;
            _saves.ReadFailed();
            _historyReadError = ex.Message;
            HistoryStateChanged();
        }
        finally
        {
            // Lets an observer see that a read's result has been handled, including one that was ignored.
            AutomationProperties.SetItemStatus(SeriesText, FormattableString.Invariant(
                $"started={_readsStarted};settled={_readsApplied + _readsIgnored + _readsFailed};applied={_readsApplied};ignored={_readsIgnored};failed={_readsFailed}"));
        }
    }

    private static IReadOnlyList<VolumeMeasurement> ReadHistory(SqliteSnapshotRepository store, JanitorEnvironment? janitor, HistoryRead kind, string? fixtureError)
    {
        var fixture = DashboardFixture.Load(janitor); // sandbox only; null for the installed app
        if (fixture is not null && fixtureError is not null)
            throw new IOException(fixtureError);
        var measurements = store.ListVolumeMeasurements();
        if (kind == HistoryRead.Refresh && fixture is not null)
        {
            if (fixture.RefreshReadDelayMs > 0)
                Thread.Sleep(fixture.RefreshReadDelayMs); // deliver an already-read result late
            fixture.HoldRefreshRead();
        }
        return measurements;
    }

    /// <summary>
    /// The single way history reaches the screen. Updates the cached readings, reconciles the drive
    /// list while keeping the current selection, then builds and renders the view once, even when
    /// the selected drive and the drive list are unchanged.
    /// </summary>
    private void ApplyHistory(IReadOnlyList<VolumeMeasurement> measurements)
    {
        _measurements = measurements;
        var view = FreeSpaceHistory.Build(measurements, SeriesChoice.SelectedItem as string);
        _rebinding = true; // selection callbacks during rebinding would render a half-updated state
        try
        {
            if (SeriesChoice.ItemsSource is not IReadOnlyList<string> shown || !shown.SequenceEqual(view.Drives, StringComparer.Ordinal))
                SeriesChoice.ItemsSource = view.Drives;
            if (!Equals(SeriesChoice.SelectedItem, view.SelectedDrive))
                SeriesChoice.SelectedItem = view.SelectedDrive;
        }
        finally { _rebinding = false; }
        ShowHistory(view);
    }

    private void SeriesChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebinding)
            return;
        ShowHistory(FreeSpaceHistory.Build(_measurements, SeriesChoice.SelectedItem as string));
        if (_active is { } active)
        {
            // The drive now on screen no longer waits behind the drive that was selected at the start.
            active.Work?.Prioritize(SeriesChoice.SelectedItem as string);
            RenderFeedback();
        }
    }

    /// <summary>Renders the summary, latest reading, table and chart from one view.</summary>
    private void ShowHistory(FreeSpaceHistoryView view)
    {
        _history = view;
        _viewVersion++;
        var series = view.Series;
        var tableScroll = FindDescendant<ScrollViewer>(SeriesGrid);
        double offset = tableScroll?.VerticalOffset ?? 0;
        SeriesGrid.ItemsSource = series is null ? null : DashboardData.Rows(view);
        if (tableScroll is not null && offset > 0) // keep the reader's place in the table
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => tableScroll.ScrollToVerticalOffset(offset)));
        AutomationProperties.SetItemStatus(SeriesGrid, FormattableString.Invariant(
            $"view={_viewVersion};drive={view.SelectedDrive};rows={view.ReadingCount};first={view.Latest?.SampleId}"));
        SeriesText.Text = series is null || series.Points.Count == 0
            ? "No free-space readings yet. Readings come from snapshots and from Record free space now."
            : $"{series.Points.Count:N0} reading(s) of {series.VolumeRoot.TrimEnd('\\')}, from snapshots and recorded readings. " +
              (series.CanDrawLine ? "Lines connect consecutive readings; breaks mark long gaps without data." : "Too few readings to show a trend; points are single readings.") +
              (series.MissingMeasurements > 0 ? $" {series.MissingMeasurements:N0} snapshot reading(s) were not measured and are omitted." : "");
        LatestReadingText.Text = view.Latest is { } latest
            ? $"Latest reading: {DashboardData.Format(latest.FreeBytes)} free · {DashboardData.LocalTime(latest.ObservedUtc)} · {latest.Source}"
            : "";
        LatestReadingText.Visibility = view.Latest is null ? Visibility.Collapsed : Visibility.Visible;
        DrawChart();
    }

    /// <summary>
    /// After a current read was shown or failed: the notice, the retry action and the recording feedback
    /// are all derived again from what is committed, what is shown and which attempt stored it.
    /// </summary>
    private void HistoryStateChanged(bool recordingFinished = false)
    {
        bool unshown = _saves.NeedsRetry;
        if (_historyReadError is { } error && !unshown)
        {
            HistoryNoticeText.Text = $"History could not be read ({error}). " +
                (_history.ReadingCount > 0 ? "The readings shown are from the last successful read. " : "") +
                "Retry display reads the stored history again and records nothing.";
            HistoryNoticeText.Visibility = Visibility.Visible;
        }
        else
            HistoryNoticeText.Visibility = Visibility.Collapsed; // with a saved reading pending, the recording feedback explains it
        bool retry = _historyReadError is not null || unshown;
        bool retryHadFocus = RetryDisplayButton.IsKeyboardFocusWithin;
        RetryDisplayButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        if (!retry && retryHadFocus)
            RecordButton.Focus();
        RenderFeedback(recordingFinished);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();

    // Time runs left to right and free space (GiB) bottom to top. A gap or a single reading is never drawn as a line.
    private void DrawChart()
    {
        ChartCanvas.Children.Clear();
        double width = ChartCanvas.ActualWidth, height = ChartCanvas.ActualHeight;
        if (_history.Series is not { Points.Count: > 0 } series)
        {
            SetChartState("empty=true");
            return;
        }
        if (!ChartCanvas.IsVisible || width < 120 || height < 60)
        {
            // Nothing can be drawn now. Becoming visible or getting a size draws the newest view (see the constructor and Chart_SizeChanged).
            SetChartState("pending=true");
            return;
        }
        const double left = 64, right = 12, top = 10, bottom = 24;
        var points = series.Points;
        double start = points[0].ObservedUtc.ToUnixTimeSeconds(), end = points[^1].ObservedUtc.ToUnixTimeSeconds();
        if (end - start < 3600) { start -= 43200; end += 43200; }
        double min = points.Min(point => point.FreeBytes) / (double)CleanupPolicy.GiB;
        double max = points.Max(point => point.FreeBytes) / (double)CleanupPolicy.GiB;
        double pad = Math.Max(1, (max - min) * 0.1);
        min = Math.Max(0, min - pad);
        max += pad;
        double X(DateTimeOffset time) => left + (time.ToUnixTimeSeconds() - start) / (end - start) * (width - left - right);
        double Y(long bytes) => top + (max - bytes / (double)CleanupPolicy.GiB) / (max - min) * (height - top - bottom);
        var axis = SystemColors.GrayTextBrush;
        var line = SystemColors.HighlightBrush;
        ChartCanvas.Children.Add(new Line { X1 = left, Y1 = top, X2 = left, Y2 = height - bottom, Stroke = axis });
        ChartCanvas.Children.Add(new Line { X1 = left, Y1 = height - bottom, X2 = width - right, Y2 = height - bottom, Stroke = axis });
        void Label(string text, double x, double y)
        {
            var block = new TextBlock { Text = text, FontSize = 11, Foreground = axis };
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, y);
            ChartCanvas.Children.Add(block);
        }
        Label($"{max:N1} GiB", 4, top - 2);
        Label($"{min:N1} GiB", 4, height - bottom - 14);
        Label(DateTimeOffset.FromUnixTimeSeconds((long)start).ToLocalTime().ToString("d"), left, height - bottom + 4);
        string endText = DateTimeOffset.FromUnixTimeSeconds((long)end).ToLocalTime().ToString("d");
        Label(endText, width - right - 7 * endText.Length, height - bottom + 4);

        Polyline? segment = null;
        foreach (var point in points)
        {
            if (segment is null || point.GapBefore)
            {
                segment = new Polyline { Stroke = line, StrokeThickness = 2 };
                ChartCanvas.Children.Add(segment);
            }
            var at = new Point(X(point.ObservedUtc), Y(point.FreeBytes));
            segment.Points.Add(at);
            var dot = new Ellipse { Width = 6, Height = 6, Fill = line, Tag = point };
            Canvas.SetLeft(dot, at.X - 3);
            Canvas.SetTop(dot, at.Y - 3);
            ChartCanvas.Children.Add(dot);
        }

        // Describe what is really on the canvas now: the markers just added and the reading behind the last one.
        var markers = ChartCanvas.Children.OfType<Ellipse>().Where(marker => marker.Tag is FreeSpacePoint).ToList();
        var last = markers[^1];
        var newest = (FreeSpacePoint)last.Tag;
        SetChartState(FormattableString.Invariant(
            $"markers={markers.Count};latest={newest.SampleId};latestUtc={newest.ObservedUtc.UtcDateTime:O};latestBytes={newest.FreeBytes};") +
            FormattableString.Invariant($"latestX={Canvas.GetLeft(last) + 3:F1};latestY={Canvas.GetTop(last) + 3:F1};size={width:F0}x{height:F0}"));
    }

    private void SetChartState(string state) => AutomationProperties.SetItemStatus(ChartCanvas,
        FormattableString.Invariant($"view={_viewVersion};drive={_history.SelectedDrive};") + state);

    // ---- Recording --------------------------------------------------------------------------------

    private async void Record_Click(object sender, RoutedEventArgs e) => await RecordAsync();

    /// <summary>
    /// Stores one reading per distinct connected drive and shows each as soon as it is committed.
    /// Saving and showing are separate: a reading that was saved stays reported as saved, under the
    /// attempt that stored it, until a read that follows its commit shows that row.
    /// </summary>
    private async Task RecordAsync()
    {
        if (_repository is not { } store || _active is not null)
            return; // one request at a time; a repeated activation never records twice
        var active = _active = new ActiveRecording(++_attempts);
        _recovered.Clear();
        bool hadFocus = RecordButton.IsKeyboardFocusWithin;
        RecordButton.IsEnabled = false;
        RenderFeedback();
        RecordingResult? result = null;
        string? failure = null;
        try
        {
            var janitor = TryJanitor();
            long settingsLoad = ++_driveSettingsLoads;
            var plan = await Task.Run(() => PlanRecording(store, janitor));
            active.Step = plan.Step;
            if (plan.Settings is { } settings)
            {
                // The recording read the settings itself, so the warning shows what this recording could cover.
                ShowDriveSettings(settingsLoad, settings);
                active.CoverageNote = settings.RecordingNote;
            }
            // Outcomes arrive from worker threads in the order they finish, ahead of the completion below.
            active.Work = new FreeSpaceRecording(plan.Candidates, plan.Probe, plan.Clock, plan.Save, SeriesChoice.SelectedItem as string,
                outcome => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => DriveFinished(active, outcome))))
            { Trace = plan.Trace };
            if (plan.Step is { WriteDelayMs: > 0 } slow)
                await Task.Delay(slow.WriteDelayMs);
            result = await active.Work.RunAsync();
            foreach (var outcome in result.Outcomes)
                DriveFinished(active, outcome);
            await Task.WhenAll(active.Reloads);
            // Every committed reading is owed a read that started after its commit and then settled.
            for (int again = 0; again < 2 && _saves.HasUnsettled; again++)
                await ReloadHistoryAsync(HistoryRead.AfterRecord, default, result.Outcomes.Select(outcome => active.Step?.ReloadError(outcome.VolumeRoot)).FirstOrDefault(error => error is not null));
            if (_saves.HasUnsettled)
                _saves.ReadFailed();
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            failure = ex.Message;
        }
        finally
        {
            active.Completed = true;
            _active = null;
            string? selected = SeriesChoice.SelectedItem as string;
            _last = new(active.Attempt, result, result is null ? failure ?? "the recording stopped unexpectedly" : null, selected,
                active.SelectedShownMs ?? active.LastShownMs, active.CoverageNote);
            HistoryStateChanged(recordingFinished: true);
            RecordButton.IsEnabled = true;
            // Disabling the focused button hands keyboard focus to an ancestor (the tab control). Give it
            // back, unless the user has since focused something else.
            if (hadFocus && RecordButton.IsVisible &&
                (Keyboard.FocusedElement is not Visual focused || ReferenceEquals(focused, this) || IsDescendantOf(focused)))
                RecordButton.Focus();
            // Drive cards and the other panels follow on their own; they never delay or replace this feedback.
            if (result is { AnySaved: true })
                _ = RefreshAsync(includeHistory: false);
        }
    }

    /// <summary>One drive has its outcome. A committed reading is shown at once, without waiting for the other drives.</summary>
    private void DriveFinished(ActiveRecording active, DriveRecordOutcome outcome)
    {
        if (active.Completed || !active.Seen.Add(outcome))
            return;
        active.Finished.Add(outcome);
        if (outcome is { Status: DriveRecordStatus.Saved, Saved: { } saved })
        {
            _saves.Committed(active.Attempt, saved);
            active.Reloads.Add(ReloadHistoryAsync(HistoryRead.AfterRecord, default, active.Step?.ReloadError(saved.VolumeRoot)));
        }
        RenderFeedback();
    }

    private sealed record RecordingPlan(IReadOnlyList<RecordingCandidate> Candidates, Func<string, VolumeProbe> Probe, Func<DateTimeOffset> Clock,
        Func<VolumeMeasurement, VolumeMeasurement> Save, RecordingStep? Step, DriveProfileLoad? Settings, Action<string, string>? Trace = null);

    /// <summary>
    /// What to record and how. The enrolled drives come from the settings file through the same loader as
    /// the drive cards, so a file that cannot be used is carried into the result instead of being hidden.
    /// Each enrolled drive is looked up on its own later, so one lookup cannot stop the others.
    /// </summary>
    private static RecordingPlan PlanRecording(SqliteSnapshotRepository store, JanitorEnvironment? janitor)
    {
        var fixture = DashboardFixture.Load(janitor); // sandbox only; null for the installed app
        var step = fixture?.NextStep();
        DriveProfileLoad? settings = null;
        IReadOnlyList<RecordingCandidate> candidates;
        if (fixture is { UsesDriveSettings: false })
            candidates = fixture.Candidates();        // scripted drives; the settings file is not consulted
        else if (janitor is null)
            candidates = RecordingCandidates.FromMounts([DashboardData.SystemMount]);
        else
        {
            settings = DashboardData.Drives(janitor);
            // In the sandbox only the volume query is scripted; loading and resolving are the installed app's own.
            candidates = RecordingCandidates.FromProfiles(settings.Profiles, fixture is null ? VolumeIdentity.FindMount : fixture.Lookup(settings.Profiles));
        }
        if (step is not null) // sandbox only: scripted readings, clock and faults
        {
            return new(candidates, step.Probe, () => step.Utc, measurement =>
            {
                step.BeforeWrite(measurement.VolumeRoot);
                return step.WriteError(measurement.VolumeRoot) is { } error ? throw new IOException(error) : store.RecordVolumeMeasurement(measurement);
            }, step, settings, fixture!.Trace);
        }
        return new(candidates, mount =>
        {
            var drive = new DriveInfo(mount);
            return drive.IsReady
                ? VolumeProbe.Measured(drive.AvailableFreeSpace, drive.TotalSize)
                : VolumeProbe.NotMeasured("not connected"); // offline is not zero
        }, () => DateTimeOffset.UtcNow, store.RecordVolumeMeasurement, null, settings);
    }

    /// <summary>Shows the stored history again. It only reads, so it can never add a reading.</summary>
    private async void RetryDisplay_Click(object sender, RoutedEventArgs e)
    {
        RetryDisplayButton.IsEnabled = false;
        try { await ReloadHistoryAsync(HistoryRead.Retry); }
        finally { RetryDisplayButton.IsEnabled = true; }
    }

    /// <summary>
    /// Writes the recording feedback from current state. While a request runs it reports progress and is
    /// not announced. A finished request is announced once; afterwards the line is announced again only
    /// when its wording changes, for example when a saved reading is finally shown.
    /// "seq" counts announcements, so an observer can tell one result from the next even when the text repeats.
    /// </summary>
    private void RenderFeedback(bool finished = false)
    {
        string Ids(IEnumerable<SavedReading> readings) => string.Join(",", readings.Select(reading => reading.Measurement.SampleId));
        string text, state;
        if (_active is { } active)
        {
            text = FreeSpaceRecorder.DescribeProgress(active.Finished, SeriesChoice.SelectedItem as string, _saves.NeedsRetry);
            state = FormattableString.Invariant($"state=Recording;attempt={active.Attempt};finished={active.Finished.Count};") +
                FormattableString.Invariant($"saved={active.Finished.Count(outcome => outcome.Status == DriveRecordStatus.Saved)};shown={string.Join(",", active.Shown)};unshown={Ids(_saves.Unshown)}");
        }
        else if (_last is { } last)
        {
            var unshown = _saves.Unshown;
            // A recording that could not cover the enrolled drives says so in the same line as its count.
            string attemptText = last.Result is { } result
                ? FreeSpaceRecorder.Describe(result, last.Selected) + (last.CoverageNote is { } note ? " " + note : "")
                : "Could not record free space: " + last.Failure + " The history shown is from before this attempt.";
            text = FreeSpaceRecorder.DescribeFeedback(last.Attempt, attemptText, unshown, _recovered);
            string outcome = last.Result is null ? "Failed"
                : !last.Result.AnySaved ? "NotSaved"
                : unshown.Any(reading => reading.Attempt == last.Attempt) ? "SavedNotDisplayed" : "Displayed";
            state = FormattableString.Invariant($"state={outcome};saved={last.Result?.SavedCount ?? 0};attempted={last.Result?.Attempted ?? 0};attempt={last.Attempt}") +
                (outcome == "Displayed" && last.DisplayMs is { } ms ? FormattableString.Invariant($";displayMs={ms}") : "") +
                (_recovered.Any(reading => reading.Attempt == last.Attempt) ? ";afterRetry=true" : "") +
                $";unshown={Ids(unshown)};recovered={Ids(_recovered)};coverage={(last.CoverageNote is null ? "full" : "limited")}";
        }
        else
            return; // nothing has been recorded in this window
        bool announce = _active is null && (finished || text != RecordFeedbackText.Text);
        if (announce)
            _feedbackSequence++;
        RecordFeedbackText.Text = text;
        AutomationProperties.SetItemStatus(RecordFeedbackText, FormattableString.Invariant($"{state};seq={_feedbackSequence}"));
        if (announce)
            Announcer.Announce(RecordFeedbackText);
    }

    private void OpenDrive_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key })
            OpenDriveRequested?.Invoke(this, key);
    }

    private void ComparePair_Click(object sender, RoutedEventArgs e)
    {
        if (_pair is { } pair)
            CompareRequested?.Invoke(this, (pair.BaselineId, pair.CurrentId));
    }

    private void OpenManager_Click(object sender, RoutedEventArgs e) => OpenManagerRequested?.Invoke(this, EventArgs.Empty);
}
