using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using StorageChronicle.Core;

namespace StorageChronicle.App;

public partial class DiskJanitorTab : UserControl
{
    private enum PriorityKind { BuiltIn, Folder, File, Lichess }
    private sealed record PriorityOption(string Label, PriorityKind Kind, DiskJanitorPriority? Step = null);
    private const string PreviewHint = "Preview eligible items before running cleanup.";
    private const string StepOrderHint = "Steps run from top to bottom. Save the order to apply it.";
    private const string AddStepHint = "Review the preview below. Select Add step, then Save order.";
    private const string SaveOrderHint = "Save the new order to apply it.";
    private const string OrderSavedHint = "Cleanup order saved. It applies on the next run.";
    private const string SettingsSavedHint = "Settings saved. Preview eligible items before running cleanup.";

    public string Drive
    {
        get => ScheduleControl.Drive;
        set => ScheduleControl.Drive = value;
    }

    private bool IsDataDrive => Drive == "Data";
    private string? _janitorDirectory;
    private string JanitorDirectory => _janitorDirectory ?? throw new InvalidOperationException("DiskJanitor is unavailable.");
    private string EnginePath => Path.Combine(JanitorDirectory, "Invoke-DiskJanitor.ps1");
    private static readonly Regex CandidateSummary = new(
        @"^\[[^\]\r\n]+\] WHATIF (?<count>[0-9]+) candidates totaling (?<bytes>[0-9]+) bytes \([^\r\n]+\)\.\r?$",
        RegexOptions.Multiline);
    private static readonly Regex FolderApproval = new(
        @"^\[[^\]\r\n]+\] WHATIF Folder approval (?<id>folder:[0-9a-f]{64}:[A-Za-z0-9+/]+={0,2})\r?$",
        RegexOptions.Multiline);
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly ObservableCollection<DiskJanitorPriority> _priorityOrder = [];
    private string? _priorityDirectory;
    private string? _savedPriorityToken;
    private string? _previewPriorityToken;
    private DiskJanitorSettings? _savedSettings;
    private DiskJanitorSettings? _previewSettings;
    private string? _previewSummary;
    private DiskJanitorPriority? _previewedFolder;
    private bool _busy;
    private bool _refreshing;
    private bool _initialized;
    private bool _available;
    private bool _supportsPriorities;
    private bool _supportsStepSelection;
    private bool _supportsCustomFolders;

    public DiskJanitorTab()
    {
        InitializeComponent();
        _refreshTimer.Tick += async (_, _) => await RefreshLastRunAsync();
        ScheduleControl.ScheduleSaved += (_, _) => UpdateNextRun();
    }

    private void UpdateNextRun() => NextRunText.Text = ScheduleControl.DescribeNextCheck(DateTime.UtcNow);

