using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

/// <summary>How a stored schedule value was found: never saved, valid, or invalid (paused until saved again).</summary>
public enum StoredScheduleState { Missing, Valid, Invalid, Unreadable }

/// <summary>A stored schedule as read, with why it is off when it is not a valid saved value.</summary>
public sealed record StoredSchedule(DiskJanitorSchedule Schedule, StoredScheduleState State, string? Problem)
{
    /// <summary>True when automatic checks are paused because the value is invalid or unreadable.</summary>
    public bool IsPaused => State is StoredScheduleState.Invalid or StoredScheduleState.Unreadable;
}

public sealed record DiskJanitorSchedule(bool Enabled, int Minutes)
{
    public const int MinimumMinutes = 1;
    public const int MaximumMinutes = 1440;

    /// <summary>
    /// Used when no valid value is saved: off, with a 30-minute suggested interval. A missing value never
    /// grants permission, for System and Data as for enrolled drives; only Save schedule turns checks on.
    /// </summary>
    public static DiskJanitorSchedule Default { get; } = new(false, 30);

    /// <summary>
    /// Reads a stored value the same way the launcher and dispatcher do. Missing means off; a wrong type,
    /// an empty or out-of-range value, or a read failure means paused. Nothing here ever enables checks.
    /// </summary>
    public static StoredSchedule ReadStored(Func<object?> read)
    {
        object? value;
        try { value = read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(Default, StoredScheduleState.Unreadable, "The saved schedule could not be read.");
        }
        if (value is null)
            return new(Default, StoredScheduleState.Missing, null);
        if (value is not string text)
            return new(Default, StoredScheduleState.Invalid, "The saved schedule has the wrong type.");
        try { return new(Parse(text), StoredScheduleState.Valid, null); }
        catch (ArgumentException ex) { return new(Default, StoredScheduleState.Invalid, ex.Message); }
    }

    public static DiskJanitorSchedule Parse(string value)
    {
        var match = Regex.Match(value, @"\A([01]):([1-9][0-9]{0,3})\z");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
            || minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        return new(match.Groups[1].Value == "1", minutes);
    }

