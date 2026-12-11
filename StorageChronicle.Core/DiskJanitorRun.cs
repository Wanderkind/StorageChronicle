using System.Globalization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

public sealed record DiskJanitorRun(DateTimeOffset Finished, string Drive, string Source, string Outcome,
    long? BeforeBytes, long? AfterBytes, string Details)
{
    private static readonly Regex Line = new(@"^\[(?<time>[^\]]+)\] (?<level>[A-Z]+) (?<message>.*)$");
    private static readonly Regex Start = new(
        @"^(?<drive>[A-Za-z]:) free before: (?<bytes>[0-9]+) bytes .* WhatIf=(?<preview>True|False) Scheduled=(?<scheduled>True|False)");
    private static readonly Regex FreeAfter = new(@"(?:^[A-Za-z]: free after run: |Free after(?: check)?: )(?<bytes>[0-9]+) bytes");
    private static readonly Regex LegacyDataRemoval = new(@"^D: removed [0-9]+ candidates totaling ");
    private static readonly Regex DataFree = new(@"^Has (?<bytes>[0-9]+) bytes", RegexOptions.IgnoreCase);
    private static readonly Regex DataRemoval = new(@"^Removed (?<count>[0-9]+) ", RegexOptions.IgnoreCase);
    private const string DataCompleted = "D: completed run | ";

    public static DiskJanitorRun? ReadLastCompleted(string logDirectory) => ReadLatest(logDirectory, ParseLastCompleted);

    public static DiskJanitorRun? ReadLastDataDriveCheck(string logDirectory) =>
        ReadLatest(logDirectory, ParseLastDataDriveCheck);

    private static T? ReadLatest<T>(string logDirectory, Func<IEnumerable<string>, T?> parse) where T : class
    {
        var directory = new DirectoryInfo(logDirectory);
        if (!directory.Exists)
            return null;
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("DiskJanitor log directory uses a reparse point.");

        foreach (var file in directory.EnumerateFiles("*.log").OrderByDescending(file => file.Name))
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            var last = parse(ReadLog(file.FullName));
            if (last is not null)
                return last;
        }
        return null;
    }

    private static IEnumerable<string> ReadLog(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    public static DiskJanitorRun? ParseLastDataDriveCheck(IEnumerable<string> lines)
    {
        const string scheduledPrefix = "D: scheduled result | ";
        const string manualPrefix = "D: manual result | ";
        DiskJanitorRun? last = null;
        bool legacyScheduled = false;
        foreach (string text in lines)
        {
            var line = Line.Match(text);
            if (!line.Success)
                continue;
            string message = line.Groups["message"].Value;
            string level = line.Groups["level"].Value;
            if (level == "INFO" && Start.Match(message) is { Success: true } start)
            {
                legacyScheduled = start.Groups["scheduled"].Value == "True" && start.Groups["preview"].Value == "False";
                continue;
            }

            if (level != "DATA" || !DateTimeOffset.TryParseExact(line.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss zzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var finished))
                continue;

            if (message.StartsWith(DataCompleted, StringComparison.Ordinal))
            {
                string[] fields = message[DataCompleted.Length..].Split(" | ", 5, StringSplitOptions.None);
                if (fields.Length == 5 && fields[0] is "Scheduled" or "Manual" && fields[1].Length > 0)
                    last = new(finished, "D:", fields[0], fields[1], ReadBytes(fields[2]), ReadBytes(fields[3]), fields[4]);
                legacyScheduled = false;
            }
            else if (message.StartsWith(scheduledPrefix, StringComparison.Ordinal))
                last = ParseLegacyDataResult(finished, "Scheduled", message[scheduledPrefix.Length..]);
            else if (message.StartsWith(manualPrefix, StringComparison.Ordinal))
                last = ParseLegacyDataResult(finished, "Manual", message[manualPrefix.Length..]);
            else if (legacyScheduled && (message.StartsWith("D: has ", StringComparison.Ordinal) ||
                LegacyDataRemoval.IsMatch(message) ||
                message.StartsWith("D: deferred | ", StringComparison.Ordinal) ||
                message.StartsWith("D: cleanup skipped | ", StringComparison.Ordinal)))
            {
                last = ParseLegacyDataResult(finished, "Scheduled", message[3..]);
                legacyScheduled = false;
            }
        }
        return last;
    }

    private static DiskJanitorRun ParseLegacyDataResult(DateTimeOffset finished, string source, string message)
    {
        long? free = ReadBytes(DataFree.Match(message).Groups["bytes"].Value);
        if (free is not null)
            return new(finished, "D:", source, "OK", free, free, "");

        long? after = ReadBytes(FreeAfter.Match(message).Groups["bytes"].Value);
        var removed = DataRemoval.Match(message);
        if (removed.Success)
            return new(finished, "D:", source, removed.Groups["count"].Value == "0" ? "No items removed" : "Cleanup complete",
                null, after, "");
        string outcome = message.StartsWith("Deferred", StringComparison.OrdinalIgnoreCase) ? "Deferred" :
            message.StartsWith("Cleanup skipped", StringComparison.OrdinalIgnoreCase) ? "Completed with errors" : "No items removed";
        int separator = message.IndexOf(" | ", StringComparison.Ordinal);
        return new(finished, "D:", source, outcome, null, after, separator >= 0 ? message[(separator + 3)..] : message);
    }

    private static long? ReadBytes(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) ? bytes : null;

    public static DiskJanitorRun? ParseLastCompleted(IEnumerable<string> lines)
    {
        DiskJanitorRun? last = null;
        string? source = null;
        string drive = "";
        string? error = null;
        string? deferral = null;
        long before = 0;
        bool removed = false;
        foreach (string text in lines)
        {
            Match line = Line.Match(text);
            if (!line.Success)
                continue;
            string message = line.Groups["message"].Value;
            string level = line.Groups["level"].Value;
            Match start = Start.Match(message);
            if (level == "INFO" && start.Success)
            {
                drive = start.Groups["drive"].Value;
                source = start.Groups["preview"].Value == "True" ||
                    !long.TryParse(start.Groups["bytes"].Value, out before)
                    ? null
                    : start.Groups["scheduled"].Value == "True" ? "Scheduled" : "Manual";
                error = deferral = null;
                removed = false;
                continue;
            }
            if (message.StartsWith("Fixture-only installer test", StringComparison.Ordinal))
                source = null;
            if (source is null)
                continue;
            if (level == "ERROR") error ??= message;
            if (level == "DEFER") deferral = message;
            if (level == "REMOVED") removed = true;

            bool terminal = level == "OK" ||
                (level == "DEFER" && message.Contains("Free after check: ", StringComparison.Ordinal)) ||
                (level == "INFO" && message.StartsWith(drive + " free after run: ", StringComparison.Ordinal));
            if (!terminal || !long.TryParse(FreeAfter.Match(message).Groups["bytes"].Value, out long after) ||
                !DateTimeOffset.TryParseExact(line.Groups["time"].Value, "yyyy-MM-dd HH:mm:ss zzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var finished))
                continue;

            string outcome = level == "OK" ? "OK" :
                deferral is not null ? "Deferred" :
                error is not null ? "Completed with errors" :
                removed ? "Cleanup complete" : "No items removed";
            last = new(finished, drive, source, outcome, before, after, deferral ?? error ?? "");
            source = null;
        }
        return last;
    }
}
