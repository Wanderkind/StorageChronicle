using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

/// <summary>How an interactive cleanup decides when to stop.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CleanupMode>))]
public enum CleanupMode
{
    /// <summary>Stop when measured free space meets or exceeds the target.</summary>
    ReachTarget,
    /// <summary>Stop when the measured free-space gain since the start reaches the requested amount.</summary>
    FreeAmount,
    /// <summary>Process only the selected reviewed entries, subject to every safety guard.</summary>
    AllSelected
}

/// <summary>Terminal states of a cleanup run or preview. Never infer success from a missing state.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CleanupStatus>))]
public enum CleanupStatus
{
    Running,
    NoAction,
    Deferred,
    TargetReached,
    SelectionCompleted,
    GoalUnmet,
    Cancelled,
    Interrupted,
    Partial,
    Failed,
    Busy,
    ReviewRequired,
    PreviewComplete,
    PreviewIncomplete
}

/// <summary>One reviewed file. Identity is the volume serial, file index and creation time (40 hex digits).</summary>
public sealed record CleanupEntry(
    string Id,
    string RuleId,
    string RuleLabel,
    int Rank,
    string Path,
    string Identity,
    string? ParentIdentity,
    long Length,
    long LastWriteFileTimeUtc,
    long? AllocatedBytes,
    string Reason)
{
    [JsonIgnore] public string Key => Path.ToUpperInvariant();
    [JsonIgnore] public DateTimeOffset LastWriteUtc => DateTimeOffset.FromFileTime(LastWriteFileTimeUtc).ToUniversalTime();

    /// <summary>Whether two observations describe the same unchanged file.</summary>
    public bool SameFile(CleanupEntry other) =>
        string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Identity, other.Identity, StringComparison.Ordinal) &&
        Length == other.Length && LastWriteFileTimeUtc == other.LastWriteFileTimeUtc;
}

/// <summary>An item the preview saw but did not offer, with the reason. Display only.</summary>
public sealed record CleanupSkip(string Path, string Reason);

/// <summary>
/// An immutable inventory produced by the cleanup engine during a read-only preview.
/// The digest of its exact serialized bytes binds a request to it. A digest alone never
/// authorizes a path: the engine independently recomputes eligibility before deleting.
/// </summary>
public sealed record CleanupPlan(
    int SchemaVersion,
    string EngineVersionText,
    string PlanId,
    DateTimeOffset CreatedUtc,
    string Drive,
    string VolumeId,
    string DisplayRoot,
    string SettingsRevision,
    string PrioritiesRevision,
    bool Complete,
    string[] Warnings,
    long TargetBytes,
    long FreeBytes,
    int EntryCount,
    long TotalBytes,
    CleanupEntry[] Entries,
    CleanupSkip[] Skipped)
{
    public const int CurrentSchema = 1;
    public const string EngineVersion = "2.0.0";
}

public sealed record CleanupRequest(
    int SchemaVersion,
    string PlanId,
    string PlanDigest,
    string[] Selected,
    CleanupMode Mode,
    long? RequestedBytes,
    long TargetBytes,
    string VolumeId)
{
    public const int CurrentSchema = 1;
}

public sealed record CleanupResult(
    int SchemaVersion,
    string RunId,
    string? PlanId,
    string Drive,
    string? VolumeId,
    string Source,
    CleanupMode? Mode,
    CleanupStatus Status,
    string? StopReason,
    int SelectedCount,
    long SelectedBytes,
    int RemovedCount,
    long RemovedBytes,
    int SkippedCount,
    long? FreeBeforeBytes,
    long? FreeAfterBytes,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    Dictionary<string, int>? SkippedReasons,
    string[]? Errors,
    int? OwnerProcessId,
    DateTimeOffset? OwnerStartUtc,
    DateTimeOffset? LastUpdateUtc)
{
    /// <summary>Measured change in free space, which is not the same as summed file sizes.</summary>
    [JsonIgnore]
    public long? MeasuredFreeChangeBytes => FreeBeforeBytes is { } before && FreeAfterBytes is { } after ? after - before : null;

    /// <summary>
    /// True when the reviewed selection is no longer valid: a selected file was missing, changed, relinked or
    /// no longer permitted, so the engine stopped. The plan is used up; preview again before cleaning up.
    /// Older records without this field read as false.
    /// </summary>
    public bool ReviewRequired { get; init; }

    /// <summary>The selected entry that stopped the run, with a structured code such as identity-changed.</summary>
    public CleanupOffendingEntry? OffendingEntry { get; init; }

    /// <summary>Selected files never attempted because the run stopped first. Null in older records.</summary>
    public int? UnattemptedCount { get; init; }

    /// <summary>
    /// Set when the final free-space measurement failed. FreeAfterBytes and the measured change are then
    /// unknown (null); confirmed removals are unaffected. It never authorizes another attempt.
    /// </summary>
    public string? MeasurementWarning { get; init; }

    /// <summary>The last reading taken during the run, for diagnostics only; never a final measurement.</summary>
    public long? LastObservedFreeBytes { get; init; }
}

/// <summary>The reviewed entry at which a manual run stopped, and why.</summary>
public sealed record CleanupOffendingEntry(string? Id, string? Path, string? RuleId, string? Code, string? Message);

/// <summary>The current revisions of the engine settings the plan depends on.</summary>
public sealed record CleanupRevisions(string SettingsRevision, string PrioritiesRevision);

public static partial class CleanupPlanSerializer
{
    public const int MaxPlanBytes = 64 * 1024 * 1024;
    public const int MaxEntries = 50_000;

    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static byte[] Serialize(CleanupPlan plan) => JsonSerializer.SerializeToUtf8Bytes(plan, Options);

    public static byte[] Serialize(CleanupRequest request) => JsonSerializer.SerializeToUtf8Bytes(request, Options);

    public static CleanupPlan Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxPlanBytes)
            throw new InvalidDataException("The cleanup preview is too large to review.");
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            bytes = bytes[3..];
        CleanupPlan? plan;
        try
        {
            plan = JsonSerializer.Deserialize<CleanupPlan>(bytes, Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The cleanup preview is malformed or truncated.", ex);
        }
        if (plan is null)
            throw new InvalidDataException("The cleanup preview is empty.");
        CleanupPlanValidator.ValidatePlan(plan);
        return plan;
    }

    public static CleanupRequest ParseRequest(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<CleanupRequest>(bytes, Options)
                ?? throw new InvalidDataException("The cleanup request is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The cleanup request is malformed.", ex);
        }
    }

    [GeneratedRegex(@"\A[0-9a-f]{40}\z")] internal static partial Regex Identity();
    [GeneratedRegex(@"\A[0-9a-f]{64}\z")] internal static partial Regex Sha256();
    [GeneratedRegex(@"\A[0-9a-f]{32}\z")] internal static partial Regex PlanId();
    [GeneratedRegex(@"\A[A-Za-z]:\\[^\x00-\x1f:*?""<>|/]+\z")] internal static partial Regex AbsolutePath();
}