    private async void Tab_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_initialized)
        {
            PriorityList.ItemsSource = IsDataDrive ? _groups : _priorityOrder;
            _initialized = true;
            if (IsDataDrive) LoadDataOptions();
        }
        if (IsDataDrive ? _saved is null : !_available)
            ReloadEditor();
        _refreshTimer.Start();
        await RefreshLastRunAsync();
    }

    private void Tab_Unloaded(object sender, RoutedEventArgs e) => _refreshTimer.Stop();

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        ReloadEditor();
        ScheduleControl.Reload();
        UpdateNextRun();
    }

    private void ReloadEditor()
    {
        if (IsDataDrive) ReloadDataEditor();
        else ReloadSystemEditor();
    }

    private void ReloadSystemEditor()
    {
        _available = false;
        _savedSettings = _previewSettings = null;
        _previewPriorityToken = null;
        _previewedFolder = null;
        OutputBox.Clear();
        try
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var registered = Registry.GetValue(DiskJanitorProcess.RegistrationKey, "InstallDirectory", null) as string;
            _janitorDirectory = DiskJanitorPaths.Resolve(localData, registered);
            _priorityDirectory = DiskJanitorPaths.Resolve(localData);
            _available = File.Exists(EnginePath);
            if (_available)
            {
                EnsureEnginePath();
                _savedSettings = DiskJanitorSettings.Read(JanitorDirectory);
                ShowSettings(_savedSettings);
                OperationText.Text = PreviewHint;
            }
            else
                OperationText.Text = $"DiskJanitor is unavailable at {EnginePath}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            if (_available)
                ShowSettings(DiskJanitorSettings.Default);
            OperationText.Text = ex.Message;
        }
        if (_available)
        {
            try
            {
                (_supportsPriorities, _supportsStepSelection, _supportsCustomFolders) = ReadEngineCapabilities();
                LoadPriorityEditor();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _supportsPriorities = _supportsStepSelection = _supportsCustomFolders = false;
                PriorityStatusText.Text = ex.Message;
            }
        }
        UpdateButtons();
    }

    private void ShowSettings(DiskJanitorSettings settings)
    {
        UrgentInput.Text = settings.UrgentGiB.ToString(CultureInfo.InvariantCulture);
        PreventiveInput.Text = settings.PreventiveGiB.ToString(CultureInfo.InvariantCulture);
        TargetInput.Text = settings.TargetGiB.ToString(CultureInfo.InvariantCulture);
    }

    private DiskJanitorSettings? ReadInputs()
    {
        if (!int.TryParse(UrgentInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int urgent) ||
            !int.TryParse(PreventiveInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int preventive) ||
            !int.TryParse(TargetInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target))
            return null;
        return new DiskJanitorSettings(urgent, preventive, target);
    }

    private void Threshold_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized)
            return;
        _previewSettings = null;
        _previewRevision = null;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        ReloadButton.IsEnabled = !_busy;
        if (IsDataDrive)
        {
            UpdateDataButtons();
            return;
        }
        bool editable = _available && !_busy;
        var inputs = ReadInputs();
        bool saved = _savedSettings is not null && _savedSettings == inputs;
        UrgentInput.IsEnabled = PreventiveInput.IsEnabled = TargetInput.IsEnabled = editable;
        SaveButton.IsEnabled = editable && !saved;
        string priorityToken = DiskJanitorPriorities.Token(_priorityOrder);
        PreviewButton.IsEnabled = editable && saved && (!_supportsPriorities || _savedPriorityToken == priorityToken);
        RunButton.IsEnabled = PreviewButton.IsEnabled && _previewSettings == inputs &&
            (!_supportsPriorities || _previewPriorityToken == priorityToken);
        UpdatePriorityButtons();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            SaveDataSettings();
            return;
        }
        try
        {
            var settings = ReadInputs() ?? throw new ArgumentException("Enter whole GiB values for all three thresholds.");
            settings.Save(JanitorDirectory);
            _savedSettings = settings;
            _previewSettings = null;
            OutputBox.Clear();
            OperationText.Text = SettingsSavedHint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            OperationText.Text = ex.Message;
        }
        UpdateButtons();
    }

    private (bool Order, bool Selection, bool CustomFolders) ReadEngineCapabilities()
    {
        var header = File.ReadLines(EnginePath).Take(8).ToArray();
        return (header.Contains("# DiskJanitor capability: ordered-cleanup-v1", StringComparer.Ordinal),
                header.Contains("# DiskJanitor capability: selected-cleanup-v1", StringComparer.Ordinal),
                header.Contains("# DiskJanitor capability: custom-folders-v1", StringComparer.Ordinal));
    }

    private DiskJanitorPriority[] ReadSupportedOrder()
    {
        var order = DiskJanitorPriorities.Read(_priorityDirectory!);
        if (!_supportsStepSelection && order.Length != DiskJanitorPriorities.Defaults.Count)
            throw new InvalidDataException("Update the DiskJanitor engine to use an order with disabled steps.");
        if (!_supportsCustomFolders && order.Any(DiskJanitorPriorities.IsFolder))
            throw new InvalidDataException("Update the DiskJanitor engine to use custom folders.");
        return order;
    }

    private void LoadPriorityEditor()
    {
        _savedPriorityToken = null;
        if (!_supportsPriorities)
        {
            ShowPriorityOrder(DiskJanitorPriorities.Defaults);
            PriorityStatusText.Text = "Update the DiskJanitor engine to edit cleanup priorities.";
            return;
        }

        try { ApplySavedOrder(ReadSupportedOrder()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowPriorityOrder(DiskJanitorPriorities.Defaults);
            PriorityStatusText.Text = ex.Message;
        }
    }

    private void UpdatePriorityButtons()
    {
        bool editable = _available && !_busy && _supportsPriorities;
        int selected = PriorityList.SelectedIndex;
        PriorityList.IsEnabled = editable;
        bool canSelect = editable && _supportsStepSelection;
        RemovePriorityButton.IsEnabled = canSelect && selected >= 0;
        AvailablePriorityChoice.IsEnabled = canSelect && AvailablePriorityChoice.Items.Count > 0;
        PreviewPriorityButton.IsEnabled = canSelect && _supportsCustomFolders &&
            AvailablePriorityChoice.SelectedItem is PriorityOption { Kind: PriorityKind.Folder };
        AddPriorityButton.IsEnabled = canSelect && (AvailablePriorityChoice.SelectedItem is PriorityOption { Step: not null } ||
            PreviewPriorityButton.IsEnabled && _previewedFolder is not null);
        MovePriorityUpButton.IsEnabled = editable && selected > 0;
        MovePriorityDownButton.IsEnabled = editable && selected >= 0 && selected < _priorityOrder.Count - 1;
        RestorePriorityButton.IsEnabled = editable && !_priorityOrder.SequenceEqual(DiskJanitorPriorities.Defaults);
        SavePriorityButton.IsEnabled = editable &&
            (_supportsStepSelection || _priorityOrder.Count == DiskJanitorPriorities.Defaults.Count) &&
            (_supportsCustomFolders || !_priorityOrder.Any(DiskJanitorPriorities.IsFolder)) &&
            _savedPriorityToken != DiskJanitorPriorities.Token(_priorityOrder);
    }

    private void ShowPriorityOrder(IEnumerable<DiskJanitorPriority> order)
    {
        _priorityOrder.Clear();
        foreach (var step in order)
            _priorityOrder.Add(step);
        PriorityList.SelectedIndex = _priorityOrder.Count > 0 ? 0 : -1;
        RefreshAvailableSteps();
    }

    private void RefreshAvailableSteps(DiskJanitorPriority? select = null)
    {
        List<PriorityOption> available = DiskJanitorPriorities.Defaults.Except(_priorityOrder)
            .Select(step => new PriorityOption(step.Label, PriorityKind.BuiltIn, step)).ToList();
        if (_supportsCustomFolders)
            available.Add(new("Custom folder", PriorityKind.Folder));
        AvailablePriorityChoice.ItemsSource = available;
        AvailablePriorityChoice.SelectedItem = (select is null ? null : available.FirstOrDefault(option => option.Step == select))
            ?? available.FirstOrDefault();
    }

    private void ApplySavedOrder(DiskJanitorPriority[] order)
    {
        _savedPriorityToken = DiskJanitorPriorities.Token(order);
        ShowPriorityOrder(order);
        PriorityStatusText.Text = order.Length == 0 ? "All cleanup steps are disabled." : StepOrderHint;
    }

    private void Priority_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized)
            UpdateButtons();
    }

    private void PriorityOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _previewedCandidate = null;
        _previewedFolder = null;
        if (_initialized)
            UpdateButtons();
    }

    private void MovePriorityUp_Click(object sender, RoutedEventArgs e) => MovePriority(-1);

    private void MovePriorityDown_Click(object sender, RoutedEventArgs e) => MovePriority(1);

    private void MovePriority(int offset)
    {
        if (IsDataDrive)
        {
            MoveDataPriority(offset);
            return;
        }
        int from = PriorityList.SelectedIndex;
        int to = from + offset;
        if (from < 0 || to < 0 || to >= _priorityOrder.Count)
            return;
        _priorityOrder.Move(from, to);
        PriorityList.SelectedIndex = to;
        PriorityList.ScrollIntoView(_priorityOrder[to]);
        PriorityEdited();
    }

    private void AddPriority_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            AddDataPriority();
            return;
        }
        if (!_supportsStepSelection || AvailablePriorityChoice.SelectedItem is not PriorityOption option)
            return;
        if (option.Kind == PriorityKind.Folder)
        {
            AddSystemFolder();
            return;
        }
        if (option.Step is not { } step)
            return;
        _priorityOrder.Add(step);
        PriorityList.SelectedItem = step;
        PriorityList.ScrollIntoView(step);
        RefreshAvailableSteps();
        PriorityEdited();
    }

    private void RemovePriority_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            RemoveDataPriority();
            return;
        }
        int index = PriorityList.SelectedIndex;
        if (!_supportsStepSelection || index < 0)
            return;
        var step = _priorityOrder[index];
        _priorityOrder.RemoveAt(index);
        PriorityList.SelectedIndex = Math.Min(index, _priorityOrder.Count - 1);
        RefreshAvailableSteps(step);
        PriorityEdited();
    }

    private void RestorePriority_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            RestoreDataPriorities();
            return;
        }
        ShowPriorityOrder(DiskJanitorPriorities.Defaults);
        PriorityEdited();
    }

    private async void PreviewPriority_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            if (AvailablePriorityChoice.SelectedItem is PriorityOption option)
                await ChooseDataPriorityAsync(option.Kind);
            return;
        }
        if (_busy || !_supportsCustomFolders)
            return;
        var dialog = new OpenFolderDialog
        {
            Title = "Choose a disposable folder to preview",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        await PreviewFolderAsync(dialog.FolderName);
    }

    private async Task PreviewFolderAsync(string folder)
    {
        _busy = true;
        _previewSettings = null;
        _previewPriorityToken = null;
        _previewedFolder = null;
        UpdateButtons();
        OutputBox.Clear();
        OperationText.Text = "Previewing the selected folder…";
        try
        {
            EnsureEnginePath();
            var capabilities = ReadEngineCapabilities();
            if (capabilities != (_supportsPriorities, _supportsStepSelection, _supportsCustomFolders))
            {
                (_supportsPriorities, _supportsStepSelection, _supportsCustomFolders) = capabilities;
                LoadPriorityEditor();
                OperationText.Text = "DiskJanitor was updated. Choose the folder again.";
                return;
            }

            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (_priorityOrder.Any(step => DiskJanitorPriorities.IsFolder(step) &&
                string.Equals(step.Label, path, StringComparison.OrdinalIgnoreCase)))
            {
                OperationText.Text = "This folder is already in the order. Remove its step first to approve it again.";
                return;
            }

            var run = await RunEngineAsync(["-WhatIf", "-PreviewFolder", DiskJanitorPriorities.FolderPreviewArgument(path)]);
            var approval = FolderApproval.Match(run.Output);
            OutputBox.Text = FormatEngineOutput(FolderApproval.Replace(run.Output, ""), run.Errors);
            if (run.ExitCode != 0 || !approval.Success || !CandidateSummary.IsMatch(run.Output))
            {
                OperationText.Text = "The folder preview could not be approved. See the output below.";
                return;
            }

            var step = DiskJanitorPriorities.ApprovedFolder(approval.Groups["id"].Value);
            if (!string.Equals(step.Label, path, StringComparison.Ordinal))
                throw new InvalidDataException("DiskJanitor returned a preview for a different folder.");
            _previewedFolder = step;
            PriorityStatusText.Text = AddStepHint;
            OperationText.Text = "Future runs check for .tmp, .log, .dmp, and .cache files older than 24 hours.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            OperationText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void AddSystemFolder()
    {
        if (_busy || !_supportsCustomFolders || _previewedFolder is not { } folder)
            return;
        _priorityOrder.Add(folder);
        PriorityList.SelectedItem = folder;
        PriorityList.ScrollIntoView(folder);
        PriorityEdited(keepFolderPreview: true);
        PriorityStatusText.Text = SaveOrderHint;
    }

    private void PriorityEdited(bool keepFolderPreview = false)
    {
        _previewSettings = null;
        _previewPriorityToken = null;
        _previewedFolder = null;
        if (!keepFolderPreview) OutputBox.Clear();
        OperationText.Text = "Preview cleanup with the saved order.";
        PriorityStatusText.Text = DiskJanitorPriorities.Token(_priorityOrder) == _savedPriorityToken
            ? (_priorityOrder.Count == 0 ? "All cleanup steps are disabled." : StepOrderHint)
            : SaveOrderHint;
        UpdateButtons();
    }

    private void SavePriority_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            SaveDataPriorities();
            return;
        }
        _previewSettings = null;
        _previewPriorityToken = null;
        _previewedFolder = null;
        try
        {
            EnsureEnginePath();
            (_supportsPriorities, _supportsStepSelection, _supportsCustomFolders) = ReadEngineCapabilities();
            if (!_supportsPriorities || (!_supportsStepSelection && _priorityOrder.Count != DiskJanitorPriorities.Defaults.Count))
                throw new IOException("Update the DiskJanitor engine to save a list with disabled steps.");
            if (!_supportsCustomFolders && _priorityOrder.Any(DiskJanitorPriorities.IsFolder))
                throw new IOException("Update the DiskJanitor engine to save custom folders.");

            DiskJanitorPriorities.Save(_priorityDirectory!, _priorityOrder);
            _savedPriorityToken = DiskJanitorPriorities.Token(_priorityOrder);
            OutputBox.Clear();
            PriorityStatusText.Text = _priorityOrder.Count == 0
                ? "Saved. All cleanup steps are disabled."
                : OrderSavedHint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            PriorityStatusText.Text = ex.Message;
        }
        UpdateButtons();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshLastRunAsync();

    private async Task RefreshLastRunAsync()
    {
        if (_refreshing)
            return;
        UpdateNextRun();
        _refreshing = true;
        try
        {
            var last = (IsDataDrive ? _installation : _janitorDirectory) is { } directory
                ? await Task.Run(() => IsDataDrive
                    ? DiskJanitorRun.ReadLastDataDriveCheck(Path.Combine(directory, "logs"))
                    : DiskJanitorRun.ReadLastCompleted(Path.Combine(directory, "logs")))
                : null;
            if (last is null)
            {
                LastRunText.Text = "No completed DiskJanitor run in the retained logs.";
                LastRunDetails.Text = "";
                return;
            }

            LastRunText.Text = $"{last.Finished.ToLocalTime():g}  ·  {last.Source}  ·  {last.Outcome}";
            LastRunDetails.Text = $"{last.Drive} {FormatGiB(last.BeforeBytes)} free before, {FormatGiB(last.AfterBytes)} after";
            if (last.Details.Length > 0)
                LastRunDetails.Text += Environment.NewLine + last.Details;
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

    private void EnsureEnginePath()
    {
        var engine = new FileInfo(EnginePath);
        if (!engine.Exists || (engine.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            _available = false;
            throw new IOException("DiskJanitor requires a regular script file.");
        }
    }

    private static string FormatGiB(long? bytes) => bytes is { } value ? $"{value / 1073741824d:N2} GiB" : "unavailable";

    private Task<(int ExitCode, string Output, string Errors)> RunEngineAsync(IEnumerable<string> arguments) =>
        DiskJanitorProcess.RunAsync(EnginePath, arguments.Prepend("-Manual"), _supportsCustomFolders);

    private static string FormatEngineOutput(string output, string errors) =>
        (output + (errors.Length == 0 ? "" : Environment.NewLine + errors)).Trim();

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive) await PreviewDataPlanAsync();
        else await RunJanitorAsync(preview: true);
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (IsDataDrive)
        {
            await RunDataCleanupAsync();
            return;
        }
        if (_previewSettings is null || (_supportsPriorities && _previewPriorityToken is null))
            return;

        if (!ConfirmCleanup())
            return;
        await RunJanitorAsync(preview: false);
    }

    private bool ConfirmCleanup()
    {
        string message = $"The preview found {_previewSummary}. DiskJanitor will recheck the saved priorities and permanently delete eligible items, including any that became eligible after the preview. Manual cleanup can run above the automatic triggers and may remove all eligible items if the drive already meets the target.";
        return MessageBox.Show(Window.GetWindow(this), message, "Run DiskJanitor cleanup?",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    private async Task RunJanitorAsync(bool preview)
    {
        if (_busy)
            return;
        _busy = true;
        var previewedSettings = _previewSettings;
        var previewedPriorities = _previewPriorityToken;
        _previewSettings = null;
        _previewPriorityToken = null;
        _previewedFolder = null;
        UpdateButtons();
        OutputBox.Clear();
        OperationText.Text = preview ? "Scanning for eligible cleanup items…" : "DiskJanitor is running…";
        try
        {
            EnsureEnginePath();
            var capabilities = ReadEngineCapabilities();
            if (capabilities != (_supportsPriorities, _supportsStepSelection, _supportsCustomFolders))
            {
                (_supportsPriorities, _supportsStepSelection, _supportsCustomFolders) = capabilities;
                LoadPriorityEditor();
                OperationText.Text = "DiskJanitor was updated. Preview again.";
                return;
            }

            var currentSettings = DiskJanitorSettings.Read(JanitorDirectory);
            DiskJanitorPriority[]? currentOrder = null;
            try { if (_supportsPriorities) currentOrder = ReadSupportedOrder(); }
            catch (InvalidDataException ex)
            {
                _savedPriorityToken = null;
                ShowPriorityOrder(DiskJanitorPriorities.Defaults);
                PriorityStatusText.Text = ex.Message;
                OperationText.Text = "Save a valid cleanup order before running DiskJanitor.";
                return;
            }
            string? currentOrderToken = currentOrder is null ? null : DiskJanitorPriorities.Token(currentOrder);
            if (currentSettings != _savedSettings || _savedPriorityToken != currentOrderToken ||
                (!preview && (currentSettings != previewedSettings || currentOrderToken != previewedPriorities)))
            {
                _savedSettings = currentSettings;
                ShowSettings(currentSettings);
                if (currentOrder is not null) ApplySavedOrder(currentOrder);
                OperationText.Text = "Settings changed. Preview again using the current settings.";
                return;
            }

            List<string> arguments = ["-ExpectedThresholds", FormattableString.Invariant(
                $"{currentSettings.UrgentGiB}:{currentSettings.PreventiveGiB}:{currentSettings.TargetGiB}")];
            if (currentOrderToken is not null)
            {
                arguments.Add("-ExpectedPriorities");
                arguments.Add(currentOrderToken);
            }
            if (preview)
                arguments.Add("-WhatIf");

            var (exitCode, output, errors) = await RunEngineAsync(arguments);
            OutputBox.Text = FormatEngineOutput(output, errors);

            if (exitCode != 0)
                OperationText.Text = $"DiskJanitor exited with code {exitCode}. See the output below.";
            else if (output.Contains("Another DiskJanitor session is running", StringComparison.Ordinal))
                OperationText.Text = "DiskJanitor is already running. Try again after it finishes.";
            else if (output.Contains("] DEFER ", StringComparison.Ordinal))
                OperationText.Text = "DiskJanitor deferred cleanup. See the output for the reason.";
            else if (!preview)
                OperationText.Text = "Manual run finished. See the output for results.";
            else
            {
                var summary = CandidateSummary.Match(output);
                if (!summary.Success || !int.TryParse(summary.Groups["count"].Value, out int count) ||
                    !long.TryParse(summary.Groups["bytes"].Value, out long bytes))
                    OperationText.Text = "Could not confirm the preview. See the output below.";
                else if (count == 0)
                    OperationText.Text = currentOrder?.Length == 0
                        ? "Preview finished. No cleanup steps are enabled."
                        : "Preview finished. No eligible items found.";
                else
                {
                    _previewSummary = $"{count:N0} eligible items totaling {FormatGiB(bytes)}";
                    _previewSettings = currentSettings;
                    _previewPriorityToken = currentOrderToken;
                    OperationText.Text = $"Preview found {_previewSummary}.";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            OperationText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateButtons();
            if (!preview)
                await RefreshLastRunAsync();
        }
    }
}