    /// <summary>
    /// Earliest time the scheduled dispatcher (DiskJanitorSchedule.ps1, Test-DiskJanitorDue)
    /// will consider this drive due, or null when automatic checks are off. A check is due
    /// once a full interval (less 5 seconds) has passed since the last check, at least one
    /// interval has passed since sign-in, and a sign-in-aligned interval boundary has passed
    /// since the last check made during this sign-in. The task polls every minute, so the
    /// check itself starts at the first poll at or after the returned time. A result that
    /// is already in the past means the check is due now.
    /// </summary>
    public DateTime? NextCheckUtc(DateTime signInUtc, DateTime? lastCheckUtc)
    {
        if (!Enabled)
            return null;
        if (Minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        if (!DiskJanitorCheckState.TryNormalizeUtc(signInUtc, out var validSignIn))
            return null;

        TimeSpan interval = TimeSpan.FromMinutes(Minutes);
        if (!DiskJanitorCheckState.TryAddSpanUtc(validSignIn, interval, out DateTime next))
            return null; // first sign-in slot overflows representable DateTime
        if (lastCheckUtc is { } last)
        {
            if (!DiskJanitorCheckState.TryNormalizeUtc(last, out var validLast))
                return null;
            if (!DiskJanitorCheckState.TryAddSpanUtc(validLast, interval - TimeSpan.FromSeconds(5), out DateTime afterInterval))
                return null; // regular deadline overflows representable DateTime
            if (afterInterval > next) next = afterInterval;
            if (validLast >= validSignIn)
            {
                // The next sign-in-aligned boundary strictly after the last check, using exact overflow-checked ticks.
                long intervalTicks = Minutes * TimeSpan.TicksPerMinute;
                long elapsedTicks = validLast.Ticks - validSignIn.Ticks;
                long slot = (elapsedTicks / intervalTicks) + 1;
                if (slot > (DateTime.MaxValue.Ticks - validSignIn.Ticks) / intervalTicks)
                    return null;
                DateTime boundary = new(validSignIn.Ticks + slot * intervalTicks, DateTimeKind.Utc);
                if (boundary > next) next = boundary;
            }
        }
        return next;
    }

    /// <summary>
    /// Whether a poll at <paramref name="nowUtc"/> runs this drive. Mirrors Test-DiskJanitorDue in
    /// DiskJanitorSchedule.ps1: a full interval (less 5 seconds) since the last check, at least one
    /// interval since sign-in, and a sign-in-aligned boundary passed since the last check. One poll
    /// runs a drive at most once, so sleep, resume and clock jumps never cause a catch-up storm.
    /// </summary>
    public bool IsDue(DateTime signInUtc, DateTime nowUtc, DateTime? lastCheckUtc)
    {
        if (!Enabled)
            return false;
        if (!DiskJanitorCheckState.TryNormalizeUtc(signInUtc, out var validSignIn) ||
            !DiskJanitorCheckState.TryNormalizeUtc(nowUtc, out var validNow))
            return false;
        long intervalTicks = Minutes * TimeSpan.TicksPerMinute;
        if (validSignIn.Ticks > DateTime.MaxValue.Ticks - intervalTicks)
            return false;
        if (lastCheckUtc is { } last)
        {
            if (!DiskJanitorCheckState.TryNormalizeUtc(last, out var validLast))
                return false;
            long minTicks = (Minutes * 60L - 5L) * TimeSpan.TicksPerSecond;
            if (validNow.Ticks - validLast.Ticks < minTicks)
                return false;
        }
        long elapsedTicks = validNow.Ticks - validSignIn.Ticks;
        if (elapsedTicks < intervalTicks)
            return false;
        if (lastCheckUtc is not { } previous || !DiskJanitorCheckState.TryNormalizeUtc(previous, out var validPrevious) || validPrevious.Ticks < validSignIn.Ticks)
            return true;
        long slot = elapsedTicks / intervalTicks;
        long boundaryTicks = validSignIn.Ticks + slot * intervalTicks;
        return validPrevious.Ticks < boundaryTicks;
    }

    public string Serialize()
    {
        if (Minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        return FormattableString.Invariant($"{(Enabled ? 1 : 0)}:{Minutes}");
    }
}

/// <summary>Durable record of the latest scheduled attempt for a drive, bound to its drive, generation and sign-in session.</summary>
public sealed record DiskJanitorAttemptRecord(
    string Id,
    string Reason,
    DateTime StartedUtc,
    DateTime? CompletedUtc,
    string Generation,
    DateTime SessionUtc,
    string State,
    int RetryOrdinal,
    string? Outcome,
    string? ReasonText,
    bool RetryEligible,
    string? Drive = null);

/// <summary>A bounded retry bound to its drive, issuing completed attempt, schedule generation and Windows sign-in session.</summary>
public sealed record DiskJanitorRetryRecord(
    DateTime DueUtc,
    int Ordinal,
    string IssuingAttemptId,
    string Generation,
    DateTime SessionUtc,
    string? Drive = null);

/// <summary>
/// Authoritative per-drive schedule and dispatch state, matching DiskJanitorSchedule.ps1's version-2
/// <c>&lt;Drive&gt;ScheduleState</c> JSON record. Legacy installations without a state record retain their
/// regular timing anchor and outcome history, while unbound legacy retry values are rejected.
/// </summary>
public sealed record DiskJanitorCheckState(
    DateTime? AnchorUtc,
    DateTime? LastAttemptUtc,
    DateTime? LastSuccessUtc,
    string? LastOutcome,
    DateTime? NextRetryUtc,
    string? ScheduleGeneration = null,
    DiskJanitorAttemptRecord? Attempt = null,
    DiskJanitorRetryRecord? Retry = null,
    bool HasStateRecord = false,
    bool ScheduleBound = false,
    bool StateRecordInvalid = false,
    string? StateRecordProblem = null,
    bool? StateEnabled = null,
    int? StateMinutes = null,
    DateTime? LastOutcomeAttemptUtc = null,
    string? DriveKey = null,
    string? StateDrive = null)
{
    public const int CurrentStateVersion = 2;
    public const int MaxRetryCount = 2;
    private static readonly int[] RetryDelayMinutes = [5, 15];
    private static readonly HashSet<string> AllowedRetryProperties = new(StringComparer.Ordinal)
    {
        "dueFileTimeUtc", "ordinal", "issuingAttemptId", "generation", "sessionFileTimeUtc", "drive"
    };
    private const long MaxFileTimeUtc = 2650467743999999999L;

    public static DiskJanitorCheckState Empty { get; } = new(null, null, null, null, null);

    public static bool IsValidDriveKey(string? drive) =>
        drive is "System" or "Data" || (drive is not null && Regex.IsMatch(drive, @"\AVolume[0-9a-f]{16}\z"));

    public static string StateValueName(string drive) => drive + "ScheduleState";

    /// <summary>Value names the dispatcher writes for a drive.</summary>
    public static IReadOnlyList<string> ValueNames(string drive) =>
        [drive + "ScheduleState", drive + "LastAutomaticCheck", drive + "LastAttempt", drive + "LastAttemptId",
         drive + "LastSuccessfulCheck", drive + "LastOutcome", drive + "NextRetry", drive + "RetryCount"];

    /// <summary>Legacy retry compatibility values cleared on save, disable or claim.</summary>
    public static IReadOnlyList<string> RetryValueNames(string drive) => [drive + "NextRetry", drive + "RetryCount"];

    /// <summary>Constructs a check state carrying a valid retry bound to the given drive, schedule, generation and sign-in.</summary>
    public static DiskJanitorCheckState WithBoundRetry(
        DiskJanitorSchedule schedule,
        DateTime signInUtc,
        DateTime attemptUtc,
        DateTime retryDueUtc,
        string outcome = "Failed: transient",
        DateTime? anchorUtc = null,
        string? generation = null,
        int ordinal = 1,
        bool scheduleBound = true,
        string drive = "System")
    {
        string gen = string.IsNullOrWhiteSpace(generation) ? $"legacy:{drive}:{schedule.Serialize()}" : generation;
        string attemptId = Guid.NewGuid().ToString("N");
        var attempt = new DiskJanitorAttemptRecord(attemptId, ordinal == 1 ? "Regular" : "Retry", attemptUtc, attemptUtc,
            gen, signInUtc, "Completed", ordinal - 1, "Failed", outcome, true, drive);
        var retry = new DiskJanitorRetryRecord(retryDueUtc, ordinal, attemptId, gen, signInUtc, drive);
        return new(anchorUtc, attemptUtc, null, outcome, retryDueUtc, gen, attempt, retry,
            HasStateRecord: true, ScheduleBound: scheduleBound, StateRecordInvalid: false, StateRecordProblem: null,
            StateEnabled: schedule.Enabled, StateMinutes: schedule.Minutes,
            LastOutcomeAttemptUtc: attemptUtc, DriveKey: drive, StateDrive: drive);
    }

    public static DiskJanitorCheckState Read(string drive, Func<string, object?> read)
    {
        object? rawState;
        try { rawState = read(StateValueName(drive)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = "The saved schedule state could not be read.", DriveKey = drive };
        }

        if (rawState is not null)
        {
            if (rawState is not string json)
                return Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = "The saved schedule state has the wrong type.", DriveKey = drive };
            var parsed = ParseStateJson(json) with { DriveKey = drive };
            if (!parsed.StateRecordInvalid && parsed.StateDrive is { } stateDrive && !string.Equals(stateDrive, drive, StringComparison.Ordinal))
            {
                if (parsed.ScheduleBound)
                    return parsed; // ReadDrive pauses bound records copied from another drive.
                // Foreign unbound record (e.g. copied from another drive): fall back to this drive's own legacy values.
                return ReadLegacyValues(drive, read);
            }
            if (!parsed.StateRecordInvalid && !parsed.ScheduleBound)
            {
                // Preserve a newer legacy anchor only for unbound legacy records.
                DateTime? legacyAnchor = SafeFileTime(read, drive + "LastAutomaticCheck");
                if (legacyAnchor is { } la && (parsed.AnchorUtc is not { } existing || la > existing))
                    parsed = parsed with { AnchorUtc = la };
            }
            return parsed;
        }

        // Legacy installation without <Drive>ScheduleState: keep timing anchor and history, reject unbound retries.
        return ReadLegacyValues(drive, read);
    }

    private static DiskJanitorCheckState ReadLegacyValues(string drive, Func<string, object?> read)
    {
        DateTime? lastAttempt = SafeFileTime(read, drive + "LastAttempt");
        return new(
            SafeFileTime(read, drive + "LastAutomaticCheck"),
            lastAttempt,
            SafeFileTime(read, drive + "LastSuccessfulCheck"),
            SafeString(read, drive + "LastOutcome"),
            NextRetryUtc: null,
            LastOutcomeAttemptUtc: lastAttempt,
            DriveKey: drive);
    }

    private static readonly JsonDocumentOptions StrictJsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32
    };

