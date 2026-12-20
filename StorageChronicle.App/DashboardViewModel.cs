using System.Globalization;
using System.IO;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>One drive on the dashboard. Every value names its source and time; unknown values say so.</summary>
internal sealed record DriveCard(
    string Key, string Title, string Space, double UsedPercent, bool SpaceKnown, string SpaceSource,
    string Reclaimable, string LastRun, bool Attention, string Automatic, bool CanOpen);

/// <summary>
/// One reading in the history table. Deliberately not a record: two readings can show identical text
/// (same second, same value), and WPF matches automation peers to rows by equality. Rows that compare
/// equal across two renders make the table reuse cell peers of rows that no longer exist, which then
/// read as blank to assistive technology. Each row is therefore its own identity.
/// </summary>
internal sealed class SeriesRow(string time, string free, string capacity, string source)
{
    public string Time { get; } = time;
    public string Free { get; } = free;
    public string Capacity { get; } = capacity;
    public string Source { get; } = source;
}

internal sealed record GrowthRow(string Folder, string Growth, string Note);

/// <summary>Loads dashboard panels from existing evidence. Nothing here scans, previews or cleans.</summary>
internal static class DashboardData
{
    public static string Format(long? bytes) => bytes is { } value ? CleanupPolicy.FormatGiB(value) : "unavailable";

    public static string SystemMount =>
        Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

    /// <summary>Enrolled drives from drives.json, or the system drive and D: when profiles do not exist yet.</summary>
    public static IReadOnlyList<DriveProfile> Drives(JanitorEnvironment janitor)
    {
        try
        {
            if (DriveProfileSet.Load(janitor.ConfigurationDirectory) is { } set)
                return set.Profiles;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
        var drives = new List<DriveProfile> { new("System", DriveRole.System, null, SystemMount.TrimEnd('\\'), SystemMount, DateTimeOffset.MinValue) };
        if (Directory.Exists(@"D:\"))
            drives.Add(new("Data", DriveRole.Data, null, "D:", @"D:\", DateTimeOffset.MinValue));
        return drives;
    }

    public static DriveCard LoadDrive(DriveProfile profile, JanitorEnvironment janitor, DateTime nowUtc)
    {
        string? mount = profile.Role == DriveRole.Extra ? profile.VolumeId is { } id ? VolumeIdentity.FindMount(id) : null : profile.Mount;
        bool connected = mount is not null;
        string title = profile.Role == DriveRole.Extra ? $"{profile.DisplayName} ({(mount ?? profile.Mount).TrimEnd('\\')})" : profile.Mount.TrimEnd('\\');
        long? free = null, total = null;
        string? volumeId = null;
        if (connected)
        {
            try
            {
                var drive = new DriveInfo(mount!);
                if (drive.IsReady)
                {
                    free = drive.AvailableFreeSpace;
                    total = drive.TotalSize;
                    volumeId = VolumeIdentity.TryVolumeId(mount!);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        string space = !connected ? "Not connected"
            : free is null || total is null ? "Free space unavailable (offline or access denied)"
            : $"{Format(free)} free of {Format(total)}";
        double used = free is { } f && total is { } t && t > 0 ? 100.0 * (t - f) / t : 0;

        var preview = DashboardSummary.DescribePreview(profile.Key, CleanupPreviewSummaries.Read(janitor.ConfigurationDirectory, profile.Key), volumeId, DateTimeOffset.UtcNow);
        string reclaimable = preview.State == PreviewEvidenceState.PreviewNeeded
            ? preview.Message
            : $"About {Format(preview.EstimatedBytes)} in {preview.EntryCount:N0} file(s) — estimate. {preview.Message}";

        string lastRun;
        bool attention = false;
        try
        {
            var last = JanitorHistory.ReadLatest(profile.Key, janitor.ConfigurationDirectory, JanitorHistory.LogsDirectory(janitor));
            if (last is null)
                lastRun = "No cleanup recorded yet.";
            else
            {
                attention = last.NeedsAttention;
                string change = last.FreeBefore is { } before && last.FreeAfter is { } after
                    ? $", observed free-space change {(after - before >= 0 ? "+" : "")}{Format(after - before)}"
                    : last.MeasurementWarning is not null ? ", files removed; final free space unavailable" : "";
                lastRun = $"{(attention ? "Needs attention: " : "")}{last.Source} {last.When.ToLocalTime():g} · {last.Status}{change}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { lastRun = "History unavailable: " + ex.Message; }

        var driveSchedule = DiskJanitorScheduleStore.ReadDrive(profile.Key, janitor.GetValue);
        var stored = driveSchedule.Schedule;
        var checkState = driveSchedule.State;
        DateTime? signIn = null;
        try { signIn = WindowsSession.SignInUtc; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        bool installed = janitor.GetValue("ScheduleVersion") is 1;
        var status = installed
            ? DashboardSummary.DescribeAutomaticCheck(profile.Key, stored, signIn, checkState, connected, nowUtc)
            : new AutomaticCheckStatus(profile.Key, AutomaticCheckState.Unavailable, null, null, "DiskJanitor is not installed.");
        string automatic = status.State switch
        {
            AutomaticCheckState.Scheduled => $"Next automatic check about {status.NextUtc!.Value.ToLocalTime():g} ({status.Message})",
            _ => status.Message
        };
        return new(profile.Key, title, space, used, free is not null, connected && free is not null ? $"measured {DateTime.Now:t}" : "",
            reclaimable, lastRun, attention, automatic, true);
    }

    /// <summary>Local time with seconds, so readings taken in the same minute stay distinguishable.</summary>
    public static string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Table rows, newest first, from the same view the chart and summary use.</summary>
    public static IReadOnlyList<SeriesRow> Rows(FreeSpaceHistoryView view) => view.NewestFirst
        .Select(point => new SeriesRow(LocalTime(point.ObservedUtc) + (point.GapBefore ? "  (after a gap)" : ""),
            Format(point.FreeBytes), Format(point.CapacityBytes), point.Source)).ToList();
}
