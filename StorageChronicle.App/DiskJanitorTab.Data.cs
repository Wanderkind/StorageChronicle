using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StorageChronicle.Core;

namespace StorageChronicle.App;

public partial class DiskJanitorTab
{
    private const string EditorCapability = "# DiskJanitor capability: drive-controls-v3";
    private static readonly Regex PreviewSummary = new(
        @"^\[[^\]\r\n]+\] DATA D: preview found (?<count>[0-9]+) candidates totaling (?<bytes>[0-9]+) bytes .+\r?$", RegexOptions.Multiline);
    private readonly ObservableCollection<DiskJanitorDataGroup> _groups = [];
    private string? _installation;
    private string? _configuration;
    private DiskJanitorDataPlanState? _saved;
    private DiskJanitorDataPlan? _previewedCandidate;
    private string? _draftVolume;
    private string? _previewRevision;
    private void LoadDataOptions()
    {
        PriorityOption[] choices =
        [
            new("Custom folder", PriorityKind.Folder),
            new("Custom file", PriorityKind.File),
            new("Monthly Lichess downloads", PriorityKind.Lichess)
        ];
        AvailablePriorityChoice.ItemsSource = choices;
        AvailablePriorityChoice.SelectedIndex = 0;
    }

    private string CheckEngine()
    {
        if (_installation is null)
            throw new IOException("DiskJanitor is unavailable.");
        var script = new FileInfo(Path.Combine(_installation, "Invoke-DiskJanitor.ps1"));
        var module = new FileInfo(Path.Combine(_installation, "DataDriveCleanup.ps1"));
        if (!script.Exists || !module.Exists || (script.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (module.Attributes & FileAttributes.ReparsePoint) != 0 ||
            !File.ReadLines(script.FullName).Take(8).Contains(EditorCapability, StringComparer.Ordinal) ||
            !File.ReadLines(module.FullName).Take(8).Contains(EditorCapability, StringComparer.Ordinal))
            throw new IOException("Install the matching DiskJanitor engine to edit D: cleanup.");
        return script.FullName;
    }

    private void ReloadDataEditor()
    {
        _saved = null;
        _previewedCandidate = null;
        _previewRevision = null;
        OutputBox.Clear();
        try
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var registered = Registry.GetValue(DiskJanitorProcess.RegistrationKey, "InstallDirectory", null) as string;
            _installation = DiskJanitorPaths.Resolve(localData, registered);
            _configuration = DiskJanitorPaths.Resolve(localData);
            CheckEngine();
            var saved = DiskJanitorDataPlan.Load(_configuration);
            _groups.Clear();
            foreach (var group in saved.Plan.Groups)
                _groups.Add(group);
            _draftVolume = saved.Plan.VolumeIdentity;
            ShowSettings(DataSettings(saved.Plan));
            PriorityList.SelectedIndex = _groups.Count > 0 ? 0 : -1;
            _saved = saved;
            PriorityStatusText.Text = _groups.Count == 0 ? "All cleanup steps are disabled." : StepOrderHint;
            OperationText.Text = PreviewHint;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            _groups.Clear();
            OperationText.Text = ex.Message;
        }
        UpdateButtons();
    }

    private static DiskJanitorSettings DataSettings(DiskJanitorDataPlan plan) =>
        new(plan.UrgentGiB, plan.PreventiveGiB, plan.TargetGiB);

    private void UpdateDataButtons()
    {
        bool editable = _saved is not null && !_busy;
        int selected = PriorityList.SelectedIndex;
        UrgentInput.IsEnabled = PreventiveInput.IsEnabled = TargetInput.IsEnabled = PriorityList.IsEnabled = editable;
        AvailablePriorityChoice.IsEnabled = editable;
        PreviewPriorityButton.IsEnabled = editable && AvailablePriorityChoice.SelectedItem is PriorityOption;
        AddPriorityButton.IsEnabled = editable && _previewedCandidate is not null;
        MovePriorityUpButton.IsEnabled = editable && selected > 0;
        MovePriorityDownButton.IsEnabled = editable && selected >= 0 && selected < _groups.Count - 1;
        RemovePriorityButton.IsEnabled = editable && selected >= 0;
        RestorePriorityButton.IsEnabled = editable && _groups.Count > 0;
        bool orderChanged = _saved is { } saved && !_groups.SequenceEqual(saved.Plan.Groups);
        bool thresholdsMatch = _saved is not null && ReadInputs() == DataSettings(_saved.Plan);
        SaveButton.IsEnabled = editable && !thresholdsMatch;
        SavePriorityButton.IsEnabled = editable && orderChanged;
        PreviewButton.IsEnabled = editable && !orderChanged && thresholdsMatch;
        RunButton.IsEnabled = PreviewButton.IsEnabled && _previewRevision is not null && _saved?.Revision == _previewRevision;
    }

