using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StorageChronicle.Core;

namespace StorageChronicle.App;

public partial class DiskJanitorScheduleControl : UserControl
{
    public string Drive { get; set; } = "System";

    private DiskJanitorSchedule? _saved;
    private string ValueName => Drive == "Data" ? "DataSchedule" : "SystemSchedule";

    public DiskJanitorScheduleControl() => InitializeComponent();

    private void Schedule_Loaded(object sender, RoutedEventArgs e) => Reload();

    internal void Reload()
    {
        _saved = null;
        AutomaticChecks.IsEnabled = CheckMinutes.IsEnabled = false;
        try
        {
            EnsureAvailable();
            try { _saved = ReadSchedule(); }
            catch (ArgumentException)
            {
                AutomaticChecks.IsChecked = false;
                CheckMinutes.Text = DiskJanitorSchedule.Default.Minutes.ToString(CultureInfo.InvariantCulture);
                AutomaticChecks.IsEnabled = CheckMinutes.IsEnabled = true;
                ScheduleStatus.Text = "The saved schedule is invalid and paused. Save valid settings to replace it.";
                UpdateSave();
                return;
            }

            AutomaticChecks.IsChecked = _saved.Enabled;
            CheckMinutes.Text = _saved.Minutes.ToString(CultureInfo.InvariantCulture);
            AutomaticChecks.IsEnabled = CheckMinutes.IsEnabled = true;
            ScheduleStatus.Text = Describe(_saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ScheduleStatus.Text = ex.Message;
        }
        UpdateSave();
    }

    private static void EnsureAvailable()
    {
        if (Registry.GetValue(DiskJanitorProcess.RegistrationKey, "ScheduleVersion", null) is not 1 ||
            Registry.GetValue(DiskJanitorProcess.RegistrationKey, "InstallDirectory", null) is not string directory ||
            !File.Exists(Path.Combine(directory, "DiskJanitorSchedule.ps1")))
            throw new IOException("Install the matching DiskJanitor engine to manage automatic checks.");
    }

    private DiskJanitorSchedule ReadSchedule() =>
        Registry.GetValue(DiskJanitorProcess.RegistrationKey, ValueName, null) switch
        {
            null => DiskJanitorSchedule.Default,
            string value => DiskJanitorSchedule.Parse(value),
            _ => throw new ArgumentException("The saved schedule is invalid.")
        };

    private DiskJanitorSchedule? ReadDraft() =>
        int.TryParse(CheckMinutes.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) &&
            minutes is >= DiskJanitorSchedule.MinimumMinutes and <= DiskJanitorSchedule.MaximumMinutes
            ? new(AutomaticChecks.IsChecked == true, minutes)
            : null;

    private void Schedule_Changed(object sender, RoutedEventArgs e)
    {
        if (SaveSchedule is not null)
            UpdateSave();
    }

    private void UpdateSave()
    {
        var draft = ReadDraft();
        SaveSchedule.IsEnabled = CheckMinutes.IsEnabled && draft is not null && draft != _saved;
        if (CheckMinutes.IsEnabled && draft is null)
            ScheduleStatus.Text = "Enter a check interval from 1 to 1,440 whole minutes.";
        else if (_saved is not null && draft is not null)
            ScheduleStatus.Text = draft == _saved ? Describe(_saved) : "Save the schedule to apply your changes.";
    }

    private void Schedule_Save(object sender, RoutedEventArgs e)
    {
        if (ReadDraft() is not { } draft)
            return;
        try
        {
            EnsureAvailable();
            DiskJanitorSchedule? actual = null;
            try { actual = ReadSchedule(); }
            catch (ArgumentException) when (_saved is null) { }
            if (actual != _saved)
            {
                Reload();
                ScheduleStatus.Text = "The saved schedule changed. The latest settings are shown.";
                return;
            }
            if (draft.Enabled)
            {
                string checkpoint = Drive == "Data" ? "DataLastAutomaticCheck" : "SystemLastAutomaticCheck";
                Registry.SetValue(DiskJanitorProcess.RegistrationKey, checkpoint, DateTime.UtcNow.ToFileTimeUtc(), RegistryValueKind.QWord);
            }
            Registry.SetValue(DiskJanitorProcess.RegistrationKey, ValueName, draft.Serialize(), RegistryValueKind.String);
            _saved = draft;
            UpdateSave();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            ScheduleStatus.Text = ex.Message;
        }
    }

    private static string Describe(DiskJanitorSchedule schedule) => schedule.Enabled
        ? $"Checks run every {schedule.Minutes} min, timed from the last check. Saving restarts the timer, and the first check after you sign in comes {schedule.Minutes} min later."
        : "Automatic checks are off. Manual cleanup is available.";
}
