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
        DateTime next = validSignIn + interval; // first sign-in slot
        if (lastCheckUtc is { } last)
        {
            DateTime afterInterval = last + interval - TimeSpan.FromSeconds(5);
            if (afterInterval > next) next = afterInterval;
            if (last >= validSignIn)
            {
                // The next sign-in-aligned boundary strictly after the last check.
                long slot = (long)Math.Floor((last - validSignIn).TotalMinutes / Minutes) + 1;
                DateTime boundary = validSignIn + TimeSpan.FromMinutes(slot * Minutes);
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
        if (lastCheckUtc is { } last && (validNow - last).TotalSeconds < Minutes * 60 - 5)
            return false;
        double slot = Math.Floor((validNow - validSignIn).TotalMinutes / Minutes);
        if (slot < 1)
            return false;
        if (lastCheckUtc is not { } previous || previous < validSignIn)
            return true;
        return previous < validSignIn.AddMinutes(slot * Minutes);
    }

    public string Serialize()
    {
        if (Minutes is < MinimumMinutes or > MaximumMinutes)
            throw new ArgumentException("Enter a check interval from 1 to 1,440 whole minutes.");
        return FormattableString.Invariant($"{(Enabled ? 1 : 0)}:{Minutes}");
    }
}

/// <summary>Durable record of the latest scheduled attempt for a drive, bound to its generation and sign-in session.</summary>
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
    bool RetryEligible);

