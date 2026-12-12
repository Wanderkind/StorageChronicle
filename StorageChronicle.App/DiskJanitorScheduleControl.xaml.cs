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
    // System and Data use their existing value names; enrolled drives use their profile key.
    private string ValueName => Drive + "Schedule";
    private string CheckpointName => Drive + "LastAutomaticCheck";

    /// <summary>Raised after a schedule is saved, so the next check can be shown at once.</summary>
    public event EventHandler? ScheduleSaved;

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
                ScheduleStatus.Text = "Automatic checks are paused because the saved schedule is invalid or unreadable. " +
                    "Nothing was changed; save valid settings to replace it.";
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

    private static JanitorEnvironment Janitor => JanitorEnvironment.Current;

    private static void EnsureAvailable()
    {
        if (Janitor.GetValue("ScheduleVersion") is not 1 ||
            Janitor.GetValue("InstallDirectory") is not string directory ||
            !File.Exists(Path.Combine(directory, "DiskJanitorSchedule.ps1")))
            throw new IOException("Install the matching DiskJanitor engine to manage automatic checks.");
    }

    // Missing means off; an invalid or unreadable value is paused and shown, never silently replaced.
    private DiskJanitorSchedule ReadSchedule()
    {
        var stored = DiskJanitorSchedule.ReadStored(() => Janitor.GetValue(ValueName));
        return stored.IsPaused ? throw new ArgumentException(stored.Problem) : stored.Schedule;
    }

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
            // Only this drive's values change; the other drive's schedule and timer are untouched. The anchor
            // written here times the next check; it is not a successful check. A saved change never inherits a retry.
            if (draft.Enabled)
                Janitor.SetValue(CheckpointName, DateTime.UtcNow.ToFileTimeUtc(), RegistryValueKind.QWord);
            foreach (string name in DiskJanitorCheckState.RetryValueNames(Drive))
                Janitor.DeleteValue(name);
            Janitor.SetValue(ValueName, draft.Serialize(), RegistryValueKind.String);
            _saved = draft;
            UpdateSave();
            ScheduleSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            ScheduleStatus.Text = ex.Message;
        }
    }

    /// <summary>
    /// Describes when the scheduled task will next check this drive, from the saved
    /// schedule, the last automatic check and the Windows sign-in time.
    /// </summary>
    internal string DescribeNextCheck(DateTime nowUtc)
    {
        DiskJanitorSchedule schedule;
        DateTime signIn;
        try
        {
            EnsureAvailable();
            schedule = ReadSchedule();
            signIn = WindowsSession.SignInUtc;
        }
        catch (ArgumentException) { return "Next automatic check: paused, because the saved schedule is invalid."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "Next automatic check: unavailable. " + ex.Message;
        }

        var state = DiskJanitorCheckState.Read(Drive, Janitor.GetValue);
        string lastCheck = DashboardSummary.DescribeLastCheck(state);
        if (state.NextCheckUtc(schedule, signIn) is not { } next)
            return "Next automatic check: off. Turn on automatic checks to schedule one.";

        // The task polls once a minute, so show the minute the check should start in.
        const long minute = TimeSpan.TicksPerMinute;
        DateTime start = new((next.Ticks + minute - 1) / minute * minute, DateTimeKind.Utc);
        TimeSpan wait = start - nowUtc;
        if (wait <= TimeSpan.FromMinutes(1))
            return (wait >= TimeSpan.FromMinutes(-2)
                ? "Next automatic check: due now."
                : $"Next automatic check: due since {start.ToLocalTime():g}, waiting for the scheduled task.") + lastCheck;
        string remaining = wait.TotalHours >= 1
            ? $"{(int)wait.TotalHours} h {wait.Minutes} min"
            : $"{(int)Math.Ceiling(wait.TotalMinutes)} min";
        return $"Next automatic check: about {start.ToLocalTime():g} (in {remaining})." + lastCheck;
    }

    private static string Describe(DiskJanitorSchedule schedule) => schedule.Enabled
        ? $"Checks run every {schedule.Minutes} min, timed from the last check. Saving restarts the timer, and the first check after you sign in comes {schedule.Minutes} min later."
        : "Automatic checks are off. Turn them on and select Save schedule to allow automatic cleanup on this drive. Manual cleanup is available.";
}
