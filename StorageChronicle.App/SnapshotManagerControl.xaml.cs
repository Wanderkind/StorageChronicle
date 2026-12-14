using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>Snapshot history, cached reports, database storage and optional retention.</summary>
public partial class SnapshotManagerControl : UserControl
{
    private sealed record SnapshotRow(long Id, string Taken, string Root, string Files, string Coverage, string Protection,
        string Reports, bool IsProtected);
    private sealed record ReportRow(long Id, string Pair, string Created, string Changes, string Folders);

    private SqliteSnapshotRepository? _repository;
    private bool _busy;
    private bool _externalBusy;
    private int _loadVersion;
    private readonly RetentionPreviewCoordinator _retentionPreviews = new();
    private RetentionAuthorization? _savedRetention;
    private bool _loadingRetention;
    private int? _savedBackupKeep;

    public SnapshotManagerControl() => InitializeComponent();

    /// <summary>Raised after stored history changed, so other views refresh and drop stale results.</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>Raised when maintenance starts or ends, so scans and comparisons wait.</summary>
    public event EventHandler<bool>? BusyChanged;

    internal bool IsBusy => _busy;

    internal async Task AttachAsync(SqliteSnapshotRepository repository)
    {
        _repository = repository;
        _retentionPreviews.Invalidate();
        await RefreshAsync();
    }

    /// <summary>Scans and comparisons in progress disable maintenance.</summary>
    internal void SetExternalBusy(bool busy)
    {
        _externalBusy = busy;
        UpdateButtons();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateButtons();
        BusyChanged?.Invoke(this, busy);
    }

    private void UpdateButtons()
    {
        bool ready = _repository is not null && !_busy && !_externalBusy;
        var snapshots = SnapshotsGrid.SelectedItems.OfType<SnapshotRow>().ToList();
        ProtectButton.IsEnabled = ready && snapshots.Any(row => !row.IsProtected);
        UnprotectButton.IsEnabled = ready && snapshots.Any(row => row.IsProtected);
        RemoveButton.IsEnabled = ready && snapshots.Count > 0;
        ClearSelectedReportsButton.IsEnabled = ready && ReportsGrid.SelectedItems.Count > 0;
        ClearOldReportsButton.IsEnabled = CompactButton.IsEnabled = PreviewRetentionButton.IsEnabled = ready;
        string? contextKey = _repository is { } currentStore ? RetentionContextKey(currentStore, _loadVersion) : null;
        SaveRetentionButton.IsEnabled = ready && ReadRetentionDraft(out _) is { } draft &&
            _retentionPreviews.TryAuthorizeSave(draft, contextKey, out _);
        SaveBackupKeepButton.IsEnabled = ready && ReadBackupKeepDraft(out _, out _);
        ReviewBackupsButton.IsEnabled = ready && _savedBackupKeep is not null;
    }

