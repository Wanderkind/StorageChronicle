using System.Globalization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

public sealed record DiskJanitorRun(DateTimeOffset Finished, string Drive, string Source, string Outcome,
    long BeforeBytes, long AfterBytes, string Details)
{
    private static readonly Regex Line = new(@"^\[(?<time>[^\]]+)\] (?<level>[A-Z]+) (?<message>.*)$");
    private static readonly Regex Start = new(
        @"^(?<drive>[A-Za-z]:) free before: (?<bytes>[0-9]+) bytes .* WhatIf=(?<preview>True|False) Scheduled=(?<scheduled>True|False)");
    private static readonly Regex FreeAfter = new(@"(?:^[A-Za-z]: free after run: |Free after(?: check)?: )(?<bytes>[0-9]+) bytes");

    public static DiskJanitorRun? ReadLastCompleted(string logDirectory)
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
            var last = ParseLastCompleted(ReadLog(file.FullName));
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