    private static bool HasDuplicateProperty(JsonElement obj)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!seen.Add(prop.Name))
                return true;
        }
        return false;
    }

    // Validate unknown fields too. The Windows PowerShell reader decodes strings
    // eagerly and rejects JSON numbers outside the finite double range.
    private static void ValidateJsonValues(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    ValidateJsonValues(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    ValidateJsonValues(item);
                break;
            case JsonValueKind.Number:
                if (!element.TryGetDouble(out double number) || !double.IsFinite(number))
                    throw new JsonException("Schedule number out of range.");
                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }
    }

    internal static DiskJanitorCheckState ParseStateJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = "The saved schedule state is empty." };
        try
        {
            using var doc = JsonDocument.Parse(json, StrictJsonOptions);
            var root = doc.RootElement;
            try { ValidateJsonValues(root); }
            catch (InvalidOperationException) { return InvalidState("The saved schedule state contains invalid Unicode."); }
            if (root.ValueKind != JsonValueKind.Object)
                return InvalidState("The saved schedule state is malformed.");
            if (HasDuplicateProperty(root))
                return InvalidState("The saved schedule state contains duplicate properties.");
            if (!TryGetStrictInt(root, "version", 1, 100, out int version) || version != CurrentStateVersion)
                return InvalidState("The saved schedule state version is unsupported.");
            string? stateDrive = null;
            if (root.TryGetProperty("drive", out var driveElem) && driveElem.ValueKind != JsonValueKind.Null)
            {
                if (driveElem.ValueKind != JsonValueKind.String || !IsValidDriveKey(driveElem.GetString()))
                    return InvalidState("The saved schedule drive key is invalid.");
                stateDrive = driveElem.GetString();
            }
            if (!TryGetBool(root, "scheduleBound", out bool scheduleBound))
                return InvalidState("The saved schedule state binding flag is invalid.");
            if (!TryGetBool(root, "enabled", out bool enabled))
                return InvalidState("The saved schedule state enabled flag is invalid.");
            if (!TryGetStrictInt(root, "minutes", DiskJanitorSchedule.MinimumMinutes, DiskJanitorSchedule.MaximumMinutes, out int minutes))
                return InvalidState("The saved schedule state interval is out of range.");
            if (!TryGetNonEmptyString(root, "generation", out string? generation) || generation is null)
                return InvalidState("The saved schedule generation is missing.");
            if (!TryGetNullableFileTime(root, "anchorFileTimeUtc", out DateTime? anchorUtc))
                return InvalidState("The saved schedule timing anchor is invalid.");
            if (!TryGetNullableFileTime(root, "lastSuccessFileTimeUtc", out DateTime? lastSuccessUtc))
                return InvalidState("The saved last-success timestamp is invalid.");
            if (!TryGetNullableString(root, "lastOutcome", out string? lastOutcome))
                return InvalidState("The saved last outcome is invalid.");
            if (!TryGetNullableFileTime(root, "lastOutcomeAttemptFileTimeUtc", out DateTime? lastOutcomeAttemptUtc))
                return InvalidState("The saved last outcome timestamp is invalid.");

            DiskJanitorAttemptRecord? attempt = null;
            if (root.TryGetProperty("attempt", out var attemptElem) && attemptElem.ValueKind != JsonValueKind.Null)
            {
                if (attemptElem.ValueKind != JsonValueKind.Object)
                    return InvalidState("The saved attempt record is malformed.");
                if (HasDuplicateProperty(attemptElem))
                    return InvalidState("The saved attempt record contains duplicate properties.");
                string? aDrive = null;
                if (attemptElem.TryGetProperty("drive", out var aDriveElem) && aDriveElem.ValueKind != JsonValueKind.Null)
                {
                    if (aDriveElem.ValueKind != JsonValueKind.String || !IsValidDriveKey(aDriveElem.GetString()))
                        return InvalidState("The saved attempt drive key is invalid.");
                    aDrive = aDriveElem.GetString();
                }
                if (!TryGetNonEmptyString(attemptElem, "id", out string? aId) || aId is null ||
                    !TryGetNonEmptyString(attemptElem, "reason", out string? aReason) || (aReason != "Regular" && aReason != "Retry") ||
                    !TryGetFileTime(attemptElem, "startedFileTimeUtc", out DateTime aStart) ||
                    !TryGetNullableFileTime(attemptElem, "completedFileTimeUtc", out DateTime? aComp) ||
                    !TryGetNonEmptyString(attemptElem, "generation", out string? aGen) || aGen is null ||
                    !TryGetFileTime(attemptElem, "sessionFileTimeUtc", out DateTime aSession) ||
                    !TryGetNonEmptyString(attemptElem, "state", out string? aState) || (aState is not ("InProgress" or "Completed" or "Interrupted")) ||
                    !TryGetStrictInt(attemptElem, "retryOrdinal", 0, MaxRetryCount, out int aOrd) ||
                    !TryGetNullableString(attemptElem, "outcome", out string? aOutcome) ||
                    !TryGetNullableString(attemptElem, "reasonText", out string? aReasonText) ||
                    !TryGetBool(attemptElem, "retryEligible", out bool aRetryEligible))
                {
                    return InvalidState("The saved attempt record is malformed.");
                }
                attempt = new(aId, aReason, aStart, aComp, aGen, aSession, aState, aOrd, aOutcome, aReasonText, aRetryEligible, aDrive);
            }

            DiskJanitorRetryRecord? retry = null;
            if (root.TryGetProperty("retry", out var retryElem) && retryElem.ValueKind == JsonValueKind.Object && !HasDuplicateProperty(retryElem))
            {
                bool keysValid = true;
                foreach (var prop in retryElem.EnumerateObject())
                {
                    if (!AllowedRetryProperties.Contains(prop.Name))
                    {
                        keysValid = false;
                        break;
                    }
                }
                if (keysValid &&
                    TryGetFileTime(retryElem, "dueFileTimeUtc", out DateTime rDue) &&
                    TryGetStrictInt(retryElem, "ordinal", 1, MaxRetryCount, out int rOrd) &&
                    TryGetNonEmptyString(retryElem, "issuingAttemptId", out string? rIssuing) && rIssuing is not null &&
                    TryGetNonEmptyString(retryElem, "generation", out string? rGen) && rGen is not null &&
                    TryGetFileTime(retryElem, "sessionFileTimeUtc", out DateTime rSession) &&
                    TryGetNonEmptyString(retryElem, "drive", out string? rDrive) && IsValidDriveKey(rDrive))
                {
                    retry = new(rDue, rOrd, rIssuing, rGen, rSession, rDrive);
                }
                // Malformed, ambiguous or unattributed retry entries are rejected while preserving regular settings and history.
            }

            DateTime? resolvedOutcomeAttemptUtc = lastOutcomeAttemptUtc ??
                (attempt is { State: not "InProgress" } terminal ? terminal.StartedUtc : null);
            return new(
                AnchorUtc: anchorUtc,
                LastAttemptUtc: attempt?.StartedUtc ?? resolvedOutcomeAttemptUtc,
                LastSuccessUtc: lastSuccessUtc,
                LastOutcome: lastOutcome,
                NextRetryUtc: retry?.DueUtc,
                ScheduleGeneration: generation,
                Attempt: attempt,
                Retry: retry,
                HasStateRecord: true,
                ScheduleBound: scheduleBound,
                StateRecordInvalid: false,
                StateRecordProblem: null,
                StateEnabled: enabled,
                StateMinutes: minutes,
                LastOutcomeAttemptUtc: resolvedOutcomeAttemptUtc,
                DriveKey: stateDrive,
                StateDrive: stateDrive);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return InvalidState("The saved schedule state is malformed.");
        }
    }

    internal string SerializeStateJson(bool scheduleBound, DiskJanitorSchedule schedule, string generation, string? drive = null)
    {
        string? effectiveDrive = drive ?? DriveKey ?? StateDrive;
        var payload = new Dictionary<string, object?>
        {
            ["version"] = CurrentStateVersion,
            ["drive"] = effectiveDrive,
            ["scheduleBound"] = scheduleBound,
            ["enabled"] = schedule.Enabled,
            ["minutes"] = schedule.Minutes,
            ["generation"] = generation,
            ["anchorFileTimeUtc"] = AnchorUtc?.ToFileTimeUtc(),
            ["lastSuccessFileTimeUtc"] = LastSuccessUtc?.ToFileTimeUtc(),
            ["lastOutcome"] = LastOutcome,
            ["lastOutcomeAttemptFileTimeUtc"] = LastOutcomeAttemptUtc?.ToFileTimeUtc(),
            ["attempt"] = Attempt is { } a ? new Dictionary<string, object?>
            {
                ["id"] = a.Id,
                ["drive"] = a.Drive,
                ["reason"] = a.Reason,
                ["startedFileTimeUtc"] = a.StartedUtc.ToFileTimeUtc(),
                ["completedFileTimeUtc"] = a.CompletedUtc?.ToFileTimeUtc(),
                ["generation"] = a.Generation,
                ["sessionFileTimeUtc"] = a.SessionUtc.ToFileTimeUtc(),
                ["state"] = a.State,
                ["retryOrdinal"] = a.RetryOrdinal,
                ["outcome"] = a.Outcome,
                ["reasonText"] = a.ReasonText,
                ["retryEligible"] = a.RetryEligible
            } : null,
            ["retry"] = Retry is { } r ? new Dictionary<string, object?>
            {
                ["dueFileTimeUtc"] = r.DueUtc.ToFileTimeUtc(),
                ["ordinal"] = r.Ordinal,
                ["issuingAttemptId"] = r.IssuingAttemptId,
                ["generation"] = r.Generation,
                ["sessionFileTimeUtc"] = r.SessionUtc.ToFileTimeUtc(),
                ["drive"] = r.Drive
            } : null
        };
        return JsonSerializer.Serialize(payload);
    }

    private static DiskJanitorCheckState InvalidState(string problem) =>
        Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = problem };

    internal static bool TryAddSpanUtc(DateTime utc, TimeSpan span, out DateTime result)
    {
        result = default;
        if (!TryNormalizeUtc(utc, out var validUtc))
            return false;
        long delta = span.Ticks;
        if (delta > 0 && validUtc.Ticks > DateTime.MaxValue.Ticks - delta)
            return false;
        if (delta < 0 && validUtc.Ticks < DateTime.MinValue.Ticks - delta)
            return false;
        return TryNormalizeUtc(new DateTime(validUtc.Ticks + delta, DateTimeKind.Utc), out result);
    }

    internal static bool TryAddMinutesUtc(DateTime utc, int minutes, out DateTime result) =>
        TryAddSpanUtc(utc, TimeSpan.FromMinutes(minutes), out result);

    internal static bool TryNormalizeUtc(DateTime value, out DateTime utc)
    {
        utc = default;
        try
        {
            var candidate = value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
            long ft = candidate.ToFileTimeUtc();
            if (ft > 0 && ft <= MaxFileTimeUtc)
            {
                utc = candidate;
                return true;
            }
        }
        catch (ArgumentOutOfRangeException) { }
        return false;
    }

    private static DateTime? SafeFileTime(Func<string, object?> read, string name)
    {
        try { return FileTime(read(name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private static string? SafeString(Func<string, object?> read, string name)
    {
        try { return read(name) as string; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private static DateTime? FileTime(object? value) =>
        value is long time && time > 0 && time <= MaxFileTimeUtc ? DateTime.FromFileTimeUtc(time) : null;

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = prop.GetBoolean();
        return true;
    }

    private static bool TryGetStrictInt(JsonElement obj, string name, int min, int max, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out long raw))
            return false;
        if (raw < min || raw > max)
            return false;
        value = (int)raw;
        return true;
    }

    private static bool TryGetFileTime(JsonElement obj, string name, out DateTime utc)
    {
        utc = default;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out long ft))
            return false;
        if (ft <= 0 || ft > MaxFileTimeUtc)
            return false;
        utc = DateTime.FromFileTimeUtc(ft);
        return true;
    }

    private static bool TryGetNullableFileTime(JsonElement obj, string name, out DateTime? utc)
    {
        utc = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out long ft) || ft <= 0 || ft > MaxFileTimeUtc)
            return false;
        utc = DateTime.FromFileTimeUtc(ft);
        return true;
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return false;
        string? text = prop.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return false;
        value = text;
        return true;
    }

    private static bool TryGetNullableString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.String)
            return false;
        value = prop.GetString();
        return true;
    }

    /// <summary>The later of the anchor and the last attempt, for backward compatibility when no schedule generation is supplied.</summary>
    public DateTime? TimingAnchorUtc => LastAttemptUtc is { } attempt && (AnchorUtc is not { } anchor || attempt > anchor) ? attempt : AnchorUtc;

    /// <summary>The active schedule generation for this drive: explicit generation when scheduleBound, else derived legacy generation.</summary>
    public string EffectiveGeneration(DiskJanitorSchedule schedule)
    {
        if (HasStateRecord && !StateRecordInvalid && ScheduleBound && !string.IsNullOrWhiteSpace(ScheduleGeneration))
            return ScheduleGeneration!;
        string drive = DriveKey ?? StateDrive ?? "System";
        return $"legacy:{drive}:{schedule.Serialize()}";
    }

    /// <summary>
    /// True when <see cref="Attempt"/> belongs to the active schedule for timing anchor and display.
    /// Also recognizes upgraded pre-R2 (ace0bc7) unbound legacy records whose generation omitted the
    /// drive key (<c>legacy:&lt;0|1&gt;:&lt;minutes&gt;</c>), for timing evidence only (never retry authorization).
    /// </summary>
    internal bool AttemptMatchesTiming(DiskJanitorSchedule schedule)
    {
        if (Attempt is not { } attempt)
            return false;
        string? targetDrive = DriveKey ?? StateDrive;
        if (attempt.Drive is not null && targetDrive is not null && !string.Equals(attempt.Drive, targetDrive, StringComparison.Ordinal))
            return false;
        if (string.Equals(attempt.Generation, EffectiveGeneration(schedule), StringComparison.Ordinal))
            return true;
        if (!ScheduleBound && StateDrive is null && attempt.Drive is null &&
            string.Equals(attempt.Generation, $"legacy:{schedule.Serialize()}", StringComparison.Ordinal))
            return true;
        return false;
    }

    /// <summary>Timing anchor for <paramref name="schedule"/>, matching Get-DiskJanitorTimingAnchor in DiskJanitorSchedule.ps1.</summary>
    public DateTime? TimingAnchorFor(DiskJanitorSchedule schedule)
    {
        if (HasStateRecord && !StateRecordInvalid)
        {
            DateTime? anchor = AnchorUtc;
            if (Attempt is { } attempt && AttemptMatchesTiming(schedule))
            {
                if (anchor is null || attempt.StartedUtc > anchor)
                    anchor = attempt.StartedUtc;
            }
            return anchor;
        }
        return TimingAnchorUtc;
    }

    /// <summary>
    /// Returns the pending retry only if it belongs to the target drive, the active enabled schedule generation,
    /// the exact current Windows sign-in session, and a completed retry-eligible Failed issuing attempt with
    /// coherent timestamps, matching reason/ordinal, and the exact expected retry deadline.
    /// </summary>
    public DiskJanitorRetryRecord? ValidRetryFor(DiskJanitorSchedule schedule, DateTime? signInUtc)
    {
        if (!schedule.Enabled || StateRecordInvalid || signInUtc is not { } rawSignIn || !TryNormalizeUtc(rawSignIn, out var validSignIn))
            return null;
        string? targetDrive = DriveKey ?? StateDrive;
        if (!IsValidDriveKey(targetDrive))
            return null;
        if (StateDrive is not null && !string.Equals(StateDrive, targetDrive, StringComparison.Ordinal))
            return null;
        if (Retry is not { } retry || Attempt is not { } attempt)
            return null;
        // For legacy schedules Read merges LastAutomaticCheck into AnchorUtc.
        // An older app can reset that clock without rotating the generation.
        if (!ScheduleBound && AnchorUtc > attempt.StartedUtc)
            return null;
        if (!string.Equals(retry.Drive, targetDrive, StringComparison.Ordinal) ||
            !string.Equals(attempt.Drive, targetDrive, StringComparison.Ordinal))
            return null;
        string expectedGen = EffectiveGeneration(schedule);
        long signInFt = validSignIn.ToFileTimeUtc();
        if (!string.Equals(retry.Generation, expectedGen, StringComparison.Ordinal))
            return null;
        if (retry.SessionUtc.ToFileTimeUtc() != signInFt)
            return null;
        if (!string.Equals(attempt.State, "Completed", StringComparison.Ordinal) || !attempt.RetryEligible)
            return null;
        if (!string.Equals(attempt.Outcome, "Failed", StringComparison.Ordinal))
            return null;
        if (attempt.CompletedUtc is not { } completedUtc || completedUtc < attempt.StartedUtc)
            return null;
        if (attempt.StartedUtc < attempt.SessionUtc)
            return null;
        if (!string.Equals(attempt.Id, retry.IssuingAttemptId, StringComparison.Ordinal))
            return null;
        if (!string.Equals(attempt.Generation, retry.Generation, StringComparison.Ordinal))
            return null;
        if (attempt.SessionUtc.ToFileTimeUtc() != retry.SessionUtc.ToFileTimeUtc())
            return null;
        if (attempt.RetryOrdinal == 0 && !string.Equals(attempt.Reason, "Regular", StringComparison.Ordinal))
            return null;
        if (attempt.RetryOrdinal > 0 && !string.Equals(attempt.Reason, "Retry", StringComparison.Ordinal))
            return null;
        if (retry.Ordinal != attempt.RetryOrdinal + 1 || retry.Ordinal is < 1 or > MaxRetryCount)
            return null;
        if (!TryAddMinutesUtc(attempt.StartedUtc, RetryDelayMinutes[retry.Ordinal - 1], out DateTime expectedDueUtc))
            return null;
        if (retry.DueUtc.ToFileTimeUtc() != expectedDueUtc.ToFileTimeUtc())
            return null;
        return retry;
    }

    /// <summary>The earlier of the regular next check and a valid session/generation-bound retry; null when off, paused or sign-in unavailable.</summary>
    public DateTime? NextCheckUtc(DiskJanitorSchedule schedule, DateTime signInUtc) => NextCheckUtc(schedule, (DateTime?)signInUtc);

    public DateTime? NextCheckUtc(DiskJanitorSchedule schedule, DateTime? signInUtc)
    {
        if (StateRecordInvalid || signInUtc is not { } rawSignIn || !TryNormalizeUtc(rawSignIn, out var validSignIn))
            return null;
        if (schedule.NextCheckUtc(validSignIn, TimingAnchorFor(schedule)) is not { } regular)
            return null;
        return ValidRetryFor(schedule, validSignIn) is { } retry && retry.DueUtc < regular ? retry.DueUtc : regular;
    }

    /// <summary>A retry can advance a representable regular deadline. Unavailable timing never grants permission.</summary>
    public bool IsDue(DiskJanitorSchedule schedule, DateTime signInUtc, DateTime nowUtc) => IsDue(schedule, (DateTime?)signInUtc, nowUtc);

    public bool IsDue(DiskJanitorSchedule schedule, DateTime? signInUtc, DateTime nowUtc)
    {
        return TryNormalizeUtc(nowUtc, out var validNow) &&
            NextCheckUtc(schedule, signInUtc) is { } next && validNow >= next;
    }

    /// <summary>The recorded outcome name, such as NoAction, Cleaned, Deferred, Partial, Failed, Interrupted or Unknown.</summary>
    public string? OutcomeName => LastOutcome is { Length: > 0 } text ? text.Split(':', 2)[0].Trim() : null;
}