    private void MoveDataPriority(int offset)
    {
        int index = PriorityList.SelectedIndex;
        int destination = index + offset;
        if (index < 0 || destination < 0 || destination >= _groups.Count)
            return;
        _groups.Move(index, destination);
        PriorityList.SelectedIndex = destination;
        PriorityList.ScrollIntoView(_groups[destination]);
        DataPriorityEdited();
    }

    private void RemoveDataPriority()
    {
        int index = PriorityList.SelectedIndex;
        if (index < 0)
            return;
        _groups.RemoveAt(index);
        PriorityList.SelectedIndex = Math.Min(index, _groups.Count - 1);
        DataPriorityEdited();
    }

    private void RestoreDataPriorities()
    {
        _groups.Clear();
        _draftVolume = null;
        _previewedCandidate = null;
        DataPriorityEdited();
    }

    private void DataPriorityEdited(bool keepPreview = false)
    {
        _previewedCandidate = null;
        _previewRevision = null;
        if (!keepPreview) OutputBox.Clear();
        OperationText.Text = "Preview cleanup with the saved order.";
        PriorityStatusText.Text = _saved is not null && _groups.SequenceEqual(_saved.Plan.Groups)
            ? (_groups.Count == 0 ? "All cleanup steps are disabled." : StepOrderHint)
            : SaveOrderHint;
        UpdateButtons();
    }

    private void SaveDataSettings()
    {
        if (_saved is null)
            return;
        try
        {
            var settings = ReadInputs() ?? throw new ArgumentException("Enter whole GiB values for all three thresholds.");
            var previous = DataSettings(_saved.Plan);
            bool keptLegacyTriggers = previous.UrgentGiB == previous.PreventiveGiB &&
                settings.UrgentGiB == previous.UrgentGiB && settings.PreventiveGiB == previous.PreventiveGiB;
            if (!keptLegacyTriggers) settings.Validate();
            SaveDataPlan(_saved.Plan with { TriggerGiB = settings.UrgentGiB, PreventiveTriggerGiB = settings.PreventiveGiB,
                TargetGiB = settings.TargetGiB }, OperationText, SettingsSavedHint);
        }
        catch (ArgumentException ex) { OperationText.Text = ex.Message; }
    }

    private void SaveDataPriorities()
    {
        if (_saved is not null)
            SaveDataPlan(_saved.Plan with { VolumeIdentity = _draftVolume, Groups = _groups.ToArray() }, PriorityStatusText,
                _groups.Count == 0 ? "Saved. All cleanup steps are disabled." : OrderSavedHint);
    }

    private void SaveDataPlan(DiskJanitorDataPlan plan, TextBlock status, string message)
    {
        if (_saved is null || _configuration is null)
            return;
        try
        {
            CheckEngine();
            _saved = DiskJanitorDataPlan.Save(_configuration, plan, _saved.Revision);
            _previewedCandidate = null;
            _previewRevision = null;
            OutputBox.Clear();
            status.Text = message;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            status.Text = ex.Message;
        }
        UpdateButtons();
    }

