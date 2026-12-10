using System.Diagnostics;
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
    private const string RegistrationKey = @"HKEY_CURRENT_USER\Software\StorageChronicle\DiskJanitor";
    private string? _janitorDirectory;
    private string JanitorDirectory => _janitorDirectory ?? throw new InvalidOperationException("DiskJanitor is unavailable.");
    private string EnginePath => Path.Combine(JanitorDirectory, "Invoke-DiskJanitor.ps1");
    private static readonly Regex CandidateSummary = new(
        @"^\[[^\]\r\n]+\] WHATIF (?<count>[0-9]+) candidates totaling (?<bytes>[0-9]+) bytes \([^\r\n]+\)\.\r?$",
        RegexOptions.Multiline);
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private DiskJanitorSettings? _savedSettings;
    private DiskJanitorSettings? _previewSettings;
    private string? _previewSummary;
    private bool _busy;
    private bool _refreshing;
    private bool _initialized;
    private bool _available;

    public DiskJanitorTab()
    {
        InitializeComponent();
        _refreshTimer.Tick += async (_, _) => await RefreshLastRunAsync();
    }

    private async void Tab_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_initialized || !_available)
        {
            _initialized = true;
            try
            {
                string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var registered = Registry.GetValue(RegistrationKey, "InstallDirectory", null) as string;
                _janitorDirectory = DiskJanitorPaths.Resolve(localData, registered);
                _available = File.Exists(EnginePath);
                if (_available)
                {
                    EnsureEnginePath();
                    _savedSettings = DiskJanitorSettings.Read(JanitorDirectory);
                    ShowSettings(_savedSettings);
                    OperationText.Text = "Preview eligible items before running cleanup.";
                }
                else
                    OperationText.Text = $"DiskJanitor is unavailable at {EnginePath}.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (_available)
                    ShowSettings(DiskJanitorSettings.Default);
                OperationText.Text = ex.Message;
            }
            UpdateButtons();
        }
        _refreshTimer.Start();
        await RefreshLastRunAsync();
    }

    private void Tab_Unloaded(object sender, RoutedEventArgs e) => _refreshTimer.Stop();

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
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool editable = _available && !_busy;
        var inputs = ReadInputs();
        bool saved = _savedSettings is not null && _savedSettings == inputs;
        UrgentInput.IsEnabled = PreventiveInput.IsEnabled = TargetInput.IsEnabled = editable;
        SaveButton.IsEnabled = editable && !saved;
        PreviewButton.IsEnabled = editable && saved;
        RunButton.IsEnabled = PreviewButton.IsEnabled && _previewSettings == inputs;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadInputs() ?? throw new ArgumentException("Enter whole GiB values for all three thresholds.");
            settings.Save(JanitorDirectory);
            _savedSettings = settings;
            _previewSettings = null;
            OutputBox.Clear();
            OperationText.Text = "Settings saved. Preview eligible items before running cleanup.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            OperationText.Text = ex.Message;
        }
        UpdateButtons();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshLastRunAsync();

    private async Task RefreshLastRunAsync()
    {
        if (_refreshing)
            return;
        _refreshing = true;
        try
        {
            var last = _janitorDirectory is { } directory
                ? await Task.Run(() => DiskJanitorRun.ReadLastCompleted(Path.Combine(directory, "logs")))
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

    private static string FormatGiB(long bytes) => $"{bytes / 1073741824d:N2} GiB";

    private async void Preview_Click(object sender, RoutedEventArgs e) => await RunJanitorAsync(preview: true);

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_previewSettings is null)
            return;

        string message = $"The preview found {_previewSummary}. DiskJanitor will scan again and permanently delete eligible items, including any that became eligible after the preview.";
        if (MessageBox.Show(Window.GetWindow(this), message, "Run DiskJanitor cleanup?",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        await RunJanitorAsync(preview: false);
    }

    private async Task RunJanitorAsync(bool preview)
    {
        if (_busy)
            return;
        _busy = true;
        var previewedSettings = _previewSettings;
        _previewSettings = null;
        UpdateButtons();
        OutputBox.Clear();
        OperationText.Text = preview ? "Scanning for eligible cleanup items…" : "DiskJanitor is running…";
        try
        {
            var currentSettings = DiskJanitorSettings.Read(JanitorDirectory);
            if (currentSettings != _savedSettings || (!preview && currentSettings != previewedSettings))
            {
                _savedSettings = currentSettings;
                ShowSettings(currentSettings);
                OperationText.Text = "Settings changed. Preview again using the current settings.";
                return;
            }

            EnsureEnginePath();
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = JanitorDirectory
            };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", EnginePath, "-Manual" })
                start.ArgumentList.Add(argument);
            start.ArgumentList.Add("-ExpectedThresholds");
            start.ArgumentList.Add(FormattableString.Invariant(
                $"{currentSettings.UrgentGiB}:{currentSettings.PreventiveGiB}:{currentSettings.TargetGiB}"));
            if (preview)
                start.ArgumentList.Add("-WhatIf");

            using var process = Process.Start(start) ?? throw new IOException("Windows could not start DiskJanitor.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string output = await outputTask;
            string errors = await errorTask;
            OutputBox.Text = (output + (errors.Length == 0 ? "" : Environment.NewLine + errors)).Trim();

            if (process.ExitCode != 0)
                OperationText.Text = $"DiskJanitor exited with code {process.ExitCode}. See the output below.";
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
                    OperationText.Text = "Preview finished. No eligible items found.";
                else
                {
                    _previewSummary = $"{count:N0} eligible items totaling {FormatGiB(bytes)}";
                    _previewSettings = currentSettings;
                    OperationText.Text = $"Preview found {_previewSummary}.";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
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