/// <summary>The validated schedule, authoritative state record and effective generation read together for one drive.</summary>
public sealed record StoredDriveSchedule(StoredSchedule Schedule, DiskJanitorCheckState State, string? Generation);

/// <summary>Result of saving a drive schedule with a fresh generation.</summary>
public sealed record SavedDriveSchedule(DiskJanitorSchedule Schedule, string Generation, DateTime? AnchorUtc);

/// <summary>
/// Shared read/write protocol for per-drive schedules and coherent version-2 <c>&lt;Drive&gt;ScheduleState</c> records,
/// matching <c>DiskJanitorSchedule.ps1</c>. Rejects inconsistent Schedule vs ScheduleState reads and uses
/// fail-closed write ordering. Callers must hold the short cross-process settings lock during Save.
/// </summary>
public static class DiskJanitorScheduleStore
{
    public static StoredDriveSchedule ReadDrive(string drive, Func<string, object?> read)
    {
        var stored = DiskJanitorSchedule.ReadStored(() => read(drive + "Schedule"));
        var state = DiskJanitorCheckState.Read(drive, read);

        if (state.StateRecordInvalid)
            return new(new(DiskJanitorSchedule.Default, StoredScheduleState.Invalid, state.StateRecordProblem ?? "The saved schedule state is invalid."), state, null);

        if (state.HasStateRecord && state.ScheduleBound)
        {
            if (state.StateDrive is { } stateDrive && !string.Equals(stateDrive, drive, StringComparison.Ordinal))
                return new(new(DiskJanitorSchedule.Default, StoredScheduleState.Invalid, "The saved schedule state belongs to another drive."), state, null);
            if (stored.State == StoredScheduleState.Missing)
                return new(new(DiskJanitorSchedule.Default, StoredScheduleState.Invalid, "The saved schedule is missing while its state record exists."), state, null);
            if (stored.State == StoredScheduleState.Valid &&
                (state.StateEnabled != stored.Schedule.Enabled || state.StateMinutes != stored.Schedule.Minutes))
                return new(new(DiskJanitorSchedule.Default, StoredScheduleState.Invalid, "The saved schedule does not match its state record."), state, null);
        }

        string? generation = stored.State == StoredScheduleState.Valid ? state.EffectiveGeneration(stored.Schedule) : null;
        return new(stored, state, generation);
    }