    private async Task ChooseDataPriorityAsync(PriorityKind kind)
    {
        if (kind == PriorityKind.File)
        {
            var file = new OpenFileDialog { Title = "Choose a D: file to preview", InitialDirectory = @"D:\" };
            if (file.ShowDialog(Window.GetWindow(this)) == true)
                await PreviewCandidateAsync(file.FileName, includeLichess: false);
            return;
        }
        var folder = new OpenFolderDialog
        {
            Title = kind == PriorityKind.Lichess ? "Choose the lichess-database folder" : "Choose a D: folder to preview",
            InitialDirectory = @"D:\"
        };
        if (folder.ShowDialog(Window.GetWindow(this)) == true)
            await PreviewCandidateAsync(folder.FolderName, kind == PriorityKind.Lichess);
    }

    private Task PreviewCandidateAsync(string candidate, bool includeLichess) => WithPreviewAsync(async () =>
    {
        _previewedCandidate = null;
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        if (_groups.Any(group => DiskJanitorDataPlan.Overlaps(path, group.Path)))
            throw new InvalidDataException("This path overlaps a saved candidate. Remove that candidate first to replace its approval.");

        string kind = includeLichess ? "lichess" : "exact";
        var sources = JsonSerializer.Serialize(new { groups = new[] { new { path, kind } } });
        var plan = DiskJanitorDataPlan.Parse(await RunWithDraftAsync("-DescribeDataDrive", sources));
        if (plan.Groups.Length != 1 || plan.VolumeIdentity is null ||
            !plan.Groups[0].Path.Equals(path, StringComparison.OrdinalIgnoreCase) || plan.Groups[0].Kind != kind)
            throw new InvalidDataException("DiskJanitor returned a different candidate.");
        if (_groups.Count > 0 && plan.VolumeIdentity != _draftVolume)
            throw new InvalidDataException("D: has changed. Remove the old candidates before approving files on this volume.");

        string output = await RunWithDraftAsync("-PreviewDataDrive", plan.ToPreviewJson());
        OutputBox.Text = output;
        var (count, _) = ReadDataPreview(output);
        if (output.Contains("D: skipped", StringComparison.Ordinal) ||
            (kind == "exact" && (count == 0 || count != plan.Groups[0].Files.Length)))
            throw new InvalidDataException("This candidate could not be approved. See the preview for details.");
        _previewedCandidate = plan;
        PriorityStatusText.Text = AddStepHint;
        OperationText.Text = includeLichess
            ? "Future runs also check matching monthly Lichess downloads in this folder."
            : "Future runs check the files approved in this preview.";
    });

    private void AddDataPriority()
    {
        if (_busy || _previewedCandidate is not { } plan)
            return;

        var group = plan.Groups[0];
        _draftVolume = plan.VolumeIdentity;
        _groups.Add(group);
        PriorityList.SelectedItem = group;
        PriorityList.ScrollIntoView(group);
        DataPriorityEdited(keepPreview: true);
    }

    private Task PreviewDataPlanAsync() => WithPreviewAsync(async () =>
    {
        _previewedCandidate = null;
        var saved = DiskJanitorDataPlan.Load(_configuration!);
        if (saved.Revision != _saved!.Revision)
        {
            ReloadDataEditor();
            OperationText.Text = "Settings changed. Preview again using the current settings.";
            return;
        }
        string output = await RunWithDraftAsync("-PreviewDataDrive", saved.Plan.ToPreviewJson());
        OutputBox.Text = output;
        var (count, bytes) = ReadDataPreview(output);
        if (count == 0)
        {
            OperationText.Text = saved.Plan.Groups.Length == 0 ? "Preview finished. No cleanup steps are enabled." :
                "Preview finished. No eligible items found.";
            return;
        }
        _previewSummary = $"{count:N0} eligible items totaling {FormatGiB(bytes)}";
        OperationText.Text = $"Preview found {_previewSummary}.";
        _previewRevision = saved.Revision;
    });

    private async Task RunDataCleanupAsync()
    {
        if (_previewRevision is not { } revision || !RunButton.IsEnabled || !ConfirmCleanup())
            return;

        await WithPreviewAsync(async () =>
        {
            _previewedCandidate = null;
            OperationText.Text = "DiskJanitor is running…";
            var result = await DiskJanitorProcess.RunAsync(CheckEngine(), ["-RunDataDrive", revision], utf8: true);
            OutputBox.Text = FormatEngineOutput(result.Output, result.Errors);
            OperationText.Text = result.ExitCode != 0 ? $"DiskJanitor exited with code {result.ExitCode}. See the output below." :
                result.Output.Contains("Another DiskJanitor session is running", StringComparison.Ordinal) ? "DiskJanitor is already running. Preview again after it finishes." :
                "Manual run finished. See the output for results.";
            await RefreshLastRunAsync();
        });
    }

    private static (int Count, long Bytes) ReadDataPreview(string output)
    {
        var summary = PreviewSummary.Match(output);
        if (!int.TryParse(summary.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            !long.TryParse(summary.Groups["bytes"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
            throw new InvalidDataException("Could not confirm the preview. See the output below.");
        return (count, bytes);
    }

    private async Task WithPreviewAsync(Func<Task> action)
    {
        if (_busy || _saved is null)
            return;

        _busy = true;
        _previewRevision = null;
        UpdateButtons();
        OutputBox.Clear();
        OperationText.Text = "Scanning for eligible cleanup items…";
        try { await action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            OperationText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task<string> RunWithDraftAsync(string mode, string json)
    {
        string script = CheckEngine();
        string temporary = Path.Combine(Path.GetTempPath(), $"diskjanitor-d-{Guid.NewGuid():N}.json");
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(json);
            string[] arguments = mode == "-DescribeDataDrive"
                ? [mode, temporary]
                : [mode, "-DataDrivePreviewPlan", temporary];
            var run = await DiskJanitorProcess.RunAsync(script, arguments, utf8: true);
            if (run.ExitCode != 0 || run.Output.Contains("Another DiskJanitor session is running", StringComparison.Ordinal))
            {
                OutputBox.Text = FormatEngineOutput(run.Output, run.Errors);
                throw new IOException("DiskJanitor could not complete the D: preview. See the output below.");
            }
            return run.Output.Trim();
        }
        finally { File.Delete(temporary); }
    }

}