    internal async Task RefreshAsync()
    {
        var store = _repository;
        if (store is null)
            return;
        int version = ++_loadVersion;
        _retentionPreviews.SetContext(RetentionContextKey(store, version));
        try
        {
            string backupFolder = BackupFolder(store);
            var (snapshots, reports, storage, retention, backups, keep) = await Task.Run(() =>
                (store.ListForManager(), store.ListComparisonsForManager(), store.MeasureStorage(), store.ReadRetentionAuthorization(),
                 store.ListManagedBackups(backupFolder), store.ReadBackupKeepCount()));
            if (version != _loadVersion || !ReferenceEquals(_repository, store))
                return; // a newer refresh or repository attach is in flight
            SnapshotsGrid.ItemsSource = snapshots.Select(row => new SnapshotRow(row.Id,
                row.StartedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), row.RootPath,
                row.FileCount.ToString("N0", CultureInfo.CurrentCulture),
                row.ErrorCount == 0 ? (row.WarningCount == 0 ? "No read errors" : $"{row.WarningCount:N0} warnings") : $"{row.ErrorCount:N0} read errors",
                row.Protected ? "Protected" : "—", row.DependentComparisons.ToString("N0", CultureInfo.CurrentCulture), row.Protected)).ToList();
            ReportsGrid.ItemsSource = reports.Select(row => new ReportRow(row.Id, $"#{row.BaselineId} → #{row.CurrentId}",
                row.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), row.ChangeCount.ToString("N0", CultureInfo.CurrentCulture),
                row.HasFolderSummary ? "Included" : "—")).ToList();
            ShowStorage(store, storage);
            _savedRetention = retention;
            _retentionPreviews.SetContext(RetentionContextKey(store, version));
            _loadingRetention = true;
            try
            {
                RetentionEnabled.IsChecked = retention.IsAuthorized;
                RetentionDays.Text = retention.Policy.MaxAgeDays.ToString(CultureInfo.InvariantCulture);
                RetentionKeep.Text = retention.Policy.MinimumPerRoot.ToString(CultureInfo.InvariantCulture);
                RetentionText.Text = DescribeRetentionState(retention);
            }
            finally
            {
                _loadingRetention = false;
            }
            ShowBackups(backupFolder, backups, keep);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            ManagerStatusText.Text = "Could not read snapshot history: " + ex.Message;
        }
        UpdateButtons();
    }

    private void ShowStorage(SqliteSnapshotRepository store, DatabaseStorage storage)
    {
        StorageText.Text = $"File {Mib(storage.DatabaseBytes)}" +
            (storage.WalBytes > 0 ? $" · write-ahead log {Mib(storage.WalBytes)}" : "") +
            (storage.JournalBytes > 0 ? $" · journal {Mib(storage.JournalBytes)}" : "") +
            $" · {Mib(storage.ReusableBytes)} of free pages. Compact rewrites the file after a verified backup.";
        StorageText.ToolTip = $"{store.DatabasePath}\nRemoving history frees pages for reuse without shrinking the file; Compact database " +
            "rewrites it after a verified backup. Never delete the live database or its -wal/-journal files.";
        System.Windows.Automation.AutomationProperties.SetHelpText(StorageText, (string)StorageText.ToolTip);
    }

    private static string BackupFolder(SqliteSnapshotRepository store) => Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "backups");

    private void ShowBackups(string folder, IReadOnlyList<ManagedBackup> backups, int? keep)
    {
        _savedBackupKeep = keep;
        BackupKeep.Text = keep?.ToString(CultureInfo.CurrentCulture) ?? "";
        var verified = backups.Where(item => item.Status == BackupStatus.Verified).ToList();
        string summary = verified.Count == 0
            ? "No verified StorageChronicle backups are recorded for this database."
            : $"{verified.Count:N0} verified StorageChronicle backup(s), {Mib(verified.Sum(item => item.SizeBytes))}; newest " +
              $"{verified[0].VerifiedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}.";
        BackupsText.ToolTip = folder;
        int unavailable = backups.Count - verified.Count;
        if (unavailable > 0)
            summary += $" {unavailable:N0} recorded backup(s) are missing, changed or unsafe and will never be removed.";
        BackupsText.Text = summary + " Other files there are never touched. " +
            (keep is null ? "Removal is off until you save a keep count." : "Review lists exactly what would be removed and asks first.");
    }

    private bool ReadBackupKeepDraft(out int? keep, out string? error)
    {
        keep = null;
        error = null;
        string text = BackupKeep.Text.Trim();
        if (text.Length == 0)
            return true;
        if (int.TryParse(text, NumberStyles.None, CultureInfo.CurrentCulture, out int value) && value is >= 1 and <= SqliteSnapshotRepository.MaximumBackupKeepCount)
        {
            keep = value;
            return true;
        }
        error = $"Keep from 1 to {SqliteSnapshotRepository.MaximumBackupKeepCount} verified backups, or leave it empty to turn removal off.";
        return false;
    }

    private void BackupKeep_Changed(object sender, TextChangedEventArgs e)
    {
        if (BackupsText is null) return;
        if (!ReadBackupKeepDraft(out _, out string? error))
            BackupsText.Text = error;
        UpdateButtons();
    }

    private async void SaveBackupKeep_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store || !ReadBackupKeepDraft(out int? keep, out _)) return;
        await RunAsync(() => { store.SaveBackupKeepCount(keep); return null; },
            keep is null ? "Backup removal is off. No backup will be proposed for removal."
                : $"Saved. Reviewing old backups will propose all but the newest {keep:N0} verified backup(s). Nothing was deleted.",
            changesHistory: false);
    }

    private async void ReviewBackups_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store || _savedBackupKeep is not { } keep) return;
        string folder = BackupFolder(store);
        BackupPrunePlan plan;
        try { plan = await Task.Run(() => store.PlanBackupPrune(folder, keep)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or Microsoft.Data.Sqlite.SqliteException or PlatformNotSupportedException)
        {
            BackupsText.Text = "Could not review backups: " + ex.Message;
            return;
        }
        if (plan.Candidates.Count == 0 || plan.NewestRetained is null)
        {
            BackupsText.Text = $"Nothing to remove: there are no more than {keep:N0} verified backup(s) made by StorageChronicle.";
            return;
        }
        var lines = plan.Candidates.Take(20).Select(item =>
            $"• {Path.GetFileName(item.Path)} — {Mib(item.SizeBytes)}, verified {item.VerifiedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}");
        string more = plan.Candidates.Count > 20 ? $"\n• …and {plan.Candidates.Count - 20:N0} more" : "";
        string message = $"Delete {plan.Candidates.Count:N0} old backup(s) from\n{folder}?\n\n{string.Join("\n", lines)}{more}\n\n" +
            $"Total: {Mib(plan.TotalBytes)}. The newest {plan.RetainedCount:N0} verified backup(s) are kept; the newest recovery point is " +
            $"{Path.GetFileName(plan.NewestRetained.Path)} ({plan.NewestRetained.VerifiedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}).\n\n" +
            "Each file is checked again immediately before deletion; any changed, moved or linked file stops the removal. Deleted backups cannot be recovered.";
        if (ChoiceDialog.Show(Window.GetWindow(this), "Delete old backups?", message,
                ("Cancel", false, true), ($"Delete {plan.Candidates.Count:N0} backup(s)", true, false)) != true)
        {
            BackupsText.Text = "Cancelled. No backup was deleted.";
            return;
        }
        await RunAsync(() => store.ApplyBackupPrune(plan, CancellationToken.None), null, changesHistory: false);
    }

    private static string Mib(long bytes) => (bytes / 1048576d).ToString("N1", CultureInfo.CurrentCulture) + " MiB";

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void Protect_Click(object sender, RoutedEventArgs e) => await SetProtectionAsync(true);

    private async void Unprotect_Click(object sender, RoutedEventArgs e) => await SetProtectionAsync(false);

    private async Task SetProtectionAsync(bool value)
    {
        if (_repository is not { } store) return;
        var ids = SnapshotsGrid.SelectedItems.OfType<SnapshotRow>().Select(row => row.Id).ToList();
        await RunAsync(() => { foreach (long id in ids) store.SetProtected(id, value); return null; },
            value ? $"Protected {ids.Count:N0} snapshot(s)." : $"Unprotected {ids.Count:N0} snapshot(s).", changesHistory: false);
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store) return;
        var ids = SnapshotsGrid.SelectedItems.OfType<SnapshotRow>().Select(row => row.Id).ToArray();
        SnapshotRemovalPlan plan;
        try { plan = await Task.Run(() => store.PlanSnapshotRemoval(ids)); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            ManagerStatusText.Text = ex.Message;
            return;
        }
        string list = string.Join("\n", plan.Snapshots.Take(15).Select(row =>
            $"  #{row.Id} · {row.StartedUtc.ToLocalTime():g} · {row.RootPath} · {row.FileCount:N0} files"));
        if (plan.Snapshots.Count > 15) list += $"\n  … and {plan.Snapshots.Count - 15:N0} more";
        string message = $"Remove {plan.SnapshotIds.Count:N0} snapshot(s) from StorageChronicle's history?\n\n{list}\n\n" +
            $"{plan.DependentComparisonIds.Count:N0} cached comparison report(s) that use them will also be removed. " +
            "This affects only stored history: scanned files and folders are not touched. It cannot be undone except from a backup.";
        if (ChoiceDialog.Show(Window.GetWindow(this), "Remove snapshots from history?", message,
                ("Cancel", false, true), ("Remove from history", true, false)) != true)
            return;
        await RunAsync(() => store.ApplySnapshotRemoval(plan, CancellationToken.None), null, changesHistory: true);
    }

    private async void ClearSelectedReports_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store) return;
        var ids = ReportsGrid.SelectedItems.OfType<ReportRow>().Select(row => row.Id).ToArray();
        await ClearReportsAsync(store, () => store.PlanComparisonCachePrune(null, ids));
    }

    private async void ClearOldReports_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store) return;
        if (!int.TryParse(ReportAgeInput.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int days) || days < 0 || days > 36500)
        {
            ManagerStatusText.Text = "Enter the report age in whole days.";
            return;
        }
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
        await ClearReportsAsync(store, () => store.PlanComparisonCachePrune(cutoff, null));
    }

    private async Task ClearReportsAsync(SqliteSnapshotRepository store, Func<ComparisonCachePlan> planner)
    {
        ComparisonCachePlan plan;
        try { plan = await Task.Run(planner); }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException) { ManagerStatusText.Text = ex.Message; return; }
        if (plan.ComparisonIds.Count == 0)
        {
            ManagerStatusText.Text = "No cached reports match.";
            return;
        }
        string message = $"Clear {plan.ComparisonIds.Count:N0} cached comparison report(s) ({plan.ChangeRows:N0} change rows, " +
            $"{plan.FolderRows:N0} folder rows)?\n\nSnapshots are kept. Comparing the same snapshots again regenerates a report.";
        if (ChoiceDialog.Show(Window.GetWindow(this), "Clear cached reports?", message, ("Cancel", false, true), ("Clear reports", true, false)) != true)
            return;
        await RunAsync(() => store.ApplyComparisonCachePrune(plan, CancellationToken.None), null, changesHistory: true);
    }

    private async void Compact_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store) return;
        string backups = Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "backups");
        string message = "Compact the snapshot database now?\n\nStorageChronicle first writes a verified backup to\n" + backups +
            "\nthen rewrites the database to release free pages. The backup is kept as a full copy, so total disk use can grow even " +
            "when the database shrinks; no existing backup is removed. It needs free space for the backup and a full rewrite, " +
            "and it refuses to start without it. Close other StorageChronicle windows first. Scans and comparisons wait until it finishes.";
        if (ChoiceDialog.Show(Window.GetWindow(this), "Compact database?", message, ("Cancel", false, true), ("Back up and compact", true, false)) != true)
            return;
        await RunAsync(() => store.Compact(backups, FreeSpace, CancellationToken.None), null, changesHistory: false);
    }

    private static long? FreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? null : new DriveInfo(root) is { IsReady: true } drive ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private RetentionPolicy? ReadRetentionDraft(out string? error)
    {
        error = null;
        if (!int.TryParse(RetentionDays.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int days) ||
            !int.TryParse(RetentionKeep.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int keep))
        {
            error = "Enter whole numbers for the age and the snapshots to keep.";
            return null;
        }
        var policy = new RetentionPolicy(RetentionEnabled.IsChecked == true, days, keep);
        try { policy.Validate(); }
        catch (ArgumentException ex) { error = ex.Message; return null; }
        return policy;
    }

    private static string DescribeRetentionState(RetentionAuthorization retention) => retention.State switch
    {
        RetentionAuthorizationState.Enabled =>
            "Automatic retention is on. Protected snapshots are always kept. Retention runs only after a successful scan and never from DiskJanitor or a scheduled task.",
        RetentionAuthorizationState.Disabled =>
            "Automatic retention is off. Protected snapshots are always kept. Check the box, preview impact and save to turn it on.",
        RetentionAuthorizationState.Invalid =>
            $"Automatic retention is paused ({retention.Reason}). Preview impact and save to enable again, or save unchecked to turn it off.",
        _ =>
            "Off by default. Protected snapshots are always kept. Retention runs only after a successful scan and never from DiskJanitor or a scheduled task."
    };

    private static string RetentionContextKey(SqliteSnapshotRepository store, int loadVersion) =>
        $"{store.DatabaseId}|{store.DatabasePath}|{loadVersion}";

    private void Retention_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingRetention)
            return;
        _retentionPreviews.Invalidate();
        if (RetentionText is not null)
        {
            if (RetentionEnabled.IsChecked == true)
                RetentionText.Text = "Preview the impact before saving automatic retention.";
            else if (_savedRetention is { State: RetentionAuthorizationState.Invalid } invalid)
                RetentionText.Text = DescribeRetentionState(invalid);
        }
        UpdateButtons();
    }

    private async void PreviewRetention_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store) return;
        if (ReadRetentionDraft(out string? error) is not { } draft)
        {
            _retentionPreviews.Invalidate();
            RetentionText.Text = error ?? "";
            UpdateButtons();
            return;
        }
        var request = _retentionPreviews.BeginPreview(draft);
        RetentionText.Text = "Previewing retention impact…";
        UpdateButtons();
        try
        {
            var plan = await Task.Run(() => store.PlanRetention(request.Draft with { Enabled = true }, DateTimeOffset.UtcNow));
            if (!ReferenceEquals(_repository, store))
                return;
            var currentDraft = ReadRetentionDraft(out _);
            if (!_retentionPreviews.TryComplete(request, plan, currentDraft))
                return;
            RetentionText.Text = plan.SnapshotIds.Count == 0
                ? "With these settings, retention would remove nothing now. Protected snapshots are always kept."
                : $"With these settings, retention would now remove {plan.SnapshotIds.Count:N0} snapshot(s) " +
                  $"(#{string.Join(", #", plan.SnapshotIds.Take(20))}{(plan.SnapshotIds.Count > 20 ? ", …" : "")}) and " +
                  $"{plan.DependentComparisonIds.Count:N0} dependent report(s) after the next successful scan.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!ReferenceEquals(_repository, store) || !_retentionPreviews.TryFail(request))
                return;
            RetentionText.Text = "Could not preview retention: " + ex.Message;
        }
        UpdateButtons();
    }

    private async void SaveRetention_Click(object sender, RoutedEventArgs e)
    {
        if (_repository is not { } store)
            return;
        if (ReadRetentionDraft(out string? error) is not { } draft)
        {
            _retentionPreviews.Invalidate();
            RetentionText.Text = error ?? "";
            UpdateButtons();
            return;
        }
        string contextKey = RetentionContextKey(store, _loadVersion);
        if (!_retentionPreviews.TryAuthorizeSave(draft, contextKey, out var policyToSave) || policyToSave is null)
        {
            RetentionText.Text = "Preview the impact of the current settings before saving automatic retention.";
            UpdateButtons();
            return;
        }
        RetentionSaveResult? saved = null;
        await RunAsync(() => { saved = store.SaveRetentionPolicy(policyToSave); return null; },
            policyToSave.Enabled ? "Automatic retention is on. It runs after each successful scan." : "Automatic retention is off from now on.",
            changesHistory: false);
        // Report the real commit order: a removal that committed before this save is not undone by it.
        if (!policyToSave.Enabled && saved?.LastAutomaticRemovalUtc is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(10))
            ManagerStatusText.Text += $" An automatic removal had already committed at {last.ToLocalTime():T}, before this change; it is not undone.";
    }

    private async Task RunAsync(Func<MaintenanceReport?> work, string? success, bool changesHistory)
    {
        if (_busy) return;
        SetBusy(true);
        ManagerStatusText.Text = "Working…";
        try
        {
            var report = await Task.Run(work);
            ManagerStatusText.Text = report?.Message ?? success ?? "Done.";
            if (report is { Committed: true, Completed: false })
                ManagerStatusText.Text = "Committed, but incomplete: " + report.Message;
            if (report?.BackupPath is { } backup)
                ManagerStatusText.Text += $" Backup: {backup}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or KeyNotFoundException or ArgumentException
            or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException
            or PlatformNotSupportedException)
        {
            ManagerStatusText.Text = "Nothing was changed: " + ex.Message;
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync();
            if (changesHistory)
                HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
