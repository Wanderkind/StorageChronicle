using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>Reviewed manual cleanup: preview, selection, stop mode, run, cancellation and history.</summary>
public partial class DiskJanitorTab
{
    private sealed record Review(CleanupPlan Plan, byte[] Bytes, string Digest);

    private Review? _review;
    private CleanupSelection? _lastSelection;
    private CleanupEngineCompatibilityResult _compatibility = new(false, "Checking the DiskJanitor engine…");
    private long? _currentFree;
    private readonly DispatcherTimer _stoppingTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private string EngineDrive => Drive;

    // Enrolled drives are found by volume identity; the saved letter is only a fallback label.
    private string VolumeRoot => IsEnrolledDrive
        ? (Profile is { VolumeId: { } id } ? VolumeIdentity.FindMount(id) : null) ?? Profile?.Mount ?? @"?:\"
        : IsDataDrive ? @"D:\" : Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

    private bool DriveConnected => !IsEnrolledDrive || (Profile is { VolumeId: { } id } && VolumeIdentity.FindMount(id) is not null);

    private CleanupMode SelectedMode => ModeChoice.SelectedIndex switch
    {
        1 => CleanupMode.FreeAmount,
        2 => CleanupMode.AllSelected,
        _ => CleanupMode.ReachTarget
    };

    private long? SavedTargetBytes => IsDataDrive
        ? _saved is { } saved ? saved.Plan.TargetGiB * CleanupPolicy.GiB : null
        : _savedSettings is { } settings ? settings.TargetGiB * CleanupPolicy.GiB : null;

    private string EngineScript() => IsDataDrive ? CheckEngine() : EnsureEngineScript();

    private string EnsureEngineScript()
    {
        EnsureEnginePath();
        return EnginePath;
    }