    public static SavedDriveSchedule Save(
        string drive,
        DiskJanitorSchedule draft,
        DateTime nowUtc,
        Func<string, object?> read,
        Action<string, object, string> writeValue,
        Action<string> deleteValue,
        string? expectedGeneration = null)
    {
        if (!DiskJanitorCheckState.IsValidDriveKey(drive))
            throw new ArgumentException("Invalid DiskJanitor drive key.", nameof(drive));
        string serialized = draft.Serialize();
        if (!DiskJanitorCheckState.TryNormalizeUtc(nowUtc, out var validNow))
            throw new ArgumentException("A valid UTC timestamp is required.", nameof(nowUtc));

        var current = ReadDrive(drive, read);
        if (!string.IsNullOrEmpty(expectedGeneration) && !string.Equals(current.Generation, expectedGeneration, StringComparison.Ordinal))
            throw new InvalidOperationException("The saved schedule changed concurrently. The latest settings are shown.");

        var existing = current.State;
        bool foreignState = existing.HasStateRecord && !existing.StateRecordInvalid &&
            existing.StateDrive is { } sd && !string.Equals(sd, drive, StringComparison.Ordinal);
        if (foreignState)
            existing = DiskJanitorCheckState.Empty with { DriveKey = drive };

        DateTime? anchorUtc = draft.Enabled ? validNow : existing.AnchorUtc;
        DateTime? lastOutcomeAttemptUtc = existing.LastOutcomeAttemptUtc ??
            (existing.Attempt is { State: not "InProgress" } terminal ? terminal.StartedUtc : null);
        if (lastOutcomeAttemptUtc is null && !existing.HasStateRecord)
            lastOutcomeAttemptUtc = existing.LastAttemptUtc;

        string newGeneration = Guid.NewGuid().ToString("N");
        var nextState = new DiskJanitorCheckState(
            AnchorUtc: anchorUtc,
            LastAttemptUtc: existing.Attempt?.StartedUtc ?? lastOutcomeAttemptUtc,
            LastSuccessUtc: existing.LastSuccessUtc,
            LastOutcome: existing.LastOutcome,
            NextRetryUtc: null,
            ScheduleGeneration: newGeneration,
            Attempt: existing.StateRecordInvalid ? null : existing.Attempt,
            Retry: null,
            HasStateRecord: true,
            ScheduleBound: true,
            StateRecordInvalid: false,
            StateRecordProblem: null,
            StateEnabled: draft.Enabled,
            StateMinutes: draft.Minutes,
            LastOutcomeAttemptUtc: lastOutcomeAttemptUtc,
            DriveKey: drive,
            StateDrive: drive);
        string json = nextState.SerializeStateJson(scheduleBound: true, draft, newGeneration, drive);

        if (draft.Enabled)
        {
            // Fail-closed order for enabling: state record first, mirror anchor/clear retry, Schedule last.
            writeValue(DiskJanitorCheckState.StateValueName(drive), json, "String");
            writeValue(drive + "LastAutomaticCheck", anchorUtc!.Value.ToFileTimeUtc(), "QWord");
            foreach (string name in DiskJanitorCheckState.RetryValueNames(drive))
                deleteValue(name);
            writeValue(drive + "Schedule", serialized, "String");
        }
        else
        {
            // Fail-closed order for disabling: Schedule off first so launcher immediately stops, then clear retry and write state.
            writeValue(drive + "Schedule", serialized, "String");
            foreach (string name in DiskJanitorCheckState.RetryValueNames(drive))
                deleteValue(name);
            writeValue(DiskJanitorCheckState.StateValueName(drive), json, "String");
        }

        return new(draft, newGeneration, anchorUtc);
    }
}

