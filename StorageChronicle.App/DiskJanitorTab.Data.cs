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
            !ReadEngineHeader(script.FullName).Contains(EditorCapability, StringComparer.Ordinal) ||
            !ReadEngineHeader(module.FullName).Contains(EditorCapability, StringComparer.Ordinal))
            throw new IOException("Install the matching DiskJanitor engine to edit D: cleanup.");
        return script.FullName;
    }

    private void ReloadDataEditor()
    {
        _saved = null;
        _previewedCandidate = null;
        try
        {
            _installation = Janitor.ResolveInstallDirectory();
            _janitorDirectory = _installation;
            _configuration = Janitor.ConfigurationDirectory;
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
        bool editable = _saved is not null && !Busy;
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
        bool thresholdsMatch = SettingsMatchSaved();
        SaveButton.IsEnabled = editable && !thresholdsMatch;
        SavePriorityButton.IsEnabled = editable && orderChanged;
        PreviewButton.IsEnabled = editable && !orderChanged && thresholdsMatch && _compatibility.CanRun;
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
        if (!keepPreview || _review is not null)
            ClearReview("Save the order, then preview cleanup with it.");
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
            _ = RefreshVolumeAsync();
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
            ClearReview(PreviewHint);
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

    private async Task PreviewCandidateAsync(string candidate, bool includeLichess)
    {
        using var operation = CleanupCoordinator.TryBegin(Drive, "Previewing a D: step", destructive: false);
        if (operation is null || _saved is null)
            return;
        ClearReview("Scanning the selected item…");
        ShowProgress(true);
        try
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
            PreviewPane.ShowMessage("Step preview. These files are not selected for cleanup.", output);
            var (count, _) = ReadDataPreview(output);
            if (output.Contains("D: skipped", StringComparison.Ordinal) ||
                (kind == "exact" && (count == 0 || count != plan.Groups[0].Files.Length)))
                throw new InvalidDataException("This candidate could not be approved. See Details for the reasons.");
            _previewedCandidate = plan;
            PriorityStatusText.Text = AddStepHint;
            OperationText.Text = includeLichess
                ? "Future runs also check matching monthly Lichess downloads in this folder, including files added later."
                : "Future runs check only the files approved in this preview. A new or changed file blocks this group.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            OperationText.Text = ex.Message;
        }
        finally
        {
            ShowProgress(false);
            UpdateButtons();
        }
    }

    private void AddDataPriority()
    {
        if (Busy || _previewedCandidate is not { } plan)
            return;

        var group = plan.Groups[0];
        _draftVolume = plan.VolumeIdentity;
        _groups.Add(group);
        PriorityList.SelectedItem = group;
        PriorityList.ScrollIntoView(group);
        DataPriorityEdited(keepPreview: true);
    }

    private static (int Count, long Bytes) ReadDataPreview(string output)
    {
        var summary = PreviewSummary.Match(output);
        if (!int.TryParse(summary.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            !long.TryParse(summary.Groups["bytes"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
            throw new InvalidDataException("Could not confirm the preview. See Details below.");
        return (count, bytes);
    }

    private async Task<string> RunWithDraftAsync(string mode, string json)
    {
        string script = CheckEngine();
        string directory = Janitor.CreateTransferDirectory();
        string temporary = Path.Combine(directory, "draft.json");
        try
        {
            await File.WriteAllTextAsync(temporary, json);
            string[] arguments = mode == "-DescribeDataDrive"
                ? [mode, temporary]
                : [mode, "-DataDrivePreviewPlan", temporary];
            var run = await DiskJanitorProcess.RunAsync(script, arguments, utf8: true);
            if (run.ExitCode != 0 || run.Output.Contains("Another DiskJanitor session is running", StringComparison.Ordinal))
            {
                PreviewPane.ShowDetails(FormatEngineOutput(run.Output, run.Errors));
                throw new IOException("DiskJanitor could not complete the D: preview. See Details below.");
            }
            return run.Output.Trim();
        }
        finally { JanitorEnvironment.DeleteTransferDirectory(directory); }
    }
}
