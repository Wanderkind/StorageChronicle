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
    private string? _savedGeneration;

    /// <summary>Raised after a schedule is saved, so the next check can be shown at once.</summary>
    public event EventHandler? ScheduleSaved;

    public DiskJanitorScheduleControl() => InitializeComponent();

    private void Schedule_Loaded(object sender, RoutedEventArgs e) => Reload();

    internal void Reload()
    {
        _saved = null;
        _savedGeneration = null;
        AutomaticChecks.IsEnabled = CheckMinutes.IsEnabled = false;
        try
        {
            EnsureAvailable();
            var driveState = DiskJanitorScheduleStore.ReadDrive(Drive, Janitor.GetValue);
            if (driveState.Schedule.IsPaused)
            {
                AutomaticChecks.IsChecked = false;
                CheckMinutes.Text = DiskJanitorSchedule.Default.Minutes.ToString(CultureInfo.InvariantCulture);
                AutomaticChecks.IsEnabled = CheckMinutes.IsEnabled = true;
                ScheduleStatus.Text = "Automatic checks are paused because the saved schedule is invalid or unreadable. " +
                    "Nothing was changed; save valid settings to replace it.";
                UpdateSave();
                return;
            }

            _saved = driveState.Schedule.Schedule;
            _savedGeneration = driveState.Generation;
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
            SavedDriveSchedule? saved = null;
            bool conflict = false;
            Janitor.WithSettingsLock(() =>
            {
                var current = DiskJanitorScheduleStore.ReadDrive(Drive, Janitor.GetValue);
                bool sameSchedule = !current.Schedule.IsPaused && current.Schedule.Schedule == _saved;
                bool sameGeneration = string.Equals(current.Generation, _savedGeneration, StringComparison.Ordinal);
                if (_saved is not null && (!sameSchedule || !sameGeneration))
                {
                    conflict = true;
                    return;
                }
                if (_saved is null && !current.Schedule.IsPaused)
                {
                    conflict = true;
                    return;
                }
                saved = DiskJanitorScheduleStore.Save(
                    Drive,
                    draft,
                    DateTime.UtcNow,
                    Janitor.GetValue,
                    (name, value, kind) => Janitor.SetValue(name, value, Enum.Parse<RegistryValueKind>(kind)),
                    Janitor.DeleteValue,
                    expectedGeneration: _saved is null ? null : _savedGeneration);
            });
            if (conflict || saved is null)
            {
                Reload();
                ScheduleStatus.Text = "The saved schedule changed. The latest settings are shown.";
                return;
            }
            _saved = saved.Schedule;
            _savedGeneration = saved.Generation;
            UpdateSave();
            ScheduleSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.Security.SecurityException)
        {
            ScheduleStatus.Text = ex.Message;
        }
    }

    /// <summary>
    /// Describes when the scheduled task will next check this drive, from the saved
    /// schedule, the authoritative state record and the Windows sign-in time.
    /// </summary>
    internal string DescribeNextCheck(DateTime nowUtc)
    {
        StoredDriveSchedule driveState;
        DateTime signIn;
        try
        {
            EnsureAvailable();
            driveState = DiskJanitorScheduleStore.ReadDrive(Drive, Janitor.GetValue);
            if (driveState.Schedule.IsPaused)
                return "Next automatic check: paused, because the saved schedule is invalid.";
            signIn = WindowsSession.SignInUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "Next automatic check: unavailable. " + ex.Message;
        }

        var schedule = driveState.Schedule.Schedule;
        var state = driveState.State;
        string lastCheck = DashboardSummary.DescribeLastCheck(state, schedule, signIn);
        if (!schedule.Enabled)
            return "Next automatic check: off. Turn on automatic checks to schedule one.";
        if (state.NextCheckUtc(schedule, signIn) is not { } next)
            return "Next automatic check: unavailable. The next check time cannot be represented." + lastCheck;

        // The task polls once a minute, so show the minute the check should start in without overflowing DateTime.MaxValue.
        const long minute = TimeSpan.TicksPerMinute;
        long maxRoundedTicks = DateTime.MaxValue.Ticks / minute * minute;
        DateTime start = next.Ticks > maxRoundedTicks
            ? DateTime.MaxValue
            : new DateTime((next.Ticks + minute - 1) / minute * minute, DateTimeKind.Utc);
        TimeSpan wait = start - nowUtc;
        if (wait <= TimeSpan.FromMinutes(1))
            return (wait >= TimeSpan.FromMinutes(-2)
                ? "Next automatic check: due now."
                : $"Next automatic check: due since {start.ToLocalTime():g}, waiting for the scheduled task.") + lastCheck;
        string remaining = wait.TotalHours >= 1
            ? $"{(long)wait.TotalHours} h {wait.Minutes} min"
            : $"{(long)Math.Ceiling(wait.TotalMinutes)} min";
        return $"Next automatic check: about {start.ToLocalTime():g} (in {remaining})." + lastCheck;
    }

    private static string Describe(DiskJanitorSchedule schedule) => schedule.Enabled
        ? $"Checks run every {schedule.Minutes} min, timed from the last check. Saving restarts the timer, and the first check after you sign in comes {schedule.Minutes} min later."
        : "Automatic checks are off. Turn them on and select Save schedule to allow automatic cleanup on this drive. Manual cleanup is available.";
}
