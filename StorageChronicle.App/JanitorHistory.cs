using System.IO;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>The latest run on one drive, from structured run records or, for older runs, the engine logs.</summary>
internal sealed record JanitorRunSummary(DateTimeOffset When, string Source, string Status, long? FreeBefore, long? FreeAfter,
    int? Removed, long? RemovedBytes, string Reason, bool NeedsAttention, string? MeasurementWarning = null);

internal static class JanitorHistory
{
    public static JanitorRunSummary? ReadLatest(string drive, string configurationDirectory, string? logsDirectory)
    {
        var record = CleanupRunRecords.ReadLatest(CleanupRunRecords.DirectoryFor(configurationDirectory, drive), DiskJanitorProcess.ProcessAlive);
        DiskJanitorRun? legacy = null;
        if (logsDirectory is not null && drive is "System" or "Data")
            legacy = drive == "Data" ? DiskJanitorRun.ReadLastDataDriveCheck(logsDirectory) : DiskJanitorRun.ReadLastCompleted(logsDirectory);
        DateTimeOffset? recordTime = record?.FinishedUtc ?? record?.LastUpdateUtc ?? record?.StartedUtc;
        if (record is not null && (legacy is null || recordTime >= legacy.Finished))
            return new(recordTime!.Value, record.Source, DiskJanitorTab.StatusName(record.Status), record.FreeBeforeBytes, record.FreeAfterBytes,
                record.RemovedCount, record.RemovedBytes, record.StopReason ?? "",
                record.Status is CleanupStatus.Interrupted or CleanupStatus.Partial or CleanupStatus.Failed || record.ReviewRequired,
                record.MeasurementWarning);
        if (legacy is null)
            return null;
        return new(legacy.Finished, legacy.Source, legacy.Outcome, legacy.BeforeBytes, legacy.AfterBytes, null, null, legacy.Details,
            legacy.Outcome.Contains("error", StringComparison.OrdinalIgnoreCase));
    }

    public static string? LogsDirectory(JanitorEnvironment janitor)
    {
        try { return Path.Combine(janitor.ResolveInstallDirectory(), "logs"); }
        catch (Exception ex) when (ex is IOException or ArgumentException) { return null; }
    }
}
