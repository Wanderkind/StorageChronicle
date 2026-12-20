using System.Globalization;
using System.IO;
using System.Windows;
using StorageChronicle.Core;

namespace StorageChronicle.App;

public partial class MainWindow : Window
{
    private SqliteSnapshotRepository? _repository;
    private CancellationTokenSource? _scanCancellation;
    private CancellationTokenSource? _compareCancellation;
    private StoredComparison? _activeComparison;
    private StoredFolderSummary? _activeFolderSummary;
    private SnapshotCoverage? _coverage;
    private int _coverageRequestVersion;
    private int _coveragePageRequestVersion;
    private int _coveragePageOffset;
    private bool _coveragePageBusy;
    private bool _folderGrowthFirst = true;
    private bool _loadingFolderPage;
    private int _folderOffset;
    private bool _updatingChoices;
    private bool _loadingPage;
    private int _pageOffset;
    private const int PageSize = 100;
    private bool _shadowReadingInProgress;
    private bool _vssAdminChecking;
    private bool _shadowHistoryUpdating;

    private sealed record SnapshotChoice(long Id, string RootPath, DateTimeOffset When, int Files)
    {
        public string Display =>
            $"#{Id} · {When.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {RootPath} · {Files:N0} files";
    }

    private sealed record ChangeRow(string Kind, string Delta,
        string Before, string After, string Path);

    private sealed record FolderRow(string Net, string Growth, string Reduction,
        string ChangedGroups, string UnknownGroups, string FolderPath);

    private sealed record ShadowChoice(long Id, DateTimeOffset When, ShadowProbeStatus Status)
    {
        public string Display =>
            $"#{Id} · {When.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Status}";
    }