public enum ScheduledBand { AboveTrigger, Preventive, Urgent }

/// <summary>
/// Scheduled cleanup policy shared by every drive. At or above the preventive trigger nothing runs;
/// from the urgent trigger (inclusive) up to the preventive trigger, preventive cleanup waits for AC
/// power and idle time; below the urgent trigger it runs at once. Equal triggers disable the
/// preventive band. Urgency never overrides safety checks or a disabled schedule.
/// </summary>
public static class ScheduledPolicy
{
    public static ScheduledBand Band(long freeBytes, long urgentBytes, long preventiveBytes) =>
        freeBytes >= preventiveBytes ? ScheduledBand.AboveTrigger
        : freeBytes >= urgentBytes ? ScheduledBand.Preventive
        : ScheduledBand.Urgent;

    /// <summary>Drives due at one poll, in dispatch order. Each runs once and records its own checkpoint.</summary>
    public static IReadOnlyList<string> DueDrives(DateTime signInUtc, DateTime nowUtc,
        IEnumerable<(string Key, DiskJanitorSchedule Schedule, DateTime? LastCheckUtc)> drives) =>
        drives.Where(drive => drive.Schedule.IsDue(signInUtc, nowUtc, drive.LastCheckUtc)).Select(drive => drive.Key).ToList();
}
