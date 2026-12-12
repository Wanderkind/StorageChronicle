using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// The opening overview. Each panel loads on its own from stored evidence; a failing panel shows its
/// own message and never blocks the others. Obsolete loads are cancelled and their results ignored.
/// Nothing here scans, previews, cleans, compares or asks for elevation.
/// </summary>
public partial class DashboardControl : UserControl
{
    private SqliteSnapshotRepository? _repository;
    private CancellationTokenSource? _refresh;
    private int _version;
    private IReadOnlyList<VolumeMeasurement> _measurements = [];
    private FreeSpaceSeries? _series;
    private ComparablePair? _pair;

    public DashboardControl() => InitializeComponent();

    public event EventHandler<string>? OpenDriveRequested;
    public event EventHandler<(long Baseline, long Current)>? CompareRequested;
    public event EventHandler? OpenManagerRequested;

    internal void Attach(SqliteSnapshotRepository? repository) => _repository = repository;

    internal void ShowDatabaseError(string message)
    {
        GrowthText.Text = ActivityText.Text = StorageText.Text = SeriesText.Text = "Snapshot database unavailable: " + message;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    internal async Task RefreshAsync()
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
        }, message => { if (Current()) DrivesList.ItemsSource = null; DashboardStatusText.Text = "Drives unavailable: " + message; });

        var history = LoadPanel(async () =>
        {
            if (store is null) return;
            var measurements = await Task.Run(() => store.ListVolumeMeasurements(), token);
            if (!Current()) return;
            _measurements = measurements;
            var volumes = measurements.Select(item => item.VolumeRoot.ToUpperInvariant()).Distinct().Order().ToList();
            string? selected = SeriesChoice.SelectedItem as string;
            SeriesChoice.ItemsSource = volumes;
            SeriesChoice.SelectedItem = selected is not null && volumes.Contains(selected) ? selected : volumes.FirstOrDefault();
            if (volumes.Count == 0) ShowSeries(null);
        }, message => { if (Current()) SeriesText.Text = "Free-space history unavailable: " + message; });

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception)
        {
            fail(ex.Message);
        }
    }

    private void SeriesChoice_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowSeries(SeriesChoice.SelectedItem is string volume ? DashboardSummary.BuildSeries(volume, _measurements) : null);

    private void ShowSeries(FreeSpaceSeries? series)
    {
        _series = series;
        SeriesGrid.ItemsSource = series is null ? null : DashboardData.Rows(series);
        SeriesText.Text = series is null || series.Points.Count == 0
            ? "No free-space readings yet. Readings come from snapshots and from Record free space now."
            : $"{series.Points.Count:N0} reading(s) of {series.VolumeRoot.TrimEnd('\\')}, from snapshots and recorded readings. " +
              (series.CanDrawLine ? "Lines connect consecutive readings; breaks mark long gaps without data." : "Too few readings to show a trend; points are single readings.") +
              (series.MissingMeasurements > 0 ? $" {series.MissingMeasurements:N0} snapshot reading(s) were not measured and are omitted." : "");
        DrawChart();
    }

    private void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();

    // Time runs left to right and free space (GiB) bottom to top. A gap or a single reading is never drawn as a line.
    private void DrawChart()
    {
        ChartCanvas.Children.Clear();
        double width = ChartCanvas.ActualWidth, height = ChartCanvas.ActualHeight;
        if (_series is not { Points.Count: > 0 } series || width < 120 || height < 60)
            return;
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
            var dot = new Ellipse { Width = 6, Height = 6, Fill = line };
            Canvas.SetLeft(dot, at.X - 3);
            Canvas.SetTop(dot, at.Y - 3);
            ChartCanvas.Children.Add(dot);
        }
    }

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store) return;
        RecordButton.IsEnabled = false;
        try
        {
            var janitor = TryJanitor();
            var mounts = janitor is null ? [DashboardData.SystemMount] : DashboardData.Drives(janitor)
                .Select(profile => profile.Role == DriveRole.Extra ? profile.VolumeId is { } id ? VolumeIdentity.FindMount(id) : null : profile.Mount)
                .OfType<string>().ToList();
            int recorded = await Task.Run(() =>
            {
                int count = 0;
                foreach (string mount in mounts)
                {
                    try
                    {
                        var drive = new DriveInfo(mount);
                        if (!drive.IsReady) continue; // offline is not zero
                        store.RecordVolumeMeasurement(new(mount, DateTimeOffset.UtcNow, drive.AvailableFreeSpace, drive.TotalSize, "Recorded on dashboard"));
                        count++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return count;
            });
            DashboardStatusText.Text = $"Recorded free space for {recorded:N0} connected drive(s).";
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            DashboardStatusText.Text = "Could not record free space: " + ex.Message;
        }
        finally { RecordButton.IsEnabled = true; }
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
