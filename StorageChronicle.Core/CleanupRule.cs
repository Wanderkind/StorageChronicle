using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

/// <summary>The kinds of cleanup rules and their default authorization.</summary>
public enum CleanupRuleKind
{
    /// <summary>One file, approved by exact identity and metadata.</summary>
    IndividualFile,
    /// <summary>A frozen list of the files reviewed in a folder; a new or changed file blocks the group.</summary>
    FolderContents,
    /// <summary>An anchored filename pattern under one approved folder; includes future matches.</summary>
    FilenamePattern,
    /// <summary>An age filter in whole days, combined with a pattern as an intersection.</summary>
    OlderThan,
    /// <summary>A named built-in cache provider with allowlist, activity and cooldown checks.</summary>
    ApplicationCache,
    /// <summary>A system-only Windows cleanup category with capability checks.</summary>
    WindowsCategory
}

public sealed record CleanupRuleDescription(CleanupRuleKind Kind, bool IncludesFutureFiles, string Authorization, string? Restriction);

/// <summary>
/// Shared rule semantics for every drive. Wildcards apply to file names only (never folders), the
/// selected root folder itself is always kept, recursion has an explicit maximum depth and ages are
/// whole days measured against a UTC cutoff. Role-specific restrictions (system-drive profile scope,
/// disposable extensions and protected locations) stay in force and no rule kind can bypass them.
/// </summary>
public static class CleanupRules
{
    public const int MaximumDepth = 32;
    public const int MaximumAgeDays = 36500;

    /// <summary>The legacy monthly download rule kept as a restricted adapter (see <see cref="LegacyLichessEquivalent"/>).</summary>
    public static readonly Regex LegacyLichessName = new(@"\Alichess_db_standard_rated_[0-9]{4}-(?:0[1-9]|1[0-2])\.pgn(?:\.zst)?\z");

    public static bool TryValidate(DiskJanitorPattern pattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pattern.Name) || pattern.Name.Length > 255 || pattern.Name.Trim() != pattern.Name)
            error = "Enter a filename pattern such as *.tmp or backup-????.zip.";
        else if (pattern.Name.IndexOfAny(['\\', '/', ':', '"', '<', '>', '|', '[', ']', '`', '\0']) >= 0)
            error = "Patterns match file names only. Use * and ? as wildcards; folders, brackets and backticks are not allowed.";
        else if (pattern.Name is "." or "..")
            error = "Enter a filename pattern.";
        else if (pattern.MaxDepth is < 0 or > MaximumDepth || (!pattern.Recurse && pattern.MaxDepth != 0))
            error = $"Subfolder depth must be from 1 to {MaximumDepth} when subfolders are included, otherwise 0.";
        else if (pattern.Recurse && pattern.MaxDepth == 0)
            error = $"Subfolder depth must be from 1 to {MaximumDepth} when subfolders are included.";
        else if (pattern.OlderThanDays is < 1 or > MaximumAgeDays)
            error = "Files must be at least one whole day old; enter an age from 1 to 36,500 days.";
        return error is null;
    }

    /// <summary>Case-insensitive, culture-invariant match of a file name against * and ? wildcards.</summary>
    public static bool Matches(string pattern, string fileName) =>
        Regex.IsMatch(fileName, "\\A" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>The UTC cutoff: files modified or created at or after it are too new.</summary>
    public static DateTime CutoffUtc(DateTime nowUtc, int olderThanDays) => nowUtc.AddDays(-Math.Max(1, olderThanDays));

    public static CleanupRuleDescription Describe(DiskJanitorDataGroup group) => group.Kind switch
    {
        "pattern" => new(CleanupRuleKind.FilenamePattern, true,
            "Anchored filename pattern under one approved folder, with a whole-day age filter.", null),
        "lichess" => new(CleanupRuleKind.FilenamePattern, true,
            "Legacy monthly download rule: exact archive names in the approved lichess-database folder only, older than 24 hours.",
            "Kept as a restricted adapter because a wildcard pattern would also accept names it rejects."),
        _ when group.FolderIdentity is not null => new(CleanupRuleKind.FolderContents, false,
            "Only the files reviewed when the folder was added; any new or changed file blocks the group.", null),
        _ => new(CleanupRuleKind.IndividualFile, false, "Only this exact reviewed file, unchanged.", null)
    };

    public static CleanupRuleDescription Describe(DiskJanitorPriority step) => DiskJanitorPriorities.IsFolder(step)
        ? new(CleanupRuleKind.FilenamePattern, true,
            "Disposable .tmp, .log, .dmp and .cache files older than 24 hours in this profile folder, including future files.",
            "System drive: inside your profile only; protected, synced, redirected, project and managed folders are refused.")
        : new(CleanupRuleKind.ApplicationCache, true,
            "Built-in provider with an allowlist, activity checks, age limits and cooldowns.", "System drive only.");

    /// <summary>
    /// Whether a wildcard pattern accepts exactly the legacy rule's filename language. Glob
    /// wildcards cannot express the month range or the case-sensitive literal, so every candidate
    /// is compared with the legacy matcher on positive and near-miss names.
    /// </summary>
    public static bool LegacyLichessEquivalent(string pattern, out string reason)
    {
        string[] positives = ["lichess_db_standard_rated_2024-01.pgn", "lichess_db_standard_rated_2013-12.pgn.zst"];
        string[] nearMisses =
        [
            "lichess_db_standard_rated_2024-13.pgn", "lichess_db_standard_rated_2024-00.pgn", "LICHESS_DB_STANDARD_RATED_2024-01.pgn",
            "lichess_db_standard_rated_24-01.pgn", "lichess_db_standard_rated_2024-01.pgn.bak", "lichess_db_blitz_rated_2024-01.pgn",
            "lichess_db_standard_rated_2024-1.pgn", "lichess_db_standard_rated_abcd-01.pgn"
        ];
        foreach (string name in positives.Concat(nearMisses))
        {
            bool legacy = LegacyLichessName.IsMatch(name);
            if (legacy != Matches(pattern, name))
            {
                reason = $"'{pattern}' {(legacy ? "rejects" : "accepts")} '{name}', which the legacy rule {(legacy ? "accepts" : "rejects")}.";
                return false;
            }
        }
        reason = "Equivalent on all fixtures.";
        return true;
    }
}