    private sealed record ShadowAreaRow(
        string Source, string Destination, string Used, string Allocated, string Maximum);

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "Version " + AppVersion.Display;
        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Path.GetPathRoot(windowsDirectory) is { } systemRoot)
            DiskJanitorSystemTab.Header = systemRoot.TrimEnd(Path.DirectorySeparatorChar);
        RootPathInput.Text = System.IO.Path.GetPathRoot(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
        // Opening the database and counting files per snapshot can take a long
        // time on a large database or a cold disk. Show the window first and
        // load in the background so the app never sits there invisibly.
        ScanButton.IsEnabled = CompareButton.IsEnabled = MeasureShadowButton.IsEnabled = false;
        string dbPath = DetermineDatabasePath();
        DatabaseLocationText.Text = "Metadata database (local only): " + dbPath;
        StatusText.Text = "Opening snapshot database …";
        Loaded += async (_, _) => await InitializeDatabaseAsync(dbPath);
        SnapshotManager.HistoryChanged += async (_, _) => await ReloadHistoryAsync();
        Dashboard.OpenDriveRequested += async (_, key) => await OpenDriveAsync(key);
        Dashboard.OpenManagerRequested += (_, _) => ResultsTabs.SelectedItem = SnapshotManagerPage;
        Dashboard.CompareRequested += (_, pair) => OpenComparison(pair.Baseline, pair.Current);
        SnapshotManager.BusyChanged += (_, busy) =>
        {
            _maintenanceBusy = busy;
            ScanButton.IsEnabled = !busy && _repository is not null && _scanCancellation is null && _compareCancellation is null;
            UpdateCompareButtonState();
        };
    }

    private bool _maintenanceBusy;

    // After history changes, reload every selector and drop results that referred to removed snapshots.
    private async Task ReloadHistoryAsync()
    {
        var store = _repository;
        if (store is null) return;
        try
        {
            var (choices, shadows) = await Task.Run(() => (LoadChoices(store), LoadShadowChoices(store)));
            ApplyChoices(choices);
            ApplyShadowChoices(shadows);
            StatusText.Text = "Snapshot history updated.";
            Dashboard.RequestHistoryRefresh(); // removed snapshots take their free-space readings with them
        }
        catch (Exception ex)
        {
            StatusText.Text = "Snapshot list could not be refreshed: " + ex.Message;
        }
    }

    private void ResultsTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ResultsTabs) || SnapshotSummaryPanel is null)
            return;

        bool showingJanitor = ReferenceEquals(ResultsTabs.SelectedItem, DiskJanitorPage);
        bool showingManager = ReferenceEquals(ResultsTabs.SelectedItem, SnapshotManagerPage);
        bool showingDashboard = ReferenceEquals(ResultsTabs.SelectedItem, DashboardPage);
        SubtitleText.Text = showingJanitor
            ? "Preview eligible files and review permanent cleanup."
            : showingManager
                ? "Manage stored snapshot history, cached reports and database storage."
                : showingDashboard
                    ? "Overview of drives, history and cleanup from stored evidence · read-only."
                    : "Read-only snapshot comparison · File allocation is not the same as total volume usage.";
        if (showingDashboard && _dashboardReady)
            _ = Dashboard.RefreshAsync();
        showingManager |= showingDashboard;
        if (showingManager)
            _ = SnapshotManager.RefreshAsync();
        DrivePanel.Visibility = showingJanitor ? Visibility.Visible : Visibility.Collapsed;
        if (showingJanitor)
            _ = EnsureDrivesAsync();
        showingJanitor |= showingManager;
        Visibility visibility = showingJanitor ? Visibility.Collapsed : Visibility.Visible;
        SnapshotScanPanel.Visibility = SnapshotComparisonPanel.Visibility = SnapshotSummaryPanel.Visibility = visibility;
        SnapshotSummaryRow.Height = new GridLength(showingJanitor ? 0 : 175);
    }

    private async Task InitializeDatabaseAsync(string dbPath)
    {
        try
        {
            var (repository, choices, shadowChoices) = await Task.Run(() =>
            {
                var r = new SqliteSnapshotRepository(dbPath);
                return (r, LoadChoices(r), LoadShadowChoices(r));
            });
            _repository = repository;
            ApplyChoices(choices);
            ApplyShadowChoices(shadowChoices);
            ScanButton.IsEnabled = MeasureShadowButton.IsEnabled = true;
            StatusText.Text = "Ready.";
            Dashboard.Attach(repository);
            _dashboardReady = true;
            _ = Dashboard.RefreshAsync();
            await SnapshotManager.AttachAsync(repository);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not initialize database: " + ex.Message;
            Dashboard.Attach(null);
            _dashboardReady = true;
            _ = Dashboard.RefreshAsync().ContinueWith(_ => Dispatcher.Invoke(() => Dashboard.ShowDatabaseError(ex.Message)));
            ScanButton.IsEnabled = CompareButton.IsEnabled = MeasureShadowButton.IsEnabled = false;
            MessageBox.Show(this,
                "Could not open the snapshot database:\n" + dbPath + "\n\n" + ex.Message,
                "StorageChronicle", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string DetermineDatabasePath()
    {
        string? configured = Environment.GetEnvironmentVariable("STORAGECHRONICLE_DB");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        // Prefer D: if available so monitoring C: does not grow its own database.
        if (System.IO.Directory.Exists(@"D:\"))
            return @"D:\StorageChronicleData\snapshots.db";

        return System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StorageChronicle", "snapshots.db");
    }

    private static List<SnapshotChoice> LoadChoices(SqliteSnapshotRepository repository) =>
        repository.List()
            .Select(s => new SnapshotChoice(s.Id, s.RootPath, s.StartedUtc, s.FileCount))
            .ToList();

    private void ApplyChoices(List<SnapshotChoice> choices)
    {
        ClearComparisonView();
        _updatingChoices = true;
        try
        {
            CurrentChoice.ItemsSource = choices;
            CurrentChoice.SelectedIndex = choices.Count > 0 ? 0 : -1;
            CoverageSnapshotChoice.ItemsSource = choices;
            CoverageSnapshotChoice.SelectedIndex = choices.Count > 0 ? 0 : -1;
        }
        finally
        {
            _updatingChoices = false;
        }
        UpdateBaselineChoices();
    }

    private void CurrentChoice_SelectionChanged(object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_updatingChoices)
        {
            ClearComparisonView();
            UpdateBaselineChoices();
        }
    }

    private void BaselineChoice_SelectionChanged(object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_updatingChoices)
        {
            ClearComparisonView();
            UpdateCompareButtonState();
        }
    }

    private void UpdateBaselineChoices()
    {
        var current = CurrentChoice.SelectedItem as SnapshotChoice;
        var all = CurrentChoice.ItemsSource as IEnumerable<SnapshotChoice>;
        var candidates = all?.Where(x => current is not null &&
                x.Id < current.Id &&
                PathComparer.SamePath(x.RootPath, current.RootPath)).ToArray()
            ?? [];

        _updatingChoices = true;
        try
        {
            BaselineChoice.ItemsSource = candidates;
            BaselineChoice.SelectedIndex = candidates.Length > 0 ? 0 : -1;
        }
        finally
        {
            _updatingChoices = false;
        }

        ComparisonHintText.Text = current is null ? "Take a snapshot to begin."
            : candidates.Length == 0
                ? "No earlier snapshot for this directory. Scan the same directory again to enable comparison."
                : $"Select one of {candidates.Length:N0} earlier snapshot(s) of the same directory.";
        UpdateCompareButtonState();
    }

    private void UpdateCompareButtonState()
    {
        CompareButton.IsEnabled =
            _repository is not null && _scanCancellation is null && !_maintenanceBusy &&
            _compareCancellation is null && !_loadingPage &&
            BaselineChoice.SelectedItem is SnapshotChoice baseline &&
            CurrentChoice.SelectedItem is SnapshotChoice current &&
            baseline.Id < current.Id &&
            PathComparer.SamePath(baseline.RootPath, current.RootPath);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        string selectedPath = RootPathInput.Text.Trim();
        string startingDirectory = System.IO.Directory.Exists(selectedPath)
            ? selectedPath
            : System.IO.Path.GetPathRoot(selectedPath) is string driveRoot &&
              System.IO.Directory.Exists(driveRoot)
                ? driveRoot
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select a directory to scan",
            Multiselect = false,
            InitialDirectory = startingDirectory
        };

        // Cancelling the dialog does not modify the current path or create a snapshot.
        if (dialog.ShowDialog(this) == true &&
            System.IO.Directory.Exists(dialog.FolderName))
        {
            RootPathInput.Text = dialog.FolderName;
            RootPathInput.CaretIndex = RootPathInput.Text.Length;
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        var store = _repository;
        if (store is null) return;
        string root = RootPathInput.Text.Trim();
        if (!System.IO.Directory.Exists(root))
        {
            MessageBox.Show("Select an existing directory or volume root.",
                "Invalid path", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_maintenanceBusy) return;
        _scanCancellation = new CancellationTokenSource();
        SnapshotManager.SetExternalBusy(true);
        ScanButton.IsEnabled = false;
        BrowseButton.IsEnabled = false;
        CompareButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        StatusText.Text = "Scanning " + root + " (no files will be modified) …";
        bool scanRunning = true;
        try
        {
            var token = _scanCancellation.Token;
            var progress = new Progress<ScanProgress>(p =>
            {
                if (scanRunning)
                    StatusText.Text = $"Scanning {root}: {p.FileCount:N0} files, " +
                        $"{p.NoticeCount:N0} notices · {p.CurrentDirectory}";
            });
            SavedScanResult saved = await Task.Run(
                () => store.CaptureAndSave(root, token, progress));
            scanRunning = false;
            // Listing snapshots counts every file per snapshot, which can take a
            // while on a large database; keep the window responsive meanwhile.
            StatusText.Text = $"Saved snapshot #{saved.Id}. Refreshing snapshot list …";
            Dashboard.RequestHistoryRefresh(); // the snapshot's start and end readings are stored now
            string refreshNote = "";
            try
            {
                ApplyChoices(await Task.Run(() => LoadChoices(store)));
            }
            catch (Exception ex)
            {
                refreshNote = " Snapshot list could not be refreshed: " + ex.Message;
            }
            // Optional retention runs only after a successful save, outside the save's transaction.
            try
            {
                var (retention, retentionAuth) = await Task.Run(() =>
                {
                    var report = store.ApplyRetentionAfterSave(DateTimeOffset.UtcNow);
                    var auth = report is null ? store.ReadRetentionAuthorization() : null;
                    return (report, auth);
                });
                if (retention is { Committed: true })
                {
                    Dashboard.RequestHistoryRefresh();
                    refreshNote += " " + retention.Message;
                    ApplyChoices(await Task.Run(() => LoadChoices(store)));
                }
                else if (retention is { Committed: false } && retention.Message.StartsWith("Automatic retention removed nothing", StringComparison.Ordinal))
                    refreshNote += " " + retention.Message; // a skipped cycle says why
                else if (retentionAuth is { State: RetentionAuthorizationState.Invalid })
                    refreshNote += $" Automatic retention is paused ({retentionAuth.Reason}). Open Snapshot manager to review and save retention settings.";
            }
            catch (Exception ex)
            {
                refreshNote += " Automatic retention did not run: " + ex.Message;
            }
            var summary = saved.Summary;
            StatusText.Text = $"Saved snapshot #{saved.Id}: {summary.FileCount:N0} files, " +
                $"{summary.ErrorCount:N0} read failures, " +
                $"{summary.NoticeCount:N0} total notices. " +
                $"Elapsed: {(summary.FinishedUtc - summary.StartedUtc).TotalSeconds:F1}s." +
                refreshNote;
            Announcer.Announce(StatusText);
            SummaryText.Text = string.Join(Environment.NewLine,
                saved.FirstIssues.Select(i =>
                    $"[{i.Severity}] {i.Code}: {i.Path} — {i.Detail}"));
            if (summary.NoticeCount > saved.FirstIssues.Count)
                SummaryText.AppendText($"\n… and {summary.NoticeCount - saved.FirstIssues.Count} more notices.");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Scan cancelled. No incomplete snapshot was saved.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Scan failed: " + ex.Message;
        }
        finally
        {
            scanRunning = false;
            _scanCancellation.Dispose();
            _scanCancellation = null;
            SnapshotManager.SetExternalBusy(false);
            _ = SnapshotManager.RefreshAsync();
            ScanButton.IsEnabled = true;
            BrowseButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
            UpdateCompareButtonState();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) =>
        _scanCancellation?.Cancel();

    private async void CompareButton_Click(object sender, RoutedEventArgs e)
    {
        var store = _repository;
        if (store is null ||
            BaselineChoice.SelectedItem is not SnapshotChoice baseline ||
            CurrentChoice.SelectedItem is not SnapshotChoice current)
        {
            MessageBox.Show("Select a baseline and a current snapshot.");
            return;
        }
        if (baseline.Id >= current.Id ||
            !PathComparer.SamePath(baseline.RootPath, current.RootPath))
        {
            MessageBox.Show("Select an earlier baseline from the same directory.");
            return;
        }

        if (_maintenanceBusy) return;
        _compareCancellation = new CancellationTokenSource();
        SnapshotManager.SetExternalBusy(true);
        BaselineChoice.IsEnabled = false;
        CurrentChoice.IsEnabled = false;
        ScanButton.IsEnabled = false;
        BrowseButton.IsEnabled = false;
        CompareButton.IsEnabled = false;
        CancelCompareButton.IsEnabled = true;
        PreviousPageButton.IsEnabled = false;
        NextPageButton.IsEnabled = false;
        StatusText.Text = "Comparing saved snapshots on disk …";
        ClearComparisonView();
        bool showComparisonProgress = true;
        bool showFolderProgress = false;
        try
        {
            var token = _compareCancellation.Token;
            var progress = new Progress<ComparisonProgress>(p =>
            {
                if (showComparisonProgress)
                    StatusText.Text = $"Comparing: {p.ProcessedGroups:N0} file groups reviewed, " +
                        $"{p.ChangedGroups:N0} changes …";
            });
            StoredComparison report = await Task.Run(
                () => store.CompareAndStore(baseline.Id, current.Id, token, progress));
            showComparisonProgress = false;
            _activeComparison = report;
            await LoadChangePageAsync(0);

            showFolderProgress = true;
            var folderProgress = new Progress<FolderBuildProgress>(p =>
            {
                if (showFolderProgress)
                    StatusText.Text = $"Summarizing folders: {p.ProcessedChanges:N0} " +
                        $"of {p.TotalChanges:N0} file changes …";
            });
            StoredFolderSummary folders = await Task.Run(() =>
                store.BuildFolderSummary(report.Id, token, folderProgress));
            showFolderProgress = false;
            _activeFolderSummary = folders;
            FolderTotalsText.Text =
                $"{folders.RootPath} · Net known allocation change: " +
                $"{Signed(folders.RootKnownNetDeltaBytes)} · " +
                $"{folders.FolderCount:N0} descendant folders with changes · " +
                $"{folders.RootUnknownAllocationGroups:N0} unknown groups";
            await LoadFolderPageAsync(0);
            token.ThrowIfCancellationRequested();
            ReconciliationEvidence evidence = await Task.Run(() =>
                store.LoadReconciliation(report.Id));
            token.ThrowIfCancellationRequested();
            ReconciliationStatusText.Text =
                $"Reconciliation: {evidence.Status} · Snapshot #{baseline.Id} → #{current.Id}";
            ReconciliationDetailsText.Text = FormatReconciliation(evidence);
            StatusText.Text = $"Comparison #{baseline.Id} → #{current.Id}: " +
                $"{report.ChangeCount:N0} changed file groups";
            Announcer.Announce(StatusText);
            SummaryText.Text =
                $"Observed free-space loss:         {Signed(evidence.FreeSpaceLossBytes)}\n" +
                $"Volume used-space delta:          {Signed(evidence.VolumeUsedChangeBytes)}\n" +
                $"Known file allocation delta:      {Signed(report.KnownAllocatedDeltaBytes)}\n" +
                $"Unassigned residual:              {Signed(evidence.UnexplainedResidualBytes)}\n" +
                $"Changes with unknown allocation:  {report.UnknownAllocationChanges:N0}\n" +
                $"Folder totals (known net):       {Signed(folders.RootKnownNetDeltaBytes)}\n" +
                $"Directories with changes:       {folders.FolderCount:N0}\n\n" +
                "FOLDER ACCOUNTING\n" +
                "Folder rows include descendants, and parent/child rows overlap. " +
                "Hard-linked files are assigned to one canonical path per snapshot. " +
                "Moves between directories may shift folder totals without using more space. " +
                "Unknown allocations are excluded from known net deltas.\n\n" +
                "CAVEATS\n" + string.Join("\n", report.Caveats.Select(x => "• " + x)) +
                "\n\nResults are paged from SQLite. A nonzero residual does not identify " +
                "a particular Windows component, and measurements are not atomic.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Operation cancelled. Partial folder summaries were rolled back; " +
                "any already committed file comparison remains cached.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Comparison failed: " + ex.Message;
        }
        finally
        {
            showComparisonProgress = false;
            showFolderProgress = false;
            _compareCancellation.Dispose();
            _compareCancellation = null;
            SnapshotManager.SetExternalBusy(false);
            _ = SnapshotManager.RefreshAsync();
            CancelCompareButton.IsEnabled = false;
            BaselineChoice.IsEnabled = true;
            CurrentChoice.IsEnabled = true;
            ScanButton.IsEnabled = true;
            BrowseButton.IsEnabled = true;
            UpdateCompareButtonState();
            UpdatePageButtons();
            UpdateFolderPageButtons();
        }
    }

    private void CancelCompareButton_Click(object sender, RoutedEventArgs e) =>
        _compareCancellation?.Cancel();

    private void ClearComparisonView()
    {
        _activeComparison = null;
        _activeFolderSummary = null;
        ReconciliationStatusText.Text =
            "Compare two saved snapshots to review reconciliation evidence.";
        ReconciliationDetailsText.Text = "";
        FolderTotalsText.Text = "No folder summary loaded";
        _pageOffset = 0;
        _folderOffset = 0;
        _folderGrowthFirst = true;
        ChangesGrid.ItemsSource = null;
        FolderGrid.ItemsSource = null;
        FolderPageIndicatorText.Text = "No folder summary loaded";
        FolderSortButton.Content = "Sort: growth";
        FolderSortButton.IsEnabled = false;
        PreviousFolderPageButton.IsEnabled = false;
        NextFolderPageButton.IsEnabled = false;
        PageIndicatorText.Text = "No comparison loaded";
        PreviousPageButton.IsEnabled = false;
        NextPageButton.IsEnabled = false;
    }

    private void UpdatePageButtons()
    {
        StoredComparison? report = _activeComparison;
        PreviousPageButton.IsEnabled =
            report is not null && _pageOffset > 0 && !_loadingPage &&
            _compareCancellation is null;
        NextPageButton.IsEnabled =
            report is not null && (long)_pageOffset + PageSize < report.ChangeCount &&
            !_loadingPage && _compareCancellation is null;
    }

    private async Task LoadChangePageAsync(int offset)
    {
        var store = _repository;
        var report = _activeComparison;
        if (store is null || report is null || _loadingPage)
            return;
        _loadingPage = true;
        UpdatePageButtons();
        try
        {
            ComparisonPage page = await Task.Run(() =>
                store.ReadComparisonPage(report.Id, offset, PageSize));
            if (_activeComparison?.Id != page.ComparisonId)
                return;
            _pageOffset = offset;
            ChangesGrid.ItemsSource = page.Changes.Select(c => new ChangeRow(
                c.Kind.ToString(), Signed(c.AllocatedDeltaBytes),
                c.BeforePaths.Count == 0 ? "—" : Bytes(c.BeforeAllocatedBytes),
                c.AfterPaths.Count == 0 ? "—" : Bytes(c.AfterAllocatedBytes),
                c.PrimaryPath)).ToList();

            long pages = (report.ChangeCount + PageSize - 1) / PageSize;
            long displayedPage = report.ChangeCount == 0 ? 0 : offset / PageSize + 1;
            PageIndicatorText.Text = $"Page {displayedPage:N0} of {pages:N0} · " +
                $"{report.ChangeCount:N0} changes";
        }
        finally
        {
            _loadingPage = false;
            UpdateCompareButtonState();
            UpdatePageButtons();
        }
    }

    private async void PreviousPageButton_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadChangePageAsync(Math.Max(0, _pageOffset - PageSize)); }
        catch (Exception ex) { StatusText.Text = "Page load failed: " + ex.Message; }
    }

    private async void NextPageButton_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadChangePageAsync(checked(_pageOffset + PageSize)); }
        catch (Exception ex) { StatusText.Text = "Page load failed: " + ex.Message; }
    }

    private void UpdateFolderPageButtons()
    {
        StoredFolderSummary? summary = _activeFolderSummary;
        bool ready = summary is not null &&
            !_loadingFolderPage && _compareCancellation is null;
        FolderSortButton.IsEnabled = ready;
        PreviousFolderPageButton.IsEnabled = ready && _folderOffset > 0;
        NextFolderPageButton.IsEnabled = ready &&
            (long)_folderOffset + PageSize < summary!.FolderCount;
    }

    private async Task LoadFolderPageAsync(int offset)
    {
        var store = _repository;
        var summary = _activeFolderSummary;
        if (store is null || summary is null || _loadingFolderPage)
            return;
        _loadingFolderPage = true;
        UpdateFolderPageButtons();
        try
        {
            FolderPage page = await Task.Run(() =>
                store.ReadFolderPage(summary.ComparisonId, offset,
                    PageSize, _folderGrowthFirst));
            if (_activeFolderSummary?.ComparisonId != page.ComparisonId)
                return;
            _folderOffset = offset;
            FolderGrid.ItemsSource = page.Folders.Select(x => new FolderRow(
                Signed(x.KnownNetDeltaBytes),
                Bytes(x.KnownGrowthBytes),
                Bytes(x.KnownReductionBytes),
                x.ChangedGroupCount.ToString("N0", CultureInfo.InvariantCulture),
                x.UnknownAllocationGroups.ToString("N0", CultureInfo.InvariantCulture),
                x.FolderPath)).ToList();

            long pages = (summary.FolderCount + PageSize - 1) / PageSize;
            long displayed = summary.FolderCount == 0 ? 0 : offset / PageSize + 1;
            FolderPageIndicatorText.Text =
                $"Page {displayed:N0} of {pages:N0} · " +
                $"{summary.FolderCount:N0} folders";
        }
        finally
        {
            _loadingFolderPage = false;
            UpdateFolderPageButtons();
        }
    }

    private async void PreviousFolderPageButton_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadFolderPageAsync(Math.Max(0, _folderOffset - PageSize)); }
        catch (Exception ex) { StatusText.Text = "Folder page failed: " + ex.Message; }
    }

    private async void NextFolderPageButton_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadFolderPageAsync(checked(_folderOffset + PageSize)); }
        catch (Exception ex) { StatusText.Text = "Folder page failed: " + ex.Message; }
    }

    private async void FolderSortButton_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingFolderPage || _activeFolderSummary is null)
            return;
        _folderGrowthFirst = !_folderGrowthFirst;
        FolderSortButton.Content =
            _folderGrowthFirst ? "Sort: growth" : "Sort: most freed";
        try { await LoadFolderPageAsync(0); }
        catch (Exception ex) { StatusText.Text = "Folder sort failed: " + ex.Message; }
    }

    private async void CoverageSnapshotChoice_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_repository is null) return;
        try { await LoadCoverageAsync(); }
        catch (Exception ex) { CoverageSummaryText.Text = "Coverage query failed: " + ex.Message; }
    }

    private async void CoverageFilterChoice_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_repository is null || _coverage is null) return;
        try { await LoadCoveragePageAsync(0); }
        catch (Exception ex) { CoverageSummaryText.Text = "Notice query failed: " + ex.Message; }
    }

    private IssueSeverity? SelectedCoverageFilter() =>
        CoverageFilterChoice.SelectedIndex switch
        {
            1 => IssueSeverity.Error,
            2 => IssueSeverity.Warning,
            3 => IssueSeverity.Info,
            _ => null
        };

    private long FilteredIssueCount(SnapshotCoverage coverage) =>
        SelectedCoverageFilter() switch
        {
            IssueSeverity.Error => coverage.ErrorCount,
            IssueSeverity.Warning => coverage.WarningCount,
            IssueSeverity.Info => coverage.InfoCount,
            _ => coverage.NoticeCount
        };

    private async Task LoadCoverageAsync()
    {
        var store = _repository;
        int version = ++_coverageRequestVersion;
        ++_coveragePageRequestVersion; // invalidate in-flight issue-page queries
        _coverage = null;
        _coveragePageOffset = 0;
        _coveragePageBusy = false;
        CoverageIssuesGrid.ItemsSource = null;
        CoverageCategoriesText.Text = "";
        CoveragePageIndicatorText.Text = "No scan notices loaded";
        UpdateCoveragePageButtons();

        if (store is null || CoverageSnapshotChoice.SelectedItem is not SnapshotChoice choice)
        {
            CoverageSummaryText.Text = "Select a saved snapshot to inspect its recorded coverage.";
            return;
        }

        CoverageSummaryText.Text = $"Loading coverage for snapshot #{choice.Id} …";
        SnapshotCoverage coverage = await Task.Run(() => store.LoadScanCoverage(choice.Id));
        if (version != _coverageRequestVersion ||
            (CoverageSnapshotChoice.SelectedItem as SnapshotChoice)?.Id != coverage.SnapshotId)
            return;

        _coverage = coverage;
        string scope = coverage.IsWholeVolume ? "Whole-volume scan root" : "Directory-scoped scan";
        CoverageSummaryText.Text =
            $"Snapshot #{coverage.SnapshotId} · {scope} · " +
            $"{coverage.FileCount:N0} observed files · " +
            $"{coverage.ErrorCount:N0} read errors · {coverage.WarningCount:N0} warnings · " +
            $"{coverage.InfoCount:N0} exclusions/info · " +
            $"{coverage.MissingAllocationCount:N0} files with unknown allocation · " +
            $"{coverage.MissingIdentityCount:N0} files with unknown identity.\n" +
            coverage.CoverageInterpretation;

        var displayedCategories = coverage.Categories.Take(9)
            .Select(c => $"{c.Severity}/{c.Code}: {c.Count:N0}");
        CoverageCategoriesText.Text = coverage.Categories.Count == 0
            ? "No scan notices recorded."
            : "Recorded issue categories: " +
              string.Join("  |  ", displayedCategories) +
              (coverage.Categories.Count > 9
                  ? $"  |  … {coverage.Categories.Count - 9:N0} more categories" : "");

        await LoadCoveragePageAsync(0);
    }

    private async Task LoadCoveragePageAsync(int offset)
    {
        var store = _repository;
        var coverage = _coverage;
        if (store is null || coverage is null) return;
        int version = ++_coveragePageRequestVersion;
        IssueSeverity? filter = SelectedCoverageFilter();
        _coveragePageBusy = true;
        UpdateCoveragePageButtons();
        try
        {
            ScanIssuePage page = await Task.Run(() =>
                store.ReadScanIssuePage(coverage.SnapshotId, offset, PageSize, filter));
            if (version != _coveragePageRequestVersion ||
                _coverage?.SnapshotId != page.SnapshotId)
                return;

            _coveragePageOffset = offset;
            CoverageIssuesGrid.ItemsSource = page.Issues;
            long count = FilteredIssueCount(coverage);
            long totalPages = (count + PageSize - 1) / PageSize;
            long currentPage = count == 0 ? 0 : offset / PageSize + 1;
            CoveragePageIndicatorText.Text =
                $"Page {currentPage:N0} of {totalPages:N0} · {count:N0} notices";
        }
        finally
        {
            if (version == _coveragePageRequestVersion)
            {
                _coveragePageBusy = false;
                UpdateCoveragePageButtons();
            }
        }
    }

    private void UpdateCoveragePageButtons()
    {
        var coverage = _coverage;
        bool ready = coverage is not null && !_coveragePageBusy;
        long total = coverage is null ? 0 : FilteredIssueCount(coverage);
        PreviousCoveragePageButton.IsEnabled = ready && _coveragePageOffset > 0;
        NextCoveragePageButton.IsEnabled = ready &&
            (long)_coveragePageOffset + PageSize < total;
    }

    private async void PreviousCoveragePageButton_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadCoveragePageAsync(Math.Max(0, _coveragePageOffset - PageSize)); }
        catch (Exception ex) { CoverageSummaryText.Text = "Page query failed: " + ex.Message; }
    }

    private async void NextCoveragePageButton_Click(object sender, RoutedEventArgs e)
    {
        try { await LoadCoveragePageAsync(checked(_coveragePageOffset + PageSize)); }
        catch (Exception ex) { CoverageSummaryText.Text = "Page query failed: " + ex.Message; }
    }

    private void RefreshShadowHistory()
    {
        if (_repository is null) return;
        ApplyShadowChoices(LoadShadowChoices(_repository));
    }

    private static ShadowChoice[] LoadShadowChoices(SqliteSnapshotRepository repository) =>
        repository.ListShadowStorageMeasurements(100)
            .Select(x => new ShadowChoice(x.Id, x.ObservedUtc, x.Status))
            .ToArray();

    private void ApplyShadowChoices(ShadowChoice[] choices)
    {
        _shadowHistoryUpdating = true;
        try
        {
            ShadowHistoryChoice.ItemsSource = choices;
            ShadowHistoryChoice.SelectedIndex = choices.Length > 0 ? 0 : -1;
        }
        finally
        {
            _shadowHistoryUpdating = false;
        }
        ShowSelectedShadowMeasurement();
    }

    private void ShadowHistoryChoice_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_shadowHistoryUpdating)
            ShowSelectedShadowMeasurement();
    }

    private void ShowSelectedShadowMeasurement()
    {
        var store = _repository;
        if (store is null || ShadowHistoryChoice.SelectedItem is not ShadowChoice selected)
        {
            ShadowSummaryText.Text = "No shadow-storage measurement selected.";
            ShadowAreasGrid.ItemsSource = null;
            return;
        }

        try
        {
            ShadowStorageMeasurement latest =
                store.LoadShadowStorageMeasurement(selected.Id);
            var previous = (ShadowHistoryChoice.ItemsSource as IEnumerable<ShadowChoice>)?
                .Where(x => x.Id < latest.Id).OrderByDescending(x => x.Id).FirstOrDefault();
            ShadowStorageMeasurement? earlier = previous is null ? null :
                store.LoadShadowStorageMeasurement(previous.Id);

            string volume = System.IO.Path.GetPathRoot(RootPathInput.Text.Trim()) ?? @"C:\";
            var delta = earlier is null ? null :
                ShadowStorageEvaluator.Compare(earlier, latest, volume);

            string beforeText = delta is null ? "no previous reading" :
                Bytes(delta.EarlierAllocatedBytes);
            string allocatedText = Bytes(latest.AllocatedOnDrive(volume));
            string usedText = Bytes(latest.UsedOnDrive(volume));
            string deltaText = delta is null ? "not available" :
                Signed(delta.AllocatedDeltaBytes);

            ShadowSummaryText.Text =
                $"Reading #{latest.Id} at {latest.ObservedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} " +
                $"({latest.Status}) · {latest.Areas.Count:N0} associations\n" +
                $"Allocated on {volume}: {allocatedText} · Used: {usedText} · " +
                $"Previous allocated: {beforeText} · Change: {deltaText}\n" +
                $"{latest.Diagnostic ?? "No WMI query errors recorded."}\n" +
                "Only comparable timestamped readings show a change. These values are not " +
                "subtracted from a historical unexplained residual.";

            ShadowAreasGrid.ItemsSource = latest.Areas.Select(x =>
                new ShadowAreaRow(
                    x.SourceDrive ?? x.SourceVolumeReference,
                    x.DiffDrive ?? x.DiffVolumeReference,
                    Bytes(x.UsedBytes), Bytes(x.AllocatedBytes),
                    Bytes(x.MaximumBytes))).ToArray();
        }
        catch (Exception ex)
        {
            ShadowSummaryText.Text = "Cannot load shadow-storage reading: " + ex.Message;
            ShadowAreasGrid.ItemsSource = null;
        }
    }

    private async void MeasureShadowButton_Click(object sender, RoutedEventArgs e)
    {
        var store = _repository;
        if (_shadowReadingInProgress || store is null) return;
        _shadowReadingInProgress = true;
        MeasureShadowButton.IsEnabled = false;
        ShadowSummaryText.Text = "Querying Windows WMI shadow-storage records …";
        try
        {
            ShadowStorageMeasurement measured =
                await Task.Run(store.MeasureShadowStorageNow);
            RefreshShadowHistory();
            StatusText.Text = $"Shadow-storage reading #{measured.Id} saved: " +
                $"{measured.Status}, {measured.Areas.Count:N0} associations.";
        }
        catch (Exception ex)
        {
            ShadowSummaryText.Text = "Shadow-storage measurement failed: " + ex.Message;
        }
        finally
        {
            _shadowReadingInProgress = false;
            MeasureShadowButton.IsEnabled = true;
        }
    }

    private void CopyVssCommandsButton_Click(object sender, RoutedEventArgs e)
    {
        string? drive = System.IO.Path.GetPathRoot(RootPathInput.Text.Trim());
        try
        {
            string commands = VssAdminGuidance.AdministratorCommands(drive ?? "");
            System.Windows.Clipboard.SetText(commands);
            VssAdminOutputText.Text =
                "Copied the following read-only commands. Open PowerShell as " +
                "administrator yourself and paste them there:\n\n" + commands +
                "\n\nCopying these commands does not elevate StorageChronicle.";
        }
        catch (Exception ex) when (ex is ArgumentException or
            System.Runtime.InteropServices.ExternalException)
        {
            VssAdminOutputText.Text =
                "Unable to copy administrator commands: " + ex.Message;
        }
    }

    private static bool? IsVssProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private async void CheckVssAdminButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vssAdminChecking) return;
        string input = RootPathInput.Text.Trim();
        string? drive = System.IO.Path.GetPathRoot(input);
        if (string.IsNullOrWhiteSpace(drive))
        {
            VssAdminOutputText.Text = "Choose a valid drive-root scan path first (for example C:\\).";
            return;
        }

        _vssAdminChecking = true;
        CheckVssAdminButton.IsEnabled = false;
        VssAdminOutputText.Text = "Running a read-only vssadmin list shadowstorage query …";
        try
        {
            VssAdminDiagnostic result = await VssAdminInspector.CheckAsync(drive);
            VssAdminOutputText.Text =
                $"Observed: {result.ObservedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
                $"Command: {result.Command}\n" +
                $"Exit code: {result.ExitCode?.ToString() ?? "not available"}\n" +
                (result.TimedOut ? "TIMEOUT: Query was terminated.\n" : "") +
                "\n" + (string.IsNullOrWhiteSpace(result.Output)
                    ? "(No standard output.)" : result.Output) +
                (string.IsNullOrWhiteSpace(result.Error)
                    ? "" : "\nERROR / DIAGNOSTICS:\n" + result.Error) +
                "\n\n" + VssAdminGuidance.Explain(result, IsVssProcessElevated());
        }
        catch (Exception ex)
        {
            VssAdminOutputText.Text = "Diagnostic failed: " + ex.Message;
        }
        finally
        {
            _vssAdminChecking = false;
            CheckVssAdminButton.IsEnabled = true;
        }
    }

    private static string FormatReconciliation(ReconciliationEvidence r)
    {
        var lines = new List<string>
        {
            "STORAGE RECONCILIATION — OBSERVATIONS, NOT CAUSAL ATTRIBUTION",
            "",
            $"Baseline: #{r.Baseline.SnapshotId} · {r.Baseline.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            $"Current:  #{r.Current.SnapshotId} · {r.Current.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            $"Scope:    {r.Current.RootPath}",
            "",
            $"Baseline free (end):              {Bytes(r.Baseline.FreeBytesAfter)}",
            $"Current free (end):               {Bytes(r.Current.FreeBytesAfter)}",
            $"Observed free-space loss:         {Signed(r.FreeSpaceLossBytes)}",
            $"Capacity change (current - old): {Signed(r.CapacityChangeBytes)}",
            $"Volume used-space change:        {Signed(r.VolumeUsedChangeBytes)}",
            $"Known file allocation delta:     {Signed(r.KnownFileAllocationDeltaBytes)}",
            $"UNEXPLAINED RESIDUAL:            {Signed(r.UnexplainedResidualBytes)}",
            $"Unknown changed file groups:     {r.UnknownChangedFileGroups:N0}",
            "",
            "FREE-SPACE CHANGE DURING SCANS (positive means loss)",
            $"During baseline scan:            {Signed(r.BaselineScanFreeSpaceLossBytes)}",
            $"Between scan intervals:          {Signed(r.BetweenScansFreeSpaceLossBytes)}",
            $"During current scan:             {Signed(r.CurrentScanFreeSpaceLossBytes)}",
            "",
            "RECORDED OBSERVATION LIMITATIONS",
            $"Baseline: {r.Baseline.FileCount:N0} files, {r.Baseline.ErrorCount:N0} read errors, " +
                $"{r.Baseline.MissingAllocationCount:N0} unknown allocation sizes",
            $"Current:  {r.Current.FileCount:N0} files, {r.Current.ErrorCount:N0} read errors, " +
                $"{r.Current.MissingAllocationCount:N0} unknown allocation sizes",
            ""
        };
        lines.AddRange(r.Limitations.Select(x => "• " + x));
        lines.Add("");
        lines.Add("This is not an itemized explanation of Windows-managed storage.");
        lines.Add("Do not add parent and child folder totals or delete system files based on the residual.");
        return string.Join(Environment.NewLine, lines);
    }

    private bool _drivesLoaded;
    private bool _dashboardReady;

    // Links from the dashboard keep unrelated drafts: they only switch pages and selections.
    private async Task OpenDriveAsync(string key)
    {
        ResultsTabs.SelectedItem = DiskJanitorPage;
        await EnsureDrivesAsync();
        foreach (var item in DriveTabs.Items.OfType<System.Windows.Controls.TabItem>())
        {
            if (item.Content is DiskJanitorTab tab && tab.Drive == key)
            {
                DriveTabs.SelectedItem = item;
                return;
            }
        }
    }

    private void OpenComparison(long baseline, long current)
    {
        ResultsTabs.SelectedItem = FileChangesPage;
        if ((CurrentChoice.ItemsSource as IEnumerable<SnapshotChoice>)?.FirstOrDefault(choice => choice.Id == current) is not { } currentChoice)
            return;
        CurrentChoice.SelectedItem = currentChoice;
        if ((BaselineChoice.ItemsSource as IEnumerable<SnapshotChoice>)?.FirstOrDefault(choice => choice.Id == baseline) is { } baselineChoice)
            BaselineChoice.SelectedItem = baselineChoice;
        ComparisonHintText.Text = $"Snapshots #{baseline} and #{current} are selected. Select Compare to build the report.";
        CompareButton.Focus();
    }

    private static string SystemMount =>
        Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

    // Creates drive profiles from the existing settings once (never changing them) and shows enrolled drives.
    private async Task EnsureDrivesAsync()
    {
        if (_drivesLoaded) return;
        _drivesLoaded = true;
        var janitor = JanitorEnvironment.Current;
        try
        {
            if (janitor.GetValue("InstallDirectory") is null)
            {
                AddDriveButton.IsEnabled = false;
                DriveProfilesText.Text = "Install DiskJanitor to add drives.";
                return;
            }
            string engine = janitor.ResolveInstallDirectory();
            string configuration = janitor.ConfigurationDirectory;
            var registry = janitor.Snapshot(["SystemSchedule", "DataSchedule", "SystemLastAutomaticCheck", "DataLastAutomaticCheck",
                "InstallDirectory", "ScheduleVersion"]);
            string system = SystemMount;
            var result = await Task.Run(() => DriveProfileMigration.Migrate(configuration, engine, registry, system,
                VolumeIdentity.TryVolumeId(system), Directory.Exists(@"D:\") ? VolumeIdentity.TryVolumeId(@"D:\") : null, DateTimeOffset.UtcNow));
            if (result.Status == MigrationStatus.Failed)
            {
                AddDriveButton.IsEnabled = false;
                DriveProfilesText.Text = result.Message;
                return;
            }
            foreach (var profile in result.Profiles!.Profiles.Where(profile => profile.Role == DriveRole.Extra))
                AddDriveTab(profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            AddDriveButton.IsEnabled = false;
            DriveProfilesText.Text = "Drive profiles are unavailable: " + ex.Message;
        }
    }

    private System.Windows.Controls.TabItem AddDriveTab(DriveProfile profile)
    {
        var tab = new DiskJanitorTab { Drive = profile.Key, Profile = profile };
        var item = new System.Windows.Controls.TabItem { Header = $"{profile.DisplayName} ({profile.Mount.TrimEnd('\\')})", Content = tab };
        System.Windows.Automation.AutomationProperties.SetName(item, $"{profile.DisplayName} drive");
        DriveTabs.Items.Add(item);
        return item;
    }

    private async void AddDrive_Click(object sender, RoutedEventArgs e)
    {
        var janitor = JanitorEnvironment.Current;
        try
        {
            string configuration = janitor.ConfigurationDirectory;
            var set = DriveProfileSet.Load(configuration) ?? throw new InvalidDataException("Open the DiskJanitor tab again to prepare drive profiles.");
            string system = SystemMount;
            var volumes = await Task.Run(() => VolumeIdentity.Discover(system));
            var enrolled = set.Profiles.Select(profile => profile.VolumeId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (AddDriveDialog.Ask(this, volumes, enrolled) is not { } choice)
                return;
            var (next, profile, rules) = DriveProfileMigration.Enroll(set, choice.Candidate, choice.Name, DateTimeOffset.UtcNow);
            // The rule file exists before the profile refers to it; automatic checks start off.
            DiskJanitorDataPlan.Save(Path.Combine(configuration, "drives"), profile.Key + ".json", rules, null);
            next.Save(configuration);
            janitor.SetValue(profile.ScheduleValue, new DiskJanitorSchedule(false, 30).Serialize(), Microsoft.Win32.RegistryValueKind.String);
            DriveTabs.SelectedItem = AddDriveTab(profile);
            DriveProfilesText.Text = $"Added {profile.DisplayName}. Preview and save its rules, then turn on automatic checks if you want them.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            DriveProfilesText.Text = ex.Message;
        }
    }

    private bool _closeAfterCleanup;

    // Closing during DiskJanitor work offers to keep the window open or to stop after the current
    // file and close once the engine has written its final report. Other processes are never killed.
    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (CleanupCoordinator.Active is not { } operation)
            return;
        e.Cancel = true;
        if (_closeAfterCleanup)
            return;
        bool? stop = ChoiceDialog.Show(this, "DiskJanitor is still working",
            $"{operation.Description} is still running.\n\nCancel and close stops after the current file, records what was done " +
            "and then closes StorageChronicle. Keep window open lets it finish.",
            ("Keep window open", false, true), ("Cancel and close", true, false));
        if (stop != true)
            return;
        _closeAfterCleanup = true;
        operation.RequestStop();
        StatusText.Text = "Stopping DiskJanitor after the current file…";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Title = $"StorageChronicle — stopping after the current file ({watch.Elapsed.TotalSeconds:N0} s)";
        timer.Start();
        await CleanupCoordinator.WhenIdle();
        timer.Stop();
        Close();
    }

    private static string Signed(long? value) => value is null
        ? "unknown" : (value > 0 ? "+" : "") + Bytes(value);

    private static string Bytes(long? bytes)
    {
        if (bytes is null) return "unknown";
        double amount = Math.Abs((double)bytes.Value);
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        int unit = 0;
        while (amount >= 1024 && unit < units.Length - 1)
        {
            amount /= 1024;
            unit++;
        }
        return (bytes < 0 ? "-" : "") +
            amount.ToString(unit == 0 ? "N0" : "N2", CultureInfo.InvariantCulture) +
            " " + units[unit];
    }
}