    private void UpdateEngineStatus()
    {
        try
        {
            string directory = Janitor.ResolveInstallDirectory();
            var files = new List<string> { "Invoke-DiskJanitor.ps1", "CleanupEngine.ps1" };
            if (IsEnrolledDrive && !ReadEngineHeader(Path.Combine(directory, "Invoke-DiskJanitor.ps1"))
                    .Contains("# DiskJanitor capability: enrolled-drives-v1", StringComparer.Ordinal))
                throw new IOException("Install the matching DiskJanitor engine to manage enrolled drives.");
            if (IsDataDrive) files.Add("DataDriveCleanup.ps1");
            HashSet<string>? common = null;
            string? version = null;
            foreach (string name in files)
            {
                var file = new FileInfo(Path.Combine(directory, name));
                var capabilities = new HashSet<string>(StringComparer.Ordinal);
                if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    foreach (string line in ReadEngineHeader(file.FullName))
                    {
                        if (line.StartsWith("# DiskJanitor capability: ", StringComparison.Ordinal))
                            capabilities.Add(line["# DiskJanitor capability: ".Length..].Trim());
                        else if (line.StartsWith("# DiskJanitor engine version: ", StringComparison.Ordinal) && name == "Invoke-DiskJanitor.ps1")
                            version = line["# DiskJanitor engine version: ".Length..].Trim();
                    }
                }
                common = common is null ? capabilities : common.Intersect(capabilities, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            }
            _compatibility = CleanupEngineCompatibility.Evaluate(common ?? [], version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _compatibility = new(false, "DiskJanitor is not installed. Snapshot features remain available. " + ex.Message);
        }
        EngineText.Text = $"StorageChronicle {AppVersion.Display} · {_compatibility.Message}" +
            (Janitor.IsSandbox ? " · TEST SANDBOX" : "");
        UpdateButtons();
    }

    private void ClearReview(string? message)
    {
        if (_review is not null && PreviewPane.Selection is { } selection)
            _lastSelection = selection;
        _review = null;
        PreviewPane.ShowMessage("Preview eligible files to review them here. Nothing is deleted by a preview.");
        if (message is not null)
            OperationText.Text = message;
        if (ProjectionText is not null)
            UpdateRunButton();
    }

    private void ReviewOnly_Changed(object sender, RoutedEventArgs e)
    {
        bool only = ReviewOnlyToggle.IsChecked == true;
        SettingsRow.MinHeight = only ? 0 : 60;
        SettingsRow.Height = only ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SettingsScroll.Visibility = Splitter.Visibility = only ? Visibility.Collapsed : Visibility.Visible;
        ReviewOnlyToggle.Content = only ? "Show settings" : "Show review only";
    }

    private void ShowProgress(bool visible)
    {
        Progress.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Announcer.Announce(OperationText); // start and end of each long operation
    }

    private void Mode_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_initialized) UpdateButtons();
    }

    private void Amount_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_initialized) UpdateButtons();
    }

    private long? RequestedBytes(out string? error)
    {
        error = null;
        if (SelectedMode != CleanupMode.FreeAmount)
            return null;
        return CleanupPolicy.TryParseGiB(AmountInput.Text, CultureInfo.CurrentCulture, out long bytes, out error) ? bytes : null;
    }

    private void UpdateRunButton()
    {
        if (RunButton is null) return;
        if (_review is not { } review || PreviewPane.Selection is not { } selection)
        {
            RunButton.IsEnabled = false;
            ProjectionText.Text = "";
            return;
        }
        var mode = SelectedMode;
        long? requested = RequestedBytes(out string? amountError);
        long free = _currentFree ?? review.Plan.FreeBytes;
        var lengths = SelectedLengths(review.Plan, selection);
        var check = CleanupPolicy.CanRun(mode, free, review.Plan.TargetBytes, lengths.Count, requested);
        bool ready = !Busy && review.Plan.Complete && _compatibility.CanRun && SettingsMatchSaved() && check.Allowed;
        RunButton.IsEnabled = ready;
        if (!review.Plan.Complete)
        {
            ProjectionText.Text = "This preview is incomplete, so cleanup cannot run. Preview again.";
            return;
        }
        if (mode == CleanupMode.FreeAmount && amountError is not null && !string.IsNullOrWhiteSpace(AmountInput.Text))
        {
            ProjectionText.Text = amountError;
            return;
        }
        if (!check.Allowed)
        {
            ProjectionText.Text = check.Message;
            return;
        }
        var projection = CleanupPolicy.Project(mode, free, review.Plan.TargetBytes, requested, lengths);
        ProjectionText.Text = DescribeProjection(mode, projection, review.Plan.TargetBytes, free);
    }

    private static List<long> SelectedLengths(CleanupPlan plan, CleanupSelection selection)
    {
        var byId = plan.Entries.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        return RequestedIds(selection).Select(id => byId[id].Length).ToList();
    }

    // Each file is requested once, at its earliest approved priority.
    private static string[] RequestedIds(CleanupSelection selection)
    {
        var duplicates = CleanupReview.Duplicates(selection.Plan);
        return selection.SelectedIds.Where(id => !duplicates.Contains(id)).ToArray();
    }

    private static string DescribeProjection(CleanupMode mode, CleanupProjection projection, long target, long free)
    {
        string goal = mode switch
        {
            CleanupMode.ReachTarget => $"About {Format(projection.BytesNeeded)} is needed to reach the {CleanupPolicy.FormatGiB(target)} target.",
            CleanupMode.FreeAmount => $"Goal: free {Format(projection.BytesNeeded)} more than the {Format(free)} free now.",
            _ => $"All {projection.EntriesNeeded:N0} selected files ({Format(projection.SelectedBytes)}) may be removed, even above the target."
        };
        if (mode == CleanupMode.AllSelected)
            return goal;
        string stop = $" Expected to stop after about {projection.EntriesNeeded:N0} file(s), near {Format(projection.ProjectedFreeBytes)} free";
        if (projection.PossibleOvershootBytes > 0)
            stop += $" (the last file can overshoot by up to {Format(projection.PossibleOvershootBytes)})";
        stop += ".";
        if (projection.ShortfallBytes > 0)
            stop = $" The selection is about {Format(projection.ShortfallBytes)} short of the goal; unselected files are never added.";
        return goal + stop + " Measured free space can differ from file sizes.";
    }

    private static string Format(long? bytes) => bytes is { } value ? CleanupPreviewControl.Format(value) : "unknown";

    private async Task RefreshVolumeAsync()
    {
        string root = VolumeRoot;
        long? target = SavedTargetBytes;
        try
        {
            var (free, total) = await Task.Run(() =>
            {
                var drive = new DriveInfo(root);
                return drive.IsReady ? ((long?)drive.AvailableFreeSpace, (long?)drive.TotalSize) : (null, null);
            });
            _currentFree = free;
            string targetText = target is { } t ? $" · target {CleanupPolicy.FormatGiB(t)}" : "";
            string name = Profile is { } profile ? $"{profile.DisplayName} · " : "";
            if (!DriveConnected)
            {
                _currentFree = null;
                VolumeText.Text = $"{name}not connected. Cleanup and automatic checks are paused; settings and history are kept.";
                UpdateRunButton();
                return;
            }
            VolumeText.Text = free is null
                ? $"{name}{root.TrimEnd('\\')} is unavailable (offline or not ready){targetText}"
                : $"{name}{root.TrimEnd('\\')} · {CleanupPolicy.FormatGiB(free)} free of {CleanupPolicy.FormatGiB(total)}{targetText} · measured {DateTime.Now:t}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _currentFree = null;
            VolumeText.Text = $"{root.TrimEnd('\\')} free space is unavailable: {ex.Message}";
        }
        UpdateRunButton();
    }

    private IProgress<CleanupProgress> ProgressReporter() => new Progress<CleanupProgress>(update =>
    {
        if (CleanupCoordinator.Active is { StopRequested: true })
            return;
        bool phaseChanged = _lastPhase != update.Phase;
        _lastPhase = update.Phase;
        OperationText.Text = update.Phase switch
        {
            "inventory" => $"Checking eligible files… {update.Rule} · {update.Eligible:N0} eligible so far. Nothing is deleted by this check.",
            "execute" => $"Removing reviewed files… {update.Removed:N0} removed ({Format(update.RemovedBytes)}), {update.Skipped:N0} skipped.",
            _ => update.Message ?? OperationText.Text
        };
        if (phaseChanged) Announcer.Announce(OperationText);
    });

    private string? _lastPhase;

    private void Cancel_Click(object sender, RoutedEventArgs e) => RequestStop();

    internal void RequestStop()
    {
        if (CleanupCoordinator.Active is not { Owner: var owner } operation || owner != Drive)
            return;
        operation.RequestStop();
        _stoppingTimer.Tick -= StoppingTick;
        _stoppingTimer.Tick += StoppingTick;
        _stoppingTimer.Start();
        StoppingTick(this, EventArgs.Empty);
    }

    private void StoppingTick(object? sender, EventArgs e)
    {
        if (CleanupCoordinator.Active is not { StopRequested: true } operation || operation.Owner != Drive)
        {
            _stoppingTimer.Stop();
            return;
        }
        OperationText.Text = $"Stopping after the current file… ({operation.StoppingFor.TotalSeconds:N0} s)";
    }

    private async void Preview_Click(object sender, RoutedEventArgs e) => await PreviewAsync();

    private async Task PreviewAsync()
    {
        using var operation = CleanupCoordinator.TryBegin(Drive, "A DiskJanitor preview", destructive: false);
        if (operation is null)
        {
            OperationText.Text = "Another DiskJanitor operation is running. Try again after it finishes.";
            return;
        }
        var carry = PreviewPane.Selection ?? _lastSelection;
        ClearReview("Checking eligible files… Nothing is deleted by a preview.");
        ShowProgress(true);
        string? transfer = null;
        try
        {
            string engine = EngineScript();
            transfer = Janitor.CreateTransferDirectory();
            var run = await DiskJanitorProcess.RunProtocolAsync(engine, EngineDrive,
                ["-Manual", "-WhatIf", "-Drive", EngineDrive, "-PlanDirectory", transfer], ProgressReporter(), operation.Token);
            if (run.Result.Status is not (CleanupStatus.PreviewComplete or CleanupStatus.PreviewIncomplete))
            {
                PreviewPane.ShowMessage(Describe(run.Result), run.Diagnostics);
                OperationText.Text = run.Result.Status == CleanupStatus.Cancelled
                    ? "Preview cancelled. Nothing was deleted."
                    : Describe(run.Result);
                return;
            }
            var file = new FileInfo(Path.Combine(transfer, "plan.json"));
            if (!file.Exists || file.Length > CleanupPlanSerializer.MaxPlanBytes)
                throw new InvalidDataException("The engine did not produce a readable preview.");
            byte[] bytes = await File.ReadAllBytesAsync(file.FullName);
            string digest = CleanupPlanSerializer.Digest(bytes);
            if (run.Plan?.PlanDigest != digest)
                throw new InvalidDataException("The preview does not match the engine's report. Preview again.");
            var plan = await Task.Run(() => CleanupPlanSerializer.Parse(bytes)); // large previews never block the window
            if (plan.Drive != EngineDrive)
                throw new InvalidDataException("The engine returned a preview for another drive.");
            _review = new(plan, bytes, digest);
            if (plan.Complete)
            {
                var estimate = CleanupReview.Estimate(CleanupSelection.All(plan));
                try
                {
                    CleanupPreviewSummaries.Save(Janitor.ConfigurationDirectory, new(1, plan.Drive, plan.VolumeId, plan.CreatedUtc,
                        estimate.Count, estimate.EstimatedBytes, estimate.LengthBytes, true));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // only the dashboard estimate is affected
            }
            var selection = await Task.Run(() => carry is not null && carry.Plan.Drive == plan.Drive ? carry.CarryTo(plan) : CleanupSelection.All(plan));
            PreviewPane.Show(selection, DescribeSkips(plan) + run.Diagnostics);
            _lastSelection = null;
            OperationText.Text = plan.Complete
                ? $"Preview found {plan.EntryCount:N0} eligible file(s) totaling {Format(plan.TotalBytes)} by file size. Review the selection, then choose Delete selected."
                : "The preview is incomplete, so cleanup cannot run: " + string.Join(" ", plan.Warnings);
            if (selection.NeedsDecision.Count > 0)
                OperationText.Text += $" {selection.NeedsDecision.Count:N0} file(s) changed since your last review and are unselected until you decide.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            ClearReview(ex.Message);
        }
        finally
        {
            JanitorEnvironment.DeleteTransferDirectory(transfer);
            ShowProgress(false);
            _stoppingTimer.Stop();
            operation.Dispose();
            UpdateButtons();
            await RefreshVolumeAsync();
        }
    }

    private static string DescribeSkips(CleanupPlan plan)
    {
        if (plan.Skipped.Length == 0)
            return "";
        var lines = plan.Skipped.Take(200).Select(skip => $"Skipped: {skip.Path} | {skip.Reason}");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine +
            (plan.Skipped.Length > 200 ? $"… {plan.Skipped.Length - 200:N0} more skipped items." + Environment.NewLine : "") +
            Environment.NewLine;
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async Task RunAsync()
    {
        if (_review is not { } review || PreviewPane.Selection is not { } selection || Busy)
            return;
        var mode = SelectedMode;
        long? requested = RequestedBytes(out string? amountError);
        if (mode == CleanupMode.FreeAmount && requested is null)
        {
            OperationText.Text = amountError ?? "Enter the amount to free.";
            return;
        }
        await RefreshVolumeAsync();
        if (_currentFree is not { } free)
        {
            OperationText.Text = "Free space on this drive cannot be measured, so cleanup cannot run.";
            return;
        }
        var lengths = SelectedLengths(review.Plan, selection);
        var check = CleanupPolicy.CanRun(mode, free, review.Plan.TargetBytes, lengths.Count, requested);
        if (!check.Allowed)
        {
            OperationText.Text = check.Message;
            return;
        }
        var projection = CleanupPolicy.Project(mode, free, review.Plan.TargetBytes, requested, lengths);
        var owner = Window.GetWindow(this);
        if (projection.ShortfallBytes > 0 && ChoiceDialog.Show(owner, "Selection falls short",
                $"The selected files total {Format(projection.SelectedBytes)} by file size, about {Format(projection.ShortfallBytes)} " +
                "short of the goal. DiskJanitor never adds unselected files.\n\nRun anyway as a best effort, or return to the review?",
                ("Return to review", false, true), ("Run as best effort", true, false)) != true)
            return;
        if (!ConfirmCleanup(owner, review.Plan, mode, lengths.Count, projection, free, requested))
            return;

        var request = new CleanupRequest(CleanupRequest.CurrentSchema, review.Plan.PlanId, review.Digest,
            RequestedIds(selection), mode, requested, review.Plan.TargetBytes, review.Plan.VolumeId);
        using var operation = CleanupCoordinator.TryBegin(Drive, "DiskJanitor cleanup", destructive: true);
        if (operation is null)
        {
            OperationText.Text = "Another DiskJanitor operation is running. Try again after it finishes.";
            return;
        }
        _lastSelection = selection;
        _review = null; // A finished attempt always needs a new review.
        PreviewPane.ShowMessage("Cleanup is running. Use Cancel to stop after the current file.");
        ShowProgress(true);
        string? transfer = null;
        try
        {
            CleanupPlanValidator.ValidateRequest(review.Plan, request);
            string engine = EngineScript();
            transfer = Janitor.CreateTransferDirectory();
            await File.WriteAllBytesAsync(Path.Combine(transfer, "plan.json"), review.Bytes);
            await File.WriteAllBytesAsync(Path.Combine(transfer, "request.json"), CleanupPlanSerializer.Serialize(request));
            var run = await DiskJanitorProcess.RunProtocolAsync(engine, EngineDrive,
                ["-Manual", "-Drive", EngineDrive, "-ExecutePlan", transfer, "-PlanDigest", review.Digest], ProgressReporter(), operation.Token);
            string summary = Describe(run.Result);
            if (run.Result.Status == CleanupStatus.ReviewRequired && run.Difference is { } difference)
            {
                summary += Environment.NewLine + string.Join(Environment.NewLine, (difference.Examples ?? []).Select(path => "• " + path));
                OperationText.Text = "Nothing was deleted because eligibility changed. Select Preview cleanup to review again.";
            }
            else if (run.Result.ReviewRequired)
                OperationText.Text = ReviewRequiredText(run.Result);
            else
                OperationText.Text = summary;
            PreviewPane.ShowMessage(summary, run.Diagnostics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            OperationText.Text = ex.Message + " Check the last-run panel for what the engine recorded.";
        }
        finally
        {
            JanitorEnvironment.DeleteTransferDirectory(transfer);
            ShowProgress(false);
            _stoppingTimer.Stop();
            operation.Dispose();
            UpdateButtons();
            await RefreshVolumeAsync();
            await RefreshLastRunAsync();
        }
    }

    private bool ConfirmCleanup(Window? owner, CleanupPlan plan, CleanupMode mode, int count, CleanupProjection projection,
        long free, long? requested)
    {
        string drive = VolumeRoot.TrimEnd('\\');
        string goal = mode switch
        {
            CleanupMode.ReachTarget => $"Stop when free space reaches the {CleanupPolicy.FormatGiB(plan.TargetBytes)} target.",
            CleanupMode.FreeAmount => $"Stop when {Format(requested)} more space is free (goal: about {Format(free + (requested ?? 0))}).",
            _ => "All selected files may be removed, even if the drive is already above its target."
        };
        string message =
            $"Permanently delete reviewed files on {drive}?\n\n" +
            $"Drive: {drive} · {Format(free)} free now\n" +
            $"{goal}\n" +
            $"Selected: {count:N0} reviewed file(s), {Format(projection.SelectedBytes)} by file size (an estimate of reclaimable space).\n" +
            (mode == CleanupMode.AllSelected ? "" : $"Expected: about {projection.EntriesNeeded:N0} file(s) before stopping.\n") +
            "\nOnly the files you reviewed and selected can be deleted. Files that became eligible after the preview are not included; " +
            "if eligibility changed, nothing is deleted and you will be asked to preview again.\n\n" +
            "Deleted files do not go to the Recycle Bin.";
        return ChoiceDialog.Show(owner, $"Delete selected files on {drive}?", message,
            ("Cancel", false, true), ("Delete permanently", true, false)) == true;
    }

    internal static string StatusName(CleanupStatus status) => status switch
    {
        CleanupStatus.NoAction => "No action needed",
        CleanupStatus.TargetReached => "Target reached",
        CleanupStatus.SelectionCompleted => "Selection completed",
        CleanupStatus.GoalUnmet => "Goal not reached",
        CleanupStatus.Partial => "Partially completed",
        CleanupStatus.ReviewRequired => "Review required",
        CleanupStatus.PreviewComplete => "Preview complete",
        CleanupStatus.PreviewIncomplete => "Preview incomplete",
        _ => status.ToString()
    };

    /// <summary>What a stop on a changed reviewed file means; the used plan never runs again.</summary>
    internal static string ReviewRequiredText(CleanupResult result)
    {
        string file = result.OffendingEntry?.Path is { Length: > 0 } path ? Path.GetFileName(path) : "a selected file";
        string why = result.OffendingEntry?.Message is { Length: > 0 } message ? $" ({message})" : "";
        string done = result.RemovedCount > 0
            ? $"{result.RemovedCount:N0} reviewed file(s) were removed before it"
            : "Nothing was deleted";
        string rest = result.UnattemptedCount is { } left ? $"; {left:N0} selected file(s) were not attempted" : "";
        return $"Stopped: {file} changed after the review{why}. {done}{rest}. Select Preview cleanup to review again.";
    }

    private static string Describe(CleanupResult result)
    {
        string text = StatusName(result.Status) + ".";
        if (result.Status is not (CleanupStatus.PreviewComplete or CleanupStatus.PreviewIncomplete or CleanupStatus.Busy or CleanupStatus.ReviewRequired))
            text += $" {result.RemovedCount:N0} of {result.SelectedCount:N0} selected file(s) removed ({Format(result.RemovedBytes)} by file size)";
        if (result.MeasuredFreeChangeBytes is { } change && result.Status is not (CleanupStatus.PreviewComplete or CleanupStatus.PreviewIncomplete))
            text += $"; measured free-space change {(change >= 0 ? "+" : "")}{Format(change)}";
        if (result.MeasurementWarning is not null)
            text += result.RemovedCount > 0 ? ". Files removed. Final free space unavailable" : ". Final free space unavailable";
        if (result.Status is not (CleanupStatus.PreviewComplete or CleanupStatus.PreviewIncomplete or CleanupStatus.Busy or CleanupStatus.ReviewRequired))
            text += ".";
        if (!string.IsNullOrWhiteSpace(result.StopReason))
            text += " " + result.StopReason;
        if (result.SkippedReasons is { Count: > 0 } reasons)
            text += " Skipped: " + string.Join("; ", reasons.Take(5).Select(pair => $"{pair.Value:N0} × {pair.Key}"));
        if (result.ReviewRequired && result.OffendingEntry is { } offending)
            text += $" Stopped at {offending.Path} ({offending.Code}). The plan was used up; preview again.";
        return text;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshVolumeAsync();
        await RefreshLastRunAsync();
    }

    private async Task RefreshLastRunAsync()
    {
        if (_refreshing)
            return;
        UpdateNextRun();
        _refreshing = true;
        try
        {
            string drive = EngineDrive;
            string configuration = Janitor.ConfigurationDirectory;
            string? logs = (IsDataDrive ? _installation : _janitorDirectory) is { } directory ? Path.Combine(directory, "logs") : null;
            var last = await Task.Run(() => JanitorHistory.ReadLatest(drive, configuration, logs));
            if (last is null)
            {
                LastRunText.Text = "No completed DiskJanitor run on this drive yet.";
                LastRunDetails.Text = "";
                return;
            }
            LastRunText.Text = $"{last.When.ToLocalTime():g}  ·  {last.Source}  ·  {last.Status}" + (last.NeedsAttention ? "  ·  needs attention" : "");
            string after = last.FreeAfter is null && last.MeasurementWarning is not null ? "final free space unavailable" : $"{Format(last.FreeAfter)} after";
            LastRunDetails.Text = $"{VolumeRoot.TrimEnd('\\')} {Format(last.FreeBefore)} free before, {after}" +
                (last.Removed is { } removed ? $" · {removed:N0} file(s) removed ({Format(last.RemovedBytes)} by file size)" : "") +
                (string.IsNullOrWhiteSpace(last.Reason) ? "" : Environment.NewLine + last.Reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastRunText.Text = "Could not read DiskJanitor history.";
            LastRunDetails.Text = ex.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }
}