/// <summary>A bounded retry bound to its issuing completed attempt, schedule generation and Windows sign-in session.</summary>
public sealed record DiskJanitorRetryRecord(
    DateTime DueUtc,
    int Ordinal,
    string IssuingAttemptId,
    string Generation,
    DateTime SessionUtc);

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
    int? StateMinutes = null)
{
    public const int CurrentStateVersion = 2;
    public const int MaxRetryCount = 2;
    private const long MaxFileTimeUtc = 2650467743999999999L;

    public static DiskJanitorCheckState Empty { get; } = new(null, null, null, null, null);

    public static string StateValueName(string drive) => drive + "ScheduleState";

    /// <summary>Value names the dispatcher writes for a drive.</summary>
    public static IReadOnlyList<string> ValueNames(string drive) =>
        [drive + "ScheduleState", drive + "LastAutomaticCheck", drive + "LastAttempt", drive + "LastAttemptId",
         drive + "LastSuccessfulCheck", drive + "LastOutcome", drive + "NextRetry", drive + "RetryCount"];

    /// <summary>Legacy retry compatibility values cleared on save, disable or claim.</summary>
    public static IReadOnlyList<string> RetryValueNames(string drive) => [drive + "NextRetry", drive + "RetryCount"];

    /// <summary>Constructs a check state carrying a valid retry bound to the given schedule, generation and sign-in.</summary>
    public static DiskJanitorCheckState WithBoundRetry(
        DiskJanitorSchedule schedule,
        DateTime signInUtc,
        DateTime attemptUtc,
        DateTime retryDueUtc,
        string outcome = "Failed: transient",
        DateTime? anchorUtc = null,
        string? generation = null,
        int ordinal = 1,
        bool scheduleBound = true)
    {
        string gen = string.IsNullOrWhiteSpace(generation) ? $"legacy:{schedule.Serialize()}" : generation;
        string attemptId = Guid.NewGuid().ToString("N");
        var attempt = new DiskJanitorAttemptRecord(attemptId, ordinal == 1 ? "Regular" : "Retry", attemptUtc, attemptUtc,
            gen, signInUtc, "Completed", ordinal - 1, "Failed", outcome, true);
        var retry = new DiskJanitorRetryRecord(retryDueUtc, ordinal, attemptId, gen, signInUtc);
        return new(anchorUtc, attemptUtc, null, outcome, retryDueUtc, gen, attempt, retry,
            HasStateRecord: true, ScheduleBound: scheduleBound, StateRecordInvalid: false, StateRecordProblem: null,
            StateEnabled: schedule.Enabled, StateMinutes: schedule.Minutes);
    }

    public static DiskJanitorCheckState Read(string drive, Func<string, object?> read)
    {
        object? rawState;
        try { rawState = read(StateValueName(drive)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = "The saved schedule state could not be read." };
        }

        if (rawState is not null)
        {
            if (rawState is not string json)
                return Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = "The saved schedule state has the wrong type." };
            var parsed = ParseStateJson(json);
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
        return new(
            SafeFileTime(read, drive + "LastAutomaticCheck"),
            SafeFileTime(read, drive + "LastAttempt"),
            SafeFileTime(read, drive + "LastSuccessfulCheck"),
            SafeString(read, drive + "LastOutcome"),
            NextRetryUtc: null);
    }

    internal static DiskJanitorCheckState ParseStateJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = "The saved schedule state is empty." };
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return InvalidState("The saved schedule state is malformed.");
            if (!TryGetStrictInt(root, "version", 1, 100, out int version) || version != CurrentStateVersion)
                return InvalidState("The saved schedule state version is unsupported.");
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

            DiskJanitorAttemptRecord? attempt = null;
            if (root.TryGetProperty("attempt", out var attemptElem) && attemptElem.ValueKind != JsonValueKind.Null)
            {
                if (attemptElem.ValueKind != JsonValueKind.Object ||
                    !TryGetNonEmptyString(attemptElem, "id", out string? aId) || aId is null ||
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
                attempt = new(aId, aReason, aStart, aComp, aGen, aSession, aState, aOrd, aOutcome, aReasonText, aRetryEligible);
            }

            DiskJanitorRetryRecord? retry = null;
            if (root.TryGetProperty("retry", out var retryElem) && retryElem.ValueKind == JsonValueKind.Object)
            {
                if (TryGetFileTime(retryElem, "dueFileTimeUtc", out DateTime rDue) &&
                    TryGetStrictInt(retryElem, "ordinal", 1, MaxRetryCount, out int rOrd) &&
                    TryGetNonEmptyString(retryElem, "issuingAttemptId", out string? rIssuing) && rIssuing is not null &&
                    TryGetNonEmptyString(retryElem, "generation", out string? rGen) && rGen is not null &&
                    TryGetFileTime(retryElem, "sessionFileTimeUtc", out DateTime rSession))
                {
                    retry = new(rDue, rOrd, rIssuing, rGen, rSession);
                }
                // Malformed retry entries are ignored (never authorize early replay) while preserving regular settings.
            }

            return new(
                AnchorUtc: anchorUtc,
                LastAttemptUtc: attempt?.StartedUtc,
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
                StateMinutes: minutes);
        }
        catch (JsonException)
        {
            return InvalidState("The saved schedule state is malformed.");
        }
    }

    internal string SerializeStateJson(bool scheduleBound, DiskJanitorSchedule schedule, string generation)
    {
        var payload = new Dictionary<string, object?>
        {
            ["version"] = CurrentStateVersion,
            ["scheduleBound"] = scheduleBound,
            ["enabled"] = schedule.Enabled,
            ["minutes"] = schedule.Minutes,
            ["generation"] = generation,
            ["anchorFileTimeUtc"] = AnchorUtc?.ToFileTimeUtc(),
            ["lastSuccessFileTimeUtc"] = LastSuccessUtc?.ToFileTimeUtc(),
            ["lastOutcome"] = LastOutcome,
            ["attempt"] = Attempt is { } a ? new Dictionary<string, object?>
            {
                ["id"] = a.Id,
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
                ["sessionFileTimeUtc"] = r.SessionUtc.ToFileTimeUtc()
            } : null
        };
        return JsonSerializer.Serialize(payload);
    }

    private static DiskJanitorCheckState InvalidState(string problem) =>
        Empty with { HasStateRecord = true, StateRecordInvalid = true, StateRecordProblem = problem };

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
    public string EffectiveGeneration(DiskJanitorSchedule schedule) =>
        HasStateRecord && !StateRecordInvalid && ScheduleBound && !string.IsNullOrWhiteSpace(ScheduleGeneration)
            ? ScheduleGeneration!
            : $"legacy:{schedule.Serialize()}";

    /// <summary>Timing anchor for <paramref name="schedule"/>, matching Get-DiskJanitorTimingAnchor in DiskJanitorSchedule.ps1.</summary>
    public DateTime? TimingAnchorFor(DiskJanitorSchedule schedule)
    {
        if (HasStateRecord && !StateRecordInvalid)
        {
            DateTime? anchor = AnchorUtc;
            string gen = EffectiveGeneration(schedule);
            if (Attempt is { } attempt && string.Equals(attempt.Generation, gen, StringComparison.Ordinal))
            {
                if (anchor is null || attempt.StartedUtc > anchor)
                    anchor = attempt.StartedUtc;
            }
            return anchor;
        }
        return TimingAnchorUtc;
    }

    /// <summary>
    /// Returns the pending retry only if it belongs to the active enabled schedule generation, the exact
    /// current Windows sign-in session, and a completed retry-eligible issuing attempt. Unbound legacy retries,
    /// previous-session retries and stale-generation retries are rejected.
    /// </summary>
    public DiskJanitorRetryRecord? ValidRetryFor(DiskJanitorSchedule schedule, DateTime? signInUtc)
    {
        if (!schedule.Enabled || StateRecordInvalid || signInUtc is not { } rawSignIn || !TryNormalizeUtc(rawSignIn, out var validSignIn))
            return null;
        if (Retry is not { } retry || Attempt is not { } attempt)
            return null;
        string expectedGen = EffectiveGeneration(schedule);
        long signInFt = validSignIn.ToFileTimeUtc();
        if (!string.Equals(retry.Generation, expectedGen, StringComparison.Ordinal))
            return null;
        if (retry.SessionUtc.ToFileTimeUtc() != signInFt)
            return null;
        if (!string.Equals(attempt.State, "Completed", StringComparison.Ordinal) || !attempt.RetryEligible)
            return null;
        if (!string.Equals(attempt.Id, retry.IssuingAttemptId, StringComparison.Ordinal))
            return null;
        if (!string.Equals(attempt.Generation, retry.Generation, StringComparison.Ordinal))
            return null;
        if (attempt.SessionUtc.ToFileTimeUtc() != retry.SessionUtc.ToFileTimeUtc())
            return null;
        if (retry.Ordinal != attempt.RetryOrdinal + 1 || retry.Ordinal is < 1 or > MaxRetryCount)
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

    /// <summary>Mirrors Get-DiskJanitorDispatchReason: regular due, or a valid bound retry has come.</summary>
    public bool IsDue(DiskJanitorSchedule schedule, DateTime signInUtc, DateTime nowUtc) => IsDue(schedule, (DateTime?)signInUtc, nowUtc);

    public bool IsDue(DiskJanitorSchedule schedule, DateTime? signInUtc, DateTime nowUtc)
    {
        if (!schedule.Enabled || StateRecordInvalid || signInUtc is not { } rawSignIn ||
            !TryNormalizeUtc(rawSignIn, out var validSignIn) || !TryNormalizeUtc(nowUtc, out var validNow))
            return false;
        if (schedule.IsDue(validSignIn, validNow, TimingAnchorFor(schedule)))
            return true;
        if (validNow < validSignIn)
            return false;
        return ValidRetryFor(schedule, validSignIn) is { } retry && validNow >= retry.DueUtc;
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
        string serialized = draft.Serialize();
        if (!DiskJanitorCheckState.TryNormalizeUtc(nowUtc, out var validNow))
            throw new ArgumentException("A valid UTC timestamp is required.", nameof(nowUtc));

        var current = ReadDrive(drive, read);
        if (!string.IsNullOrEmpty(expectedGeneration) && !string.Equals(current.Generation, expectedGeneration, StringComparison.Ordinal))
            throw new InvalidOperationException("The saved schedule changed concurrently. The latest settings are shown.");

        var existing = current.State;
        DateTime? anchorUtc = draft.Enabled ? validNow : existing.AnchorUtc;
        string newGeneration = Guid.NewGuid().ToString("N");
        var nextState = new DiskJanitorCheckState(
            AnchorUtc: anchorUtc,
            LastAttemptUtc: existing.Attempt?.StartedUtc ?? existing.LastAttemptUtc,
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
            StateMinutes: draft.Minutes);
        string json = nextState.SerializeStateJson(scheduleBound: true, draft, newGeneration);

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
