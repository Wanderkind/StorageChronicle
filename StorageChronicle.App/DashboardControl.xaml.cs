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
/// </summary>
public partial class DashboardControl : UserControl
{
    private SqliteSnapshotRepository? _repository;
    private CancellationTokenSource? _refresh;
    private int _version;
    private IReadOnlyList<VolumeMeasurement> _measurements = [];
    private FreeSpaceHistoryView _history = FreeSpaceHistoryView.Empty;
    private readonly HistoryLoadTracker _historyLoads = new();
    private RecordingResult? _lastRecording;
    private bool _rebinding;
    private bool _recording;
    private bool _savedNotDisplayed;
    private bool _historyRefreshQueued;
    private int _viewVersion;
    private int _feedbackSequence;
    private ComparablePair? _pair;

    private enum HistoryRead { Refresh, AfterRecord, Retry }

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
            var profiles = await Task.Run(() => DashboardData.Drives(janitor), token);
            var now = DateTime.UtcNow;
            var cards = await Task.Run(() => profiles.Select(profile => DashboardData.LoadDrive(profile, janitor, now)).ToList(), token);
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
    /// Reads stored history off the UI thread and shows it. Returns true when this read, or one that
    /// started after it, is on screen. It never writes: Retry display and Refresh both end up here.
    /// </summary>
    private async Task<bool> ReloadHistoryAsync(HistoryRead kind, CancellationToken token = default)
    {
        if (_repository is not { } store)
            return false;
        long id = _historyLoads.Begin();
        var janitor = TryJanitor();
        try
        {
            var measurements = await Task.Run(() => ReadHistory(store, janitor, kind), token);
            if (_historyLoads.TryApply(id))
            {
                ApplyHistory(measurements);
                HistoryShown();
            }
            return true; // otherwise newer readings are already shown
        }
        catch (OperationCanceledException)
        {
            return _historyLoads.IsShown(id);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            if (_historyLoads.IsShown(id))
                return true; // a stale failure never hides newer readings or their feedback
            if (_historyLoads.ShouldReportFailure(id))
            {
                HistoryNoticeText.Text = $"History could not be read ({ex.Message}). " +
                    (_history.ReadingCount > 0 ? "The readings shown are from the last successful read. " : "") +
                    "Retry display reads the stored history again and records nothing.";
                HistoryNoticeText.Visibility = RetryDisplayButton.Visibility = Visibility.Visible;
            }
            return false;
        }
    }

    private static IReadOnlyList<VolumeMeasurement> ReadHistory(SqliteSnapshotRepository store, JanitorEnvironment? janitor, HistoryRead kind)
    {
        var fixture = DashboardFixture.Load(janitor); // sandbox only; null for the installed app
        if (fixture is not null && kind == HistoryRead.AfterRecord)
            DashboardFixture.ThrowPendingReloadError();
        var measurements = store.ListVolumeMeasurements();
        if (kind == HistoryRead.Refresh && fixture is { RefreshReadDelayMs: > 0 })
            Thread.Sleep(fixture.RefreshReadDelayMs); // deliver an already-read result late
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
        if (!_rebinding)
            ShowHistory(FreeSpaceHistory.Build(_measurements, SeriesChoice.SelectedItem as string));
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

    private void HistoryShown()
    {
        HistoryNoticeText.Visibility = Visibility.Collapsed;
        bool retryHadFocus = RetryDisplayButton.IsKeyboardFocusWithin;
        RetryDisplayButton.Visibility = Visibility.Collapsed;
        if (retryHadFocus)
            RecordButton.Focus();
        if (_savedNotDisplayed && _lastRecording is { } saved)
        {
            _savedNotDisplayed = false;
            SetRecordFeedback(FreeSpaceRecorder.Describe(saved, SeriesChoice.SelectedItem as string) + " History reloaded.",
                FormattableString.Invariant($"state=Displayed;saved={saved.SavedCount};attempted={saved.Attempted};afterRetry=true"));
        }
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
    /// Stores one reading per distinct connected drive, then shows the committed history. Saving and
    /// showing are separate: a reading that was saved stays reported as saved even if the reload fails.
    /// </summary>
    private async Task RecordAsync()
    {
        if (_repository is not { } store || _recording)
            return; // one request at a time; a repeated activation never records twice
        _recording = true;
        bool hadFocus = RecordButton.IsKeyboardFocusWithin;
        RecordButton.IsEnabled = false;
        SetRecordFeedback("Recording free space…", "state=Recording", announce: false);
        var watch = Stopwatch.StartNew();
        try
        {
            var janitor = TryJanitor();
            var result = await Task.Run(() => RecordNow(store, janitor));
            _lastRecording = result;
            if (!result.AnySaved)
            {
                // Nothing was stored, so the history on screen stays as it was.
                SetRecordFeedback(FreeSpaceRecorder.Describe(result, SeriesChoice.SelectedItem as string),
                    FormattableString.Invariant($"state=NotSaved;saved=0;attempted={result.Attempted}"));
                return;
            }

            bool displayed = await ReloadHistoryAsync(HistoryRead.AfterRecord);
            watch.Stop();
            string description = FreeSpaceRecorder.Describe(result, SeriesChoice.SelectedItem as string);
            string counts = FormattableString.Invariant($"saved={result.SavedCount};attempted={result.Attempted}");
            if (displayed)
            {
                _savedNotDisplayed = false;
                SetRecordFeedback(description, FormattableString.Invariant($"state=Displayed;{counts};displayMs={watch.ElapsedMilliseconds}"));
            }
            else
            {
                _savedNotDisplayed = true;
                SetRecordFeedback("Saved. History could not reload. " + description +
                    " Retry display reads the stored history again and records nothing.", $"state=SavedNotDisplayed;{counts}");
                HistoryNoticeText.Visibility = Visibility.Collapsed; // the feedback above already explains it
                RetryDisplayButton.Visibility = Visibility.Visible;
            }
            // Drive cards and the other panels follow on their own; they never delay or replace this feedback.
            _ = RefreshAsync(includeHistory: false);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            SetRecordFeedback("Could not record free space: " + ex.Message + " The history shown is from before this attempt.", "state=Failed");
        }
        finally
        {
            _recording = false;
            RecordButton.IsEnabled = true;
            // Disabling the focused button hands keyboard focus to an ancestor (the tab control). Give it
            // back, unless the user has since focused something else.
            if (hadFocus && RecordButton.IsVisible &&
                (Keyboard.FocusedElement is not Visual focused || ReferenceEquals(focused, this) || IsDescendantOf(focused)))
                RecordButton.Focus();
        }
    }

    private static RecordingResult RecordNow(SqliteSnapshotRepository store, JanitorEnvironment? janitor)
    {
        if (DashboardFixture.Load(janitor) is { } fixture) // sandbox only: scripted readings and clock
        {
            var step = fixture.NextStep();
            if (step.WriteDelayMs > 0)
                Thread.Sleep(step.WriteDelayMs);
            return FreeSpaceRecorder.Record(fixture.Mounts, step.Probe, () => step.Utc, measurement =>
                step.WriteError(measurement.VolumeRoot) is { } error ? throw new IOException(error) : store.RecordVolumeMeasurement(measurement));
        }
        var mounts = janitor is null ? [DashboardData.SystemMount] : DashboardData.Drives(janitor)
            .Select(profile => profile.Role == DriveRole.Extra ? profile.VolumeId is { } id ? VolumeIdentity.FindMount(id) : null : profile.Mount)
            .OfType<string>().ToList();
        return FreeSpaceRecorder.Record(mounts, mount =>
        {
            var drive = new DriveInfo(mount);
            return drive.IsReady
                ? VolumeProbe.Measured(drive.AvailableFreeSpace, drive.TotalSize)
                : VolumeProbe.NotMeasured("not connected"); // offline is not zero
        }, () => DateTimeOffset.UtcNow, store.RecordVolumeMeasurement);
    }

    /// <summary>Shows the stored history again. It only reads, so it can never add a reading.</summary>
    private async void RetryDisplay_Click(object sender, RoutedEventArgs e)
    {
        RetryDisplayButton.IsEnabled = false;
        try { await ReloadHistoryAsync(HistoryRead.Retry); }
        finally { RetryDisplayButton.IsEnabled = true; }
    }

    // "seq" counts finished outcomes, so an observer can tell one result from the next even when the text repeats.
    private void SetRecordFeedback(string text, string state, bool announce = true)
    {
        if (announce)
            _feedbackSequence++;
        RecordFeedbackText.Text = text;
        AutomationProperties.SetItemStatus(RecordFeedbackText, FormattableString.Invariant($"{state};seq={_feedbackSequence}"));
        if (announce)
            Announcer.Announce(RecordFeedbackText); // once per finished recording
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
