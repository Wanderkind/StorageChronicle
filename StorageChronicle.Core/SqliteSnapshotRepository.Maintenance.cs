using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace StorageChronicle.Core;

public sealed record SnapshotManagerRow(
    long Id, string RootPath, DateTimeOffset StartedUtc, int FileCount, int ErrorCount, int WarningCount,
    bool Protected, int DependentComparisons, long? FreeBytesAfter, long? CapacityBytes);

public sealed record ComparisonManagerRow(
    long Id, long BaselineId, long CurrentId, DateTimeOffset CreatedUtc, long ChangeCount, bool HasFolderSummary);

/// <summary>An exact, revision-checked list of snapshots to remove from stored history.</summary>
public sealed record SnapshotRemovalPlan(
    IReadOnlyList<long> SnapshotIds,
    IReadOnlyList<SnapshotManagerRow> Snapshots,
    IReadOnlyList<long> DependentComparisonIds,
    long FileRows,
    long IssueRows,
    string Revision);

/// <summary>Derived comparison results to clear. Snapshots are never touched; results can be regenerated.</summary>
public sealed record ComparisonCachePlan(IReadOnlyList<long> ComparisonIds, long ChangeRows, long FolderRows, string Revision);

/// <summary>
/// Optional, opt-in retention. When enabled it removes unprotected snapshots strictly older than
/// the age limit while always keeping the newest MinimumPerRoot snapshots of every scan root.
/// </summary>
public sealed record RetentionPolicy(bool Enabled, int MaxAgeDays, int MinimumPerRoot)
{
    public static RetentionPolicy ConservativeDefault { get; } = new(false, 180, 2);

    public void Validate()
    {
        if (MaxAgeDays is < 1 or > 36500 || MinimumPerRoot is < 1 or > 1000)
            throw new ArgumentException("Keep at least one snapshot per root and use an age from 1 to 36,500 days.");
    }
}

/// <summary>The validated state of saved automatic retention settings.</summary>
public enum RetentionAuthorizationState
{
    Unconfigured,
    Disabled,
    Enabled,
    Invalid
}

/// <summary>
/// The saved retention policy together with its validated state, revision, per-save token, format version
/// and any pause reason. Only <see cref="RetentionAuthorizationState.Enabled"/> authorizes automatic snapshot removal.
/// </summary>
public sealed record RetentionAuthorization(
    RetentionAuthorizationState State,
    RetentionPolicy Policy,
    long Revision,
    string? Reason = null,
    string? Token = null,
    string? SavedMaxAgeDaysText = null,
    string? SavedMinimumPerRootText = null,
    int FormatVersion = 0)
{
    public bool IsAuthorized =>
        State == RetentionAuthorizationState.Enabled &&
        Policy.Enabled &&
        Revision > 0 &&
        (FormatVersion == SqliteSnapshotRepository.CurrentRetentionFormatVersion
            ? SqliteSnapshotRepository.IsValidRetentionToken(Token)
            : FormatVersion == SqliteSnapshotRepository.LegacyRevisionRetentionFormatVersion && Token is null);

    // Keep raw authorization tokens out of formatted strings and diagnostic logs.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("State = ").Append(State)
            .Append(", Policy = ").Append(Policy)
            .Append(", Revision = ").Append(Revision)
            .Append(", FormatVersion = ").Append(FormatVersion)
            .Append(", Reason = ").Append(Reason)
            .Append(", Token = ").Append(Token is null ? "null" : "[redacted]");
        return true;
    }
}

/// <summary>The outcome of saving retention settings, including when automatic retention last committed.</summary>
public sealed record RetentionSaveResult(long Revision, DateTimeOffset? LastAutomaticRemovalUtc);

/// <summary>Physical database usage. Deleting rows frees pages for reuse without shrinking the file.</summary>
public sealed record DatabaseStorage(long DatabaseBytes, long WalBytes, long JournalBytes, long PageSize, long PageCount, long FreePages)
{
    public long ReusableBytes => PageSize * FreePages;
    public long TotalBytes => DatabaseBytes + WalBytes + JournalBytes;
}

public sealed record MaintenanceReport(
    string Action, bool Committed, bool Completed, DatabaseStorage Before, DatabaseStorage After,
    TimeSpan Elapsed, string? BackupPath, string Message);

/// <summary>
/// Snapshot history maintenance: protection, exact removal, opt-in retention, comparison-cache
/// pruning, storage reporting, verified backups and compaction. All destructive steps run in one
/// transaction under the write lock and recheck protection and dependencies before committing.
/// </summary>
public sealed partial class SqliteSnapshotRepository
{
    private const int DeleteBatch = 20_000;

    /// <summary>Seconds to wait for another connection's lock before reporting the database as busy.</summary>
    public int BusyTimeoutSeconds { get; set; } = 30;

    /// <summary>Test hook: runs after automatic retention planned and before it starts removing.</summary>
    internal Action? AfterRetentionPlanned { get; set; }

    /// <summary>Test hooks for storage faults: configure the backup destination or the VACUUM connection.</summary>
    internal Action<SqliteConnection>? ConfigureBackupDestination { get; set; }
    internal Action<SqliteConnection>? ConfigureVacuumConnection { get; set; }

    private static void EnsureMaintenanceSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS snapshot_protection (
                snapshot_id INTEGER PRIMARY KEY REFERENCES snapshots(id) ON DELETE CASCADE,
                protected_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS maintenance_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        EnsureRetentionFormatFloorMigration(connection);
        EnsureBackupCatalogSchema(connection);
    }

    /// <summary>
    /// Records the database-level minimum retention format floor for databases that already contain
    /// modern or unversioned T01 metadata before those rows can be lost. Runs atomically and idempotently
    /// without enabling, repairing or lowering any policy or existing floor.
    /// </summary>
    private static void EnsureRetentionFormatFloorMigration(SqliteConnection connection)
    {
        if (ReadSetting(connection, null, DatabaseMinRetentionFormatKey) is not null)
            return;
        if (!HasAnyModernRetentionMetadata(connection, null))
            return;
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadSetting(connection, transaction, DatabaseMinRetentionFormatKey) is null &&
            HasAnyModernRetentionMetadata(connection, transaction))
        {
            WriteSetting(connection, transaction, DatabaseMinRetentionFormatKey, RetentionCurrentFormatVersionText);
        }
        transaction.Commit();
    }

    private static bool HasAnyModernRetentionMetadata(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM maintenance_settings
            WHERE key IN ('retention.formatVersion', 'retention.token', 'retention.revisionFloor')
            LIMIT 1;
            """;
        return command.ExecuteScalar() is not null;
    }

    public void SetProtected(long snapshotId, bool isProtected)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        RequireSnapshots(connection, transaction, [snapshotId]);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = isProtected
            ? "INSERT OR IGNORE INTO snapshot_protection (snapshot_id, protected_utc) VALUES ($id, $now);"
            : "DELETE FROM snapshot_protection WHERE snapshot_id=$id;";
        command.Parameters.AddWithValue("$id", snapshotId);
        command.Parameters.AddWithValue("$now", Stamp(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public IReadOnlyList<SnapshotManagerRow> ListForManager()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        return ReadManagerRows(connection, transaction, null);
    }

    private static List<SnapshotManagerRow> ReadManagerRows(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyCollection<long>? ids)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        string filter = ids is null ? "" : $"WHERE s.id IN ({string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})";
        command.CommandText = $"""
            SELECT s.id, s.root_path, s.started_utc,
                   (SELECT count(*) FROM snapshot_files f WHERE f.snapshot_id=s.id),
                   (SELECT count(*) FROM snapshot_issues i WHERE i.snapshot_id=s.id AND i.severity=2),
                   (SELECT count(*) FROM snapshot_issues i WHERE i.snapshot_id=s.id AND i.severity=1),
                   EXISTS (SELECT 1 FROM snapshot_protection p WHERE p.snapshot_id=s.id),
                   (SELECT count(*) FROM comparisons c WHERE c.baseline_id=s.id OR c.current_id=s.id),
                   s.free_bytes_after, s.volume_capacity_bytes
            FROM snapshots s {filter} ORDER BY s.id DESC;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<SnapshotManagerRow>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), Parse(reader.GetString(2)),
                checked((int)reader.GetInt64(3)), checked((int)reader.GetInt64(4)), checked((int)reader.GetInt64(5)),
                reader.GetInt64(6) != 0, checked((int)reader.GetInt64(7)), ReadNullableInt64(reader, 8), ReadNullableInt64(reader, 9)));
        return rows;
    }

    public IReadOnlyList<ComparisonManagerRow> ListComparisonsForManager()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id, c.baseline_id, c.current_id, c.created_utc, c.change_count,
                   EXISTS (SELECT 1 FROM comparison_folder_summary_runs r WHERE r.comparison_id=c.id)
            FROM comparisons c ORDER BY c.id DESC;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<ComparisonManagerRow>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), Parse(reader.GetString(3)),
                reader.GetInt64(4), reader.GetInt64(5) != 0));
        return rows;
    }

    public SnapshotRemovalPlan PlanSnapshotRemoval(IEnumerable<long> snapshotIds)
    {
        var ids = snapshotIds.ToArray();
        if (ids.Length == 0)
            throw new ArgumentException("Select at least one snapshot.", nameof(snapshotIds));
        if (ids.Distinct().Count() != ids.Length)
            throw new ArgumentException("Each snapshot can be selected only once.", nameof(snapshotIds));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        return BuildRemovalPlan(connection, transaction, ids);
    }

    private static SnapshotRemovalPlan BuildRemovalPlan(SqliteConnection connection, SqliteTransaction transaction, long[] ids)
    {
        RequireSnapshots(connection, transaction, ids);
        var rows = ReadManagerRows(connection, transaction, ids).OrderBy(row => row.Id).ToList();
        var protectedRows = rows.Where(row => row.Protected).Select(row => $"#{row.Id}").ToArray();
        if (protectedRows.Length > 0)
            throw new InvalidOperationException($"Snapshot {string.Join(", ", protectedRows)} is protected. Unprotect it separately before removing it.");
        var dependents = ReadIds(connection, transaction,
            $"SELECT id FROM comparisons WHERE baseline_id IN ({IdList(ids)}) OR current_id IN ({IdList(ids)}) ORDER BY id;");
        long files = Count(connection, transaction, $"SELECT count(*) FROM snapshot_files WHERE snapshot_id IN ({IdList(ids)});");
        long issues = Count(connection, transaction, $"SELECT count(*) FROM snapshot_issues WHERE snapshot_id IN ({IdList(ids)});");
        string revision = Revision(rows.Select(row => $"{row.Id}|{Stamp(row.StartedUtc)}|{row.Protected}|{row.FileCount}")
            .Concat(dependents.Select(id => $"c{id}")).Append($"{files}|{issues}"));
        return new(ids.Order().ToArray(), rows, dependents, files, issues, revision);
    }

    /// <summary>
    /// Removes exactly the planned snapshots and the cached comparison reports that depend on them, in
    /// one transaction. Protection and dependencies are rechecked under the write lock; any change,
    /// cancellation before commit or fault rolls everything back. Shadow readings are unaffected.
    /// </summary>
    public MaintenanceReport ApplySnapshotRemoval(SnapshotRemovalPlan plan, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var before = MeasureStorage();
        cancellationToken.ThrowIfCancellationRequested();
        using (var connection = Open())
        using (var transaction = BeginImmediate(connection))
        {
            var current = BuildRemovalPlan(connection, transaction, plan.SnapshotIds.ToArray());
            if (current.Revision != plan.Revision)
                throw new InvalidOperationException("The selected snapshots or their reports changed. Review the removal again.");
            RemoveSnapshots(connection, transaction, current, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        var after = MeasureStorage();
        return new("Remove snapshots", true, true, before, after, watch.Elapsed, null,
            $"Removed {plan.SnapshotIds.Count:N0} snapshot(s) and {plan.DependentComparisonIds.Count:N0} dependent comparison report(s) " +
            "from stored history. Scanned files were not touched. Freed database pages are reused; compact to shrink the file.");
    }

    /// <summary>Deletes a rechecked plan inside the caller's write transaction; the caller commits.</summary>
    private static void RemoveSnapshots(SqliteConnection connection, SqliteTransaction transaction, SnapshotRemovalPlan current,
        CancellationToken cancellationToken)
    {
        DeleteComparisons(connection, transaction, current.DependentComparisonIds, cancellationToken);
        string ids = IdList(current.SnapshotIds);
        DeleteBatches(connection, transaction, "snapshot_issues", $"snapshot_id IN ({ids})", cancellationToken);
        DeleteBatches(connection, transaction, "snapshot_files", $"snapshot_id IN ({ids})", cancellationToken);
        Execute(connection, transaction, $"DELETE FROM snapshot_protection WHERE snapshot_id IN ({ids});");
        Execute(connection, transaction, $"DELETE FROM snapshots WHERE id IN ({ids});");
        RequireNoForeignKeyViolations(connection, transaction);
    }

    public RetentionPolicy ReadRetentionPolicy() => ReadRetentionAuthorization().Policy;

    /// <summary>
    /// Reads and validates the entire saved retention authorization. An unconfigured database is off;
    /// any missing, empty, malformed, overflowing or out-of-range required field returns Invalid and
    /// never authorizes deletion. Display defaults may populate an editor but never enable retention.
    /// </summary>
    public RetentionAuthorization ReadRetentionAuthorization()
    {
        using var connection = Open();
        return ReadRetentionAuthorization(connection, null);
    }

    public const int LegacyRevisionRetentionFormatVersion = 1;
    public const int CurrentRetentionFormatVersion = 2;
    private const string DatabaseMinRetentionFormatKey = "database.minRetentionFormatVersion";
    private const string RetentionFormatVersionKey = "retention.formatVersion";
    private const string RetentionCurrentFormatVersionText = "2";
    private const int RetentionTokenHexLength = 32;
    private const string RetentionEnabledKey = "retention.enabled";
    private const string RetentionMaxAgeKey = "retention.maxAgeDays";
    private const string RetentionMinimumPerRootKey = "retention.minimumPerRoot";
    private const string RetentionRevisionKey = "retention.revision";
    private const string RetentionRevisionFloorKey = "retention.revisionFloor";
    private const string RetentionTokenKey = "retention.token";
    private const string RetentionAppliedKey = "retention.lastAppliedUtc";

    internal static bool IsValidRetentionToken(string? text) =>
        text is not null && text.Length == RetentionTokenHexLength && text.All(char.IsAsciiHexDigit);

    private static bool TryParseStrictInt(string text, int min, int max, out int value)
    {
        value = 0;
        if (text.Length == 0 || (text.Length > 1 && text[0] == '0') || !text.All(char.IsAsciiDigit))
            return false;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }

    private static bool TryParseStrictPositiveLong(string text, out long value)
    {
        value = 0;
        if (text.Length == 0 || (text.Length > 1 && text[0] == '0') || !text.All(char.IsAsciiDigit))
            return false;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1;
    }

    private static RetentionAuthorization ReadRetentionAuthorization(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT key, value FROM maintenance_settings WHERE key LIKE 'retention.%';";
        using var reader = command.ExecuteReader();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
            values[reader.GetString(0)] = reader.GetString(1);

        var fallback = RetentionPolicy.ConservativeDefault;
        bool hasPolicyKeys = values.Keys.Any(key => key != RetentionAppliedKey);
        if (!hasPolicyKeys)
            return new(RetentionAuthorizationState.Unconfigured, fallback, 0);

        var problems = new List<string>();

        string? minFormatText = ReadSetting(connection, transaction, DatabaseMinRetentionFormatKey);
        bool requiresModernByDatabase = false;
        bool invalidMinFormat = false;
        if (minFormatText is not null)
        {
            if (string.Equals(minFormatText, RetentionCurrentFormatVersionText, StringComparison.Ordinal))
                requiresModernByDatabase = true;
            else
            {
                invalidMinFormat = true;
                problems.Add("the database minimum retention format version is unsupported or invalid");
            }
        }

        bool hasUnknownKeys = values.Keys.Any(key =>
            key is not (RetentionFormatVersionKey or RetentionEnabledKey or RetentionMaxAgeKey
                or RetentionMinimumPerRootKey or RetentionRevisionKey or RetentionRevisionFloorKey
                or RetentionTokenKey or RetentionAppliedKey));
        if (hasUnknownKeys)
            problems.Add("unrecognized retention setting keys are present");

        bool hasFormatVersion = values.TryGetValue(RetentionFormatVersionKey, out var formatVersionText);
        bool hasTokenKey = values.TryGetValue(RetentionTokenKey, out var tokenText);
        bool hasFloorKey = values.TryGetValue(RetentionRevisionFloorKey, out var floorText);

        // Recognize database-level modern requirements, explicit modern records and existing unversioned T01 records.
        // Never downgrade a migrated or damaged modern record to legacy because metadata rows disappeared.
        bool isModernRecord = requiresModernByDatabase || invalidMinFormat || hasFormatVersion || hasTokenKey || hasFloorKey;
        int formatVersion = isModernRecord ? CurrentRetentionFormatVersion : LegacyRevisionRetentionFormatVersion;

        if (hasFormatVersion && !string.Equals(formatVersionText, RetentionCurrentFormatVersionText, StringComparison.Ordinal))
            problems.Add("the policy format version is unsupported or invalid");

        bool enabled = false;
        if (!values.TryGetValue(RetentionEnabledKey, out var enabledText) || enabledText.Length == 0)
            problems.Add("the enabled flag is missing");
        else if (enabledText == "1")
            enabled = true;
        else if (enabledText == "0")
            enabled = false;
        else
            problems.Add("the enabled flag is invalid");

        int maxAgeDays = fallback.MaxAgeDays;
        values.TryGetValue(RetentionMaxAgeKey, out var maxAgeText);
        if (string.IsNullOrEmpty(maxAgeText))
            problems.Add("the age limit is missing");
        else if (!TryParseStrictInt(maxAgeText, 1, 36500, out maxAgeDays))
        {
            maxAgeDays = fallback.MaxAgeDays;
            problems.Add("the age limit is invalid or out of range");
        }

        int minimumPerRoot = fallback.MinimumPerRoot;
        values.TryGetValue(RetentionMinimumPerRootKey, out var minimumText);
        if (string.IsNullOrEmpty(minimumText))
            problems.Add("the minimum snapshots per root is missing");
        else if (!TryParseStrictInt(minimumText, 1, 1000, out minimumPerRoot))
        {
            minimumPerRoot = fallback.MinimumPerRoot;
            problems.Add("the minimum snapshots per root is invalid or out of range");
        }

        long revision = -1;
        bool revisionValid = false;
        if (!values.TryGetValue(RetentionRevisionKey, out var revisionText) || revisionText.Length == 0)
            problems.Add("the policy revision is missing");
        else if (!TryParseStrictPositiveLong(revisionText, out revision))
        {
            revision = -1;
            problems.Add("the policy revision is invalid");
        }
        else
        {
            revisionValid = true;
        }

        string? token = null;
        if (isModernRecord)
        {
            if (!hasTokenKey || string.IsNullOrEmpty(tokenText))
                problems.Add("the authorization token is missing");
            else if (!IsValidRetentionToken(tokenText))
                problems.Add("the authorization token is invalid");
            else
                token = tokenText;

            if (!hasFloorKey || string.IsNullOrEmpty(floorText))
                problems.Add("the revision floor is missing");
            else if (!TryParseStrictPositiveLong(floorText, out long floorValue))
                problems.Add("the revision floor is invalid");
            else if (revisionValid && floorValue != revision)
                problems.Add("the revision floor does not match the policy revision");
        }

        if (problems.Count > 0)
        {
            // Preserve valid saved numeric limits for UI review, using display defaults only for missing/invalid fields.
            var displayPolicy = new RetentionPolicy(false, maxAgeDays, minimumPerRoot);
            string reason = "saved retention settings are incomplete or invalid (" + string.Join("; ", problems) + ")";
            return new(RetentionAuthorizationState.Invalid, displayPolicy, -1, reason, null, maxAgeText, minimumText, 0);
        }

        var policy = new RetentionPolicy(enabled, maxAgeDays, minimumPerRoot);
        policy.Validate();
        var state = enabled ? RetentionAuthorizationState.Enabled : RetentionAuthorizationState.Disabled;
        return new(state, policy, revision, null, token, maxAgeText, minimumText, formatVersion);
    }

    /// <summary>
    /// Saves the complete validated policy with an explicit format version, fresh revision and unique
    /// 32-character hexadecimal authorization token in one write transaction, so every save — even with
    /// the same values or after revision overflow or corruption — invalidates every earlier automatic plan.
    /// A save that commits before automatic retention starts its removal wins; one that waits for a removal
    /// already committing reports when that removal committed, which this save does not undo.
    /// </summary>
    public RetentionSaveResult SaveRetentionPolicy(RetentionPolicy policy)
    {
        policy.Validate();
        using var connection = Open();
        using var transaction = BeginImmediate(connection);
        if (ReadSetting(connection, transaction, DatabaseMinRetentionFormatKey) is { } minFormatText &&
            TryParseStrictInt(minFormatText, 1, int.MaxValue, out int existingMinFormat) &&
            existingMinFormat > CurrentRetentionFormatVersion)
            throw new InvalidOperationException("This database requires a newer retention policy format. Update StorageChronicle before changing retention settings.");
        long existingRevision = ReadSetting(connection, transaction, RetentionRevisionKey) is { } revText &&
            TryParseStrictPositiveLong(revText, out long parsedRevision) ? parsedRevision : 0;
        long existingFloor = ReadSetting(connection, transaction, RetentionRevisionFloorKey) is { } floorText &&
            TryParseStrictPositiveLong(floorText, out long parsedFloor) ? parsedFloor : 0;
        long highestValid = Math.Max(existingRevision, existingFloor);
        // Handle long.MaxValue overflow cleanly without wrapping negative; the fresh random token prevents reviving any earlier revision.
        long revision = highestValid == long.MaxValue ? 1 : highestValid + 1;
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        Execute(connection, transaction, "DELETE FROM maintenance_settings WHERE key LIKE 'retention.%' AND key <> 'retention.lastAppliedUtc';");
        WriteSetting(connection, transaction, DatabaseMinRetentionFormatKey, RetentionCurrentFormatVersionText);
        foreach (var (key, value) in new[] { (RetentionFormatVersionKey, RetentionCurrentFormatVersionText),
                     (RetentionEnabledKey, policy.Enabled ? "1" : "0"),
                     (RetentionMaxAgeKey, policy.MaxAgeDays.ToString(CultureInfo.InvariantCulture)),
                     (RetentionMinimumPerRootKey, policy.MinimumPerRoot.ToString(CultureInfo.InvariantCulture)),
                     (RetentionRevisionKey, revision.ToString(CultureInfo.InvariantCulture)),
                     (RetentionRevisionFloorKey, revision.ToString(CultureInfo.InvariantCulture)),
                     (RetentionTokenKey, token) })
            WriteSetting(connection, transaction, key, value);
        string? applied = ReadSetting(connection, transaction, RetentionAppliedKey);
        DateTimeOffset? lastApplied = applied is not null &&
            DateTimeOffset.TryParse(applied, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedApplied)
            ? parsedApplied
            : null;
        transaction.Commit();
        return new(revision, lastApplied);
    }

    private static void WriteSetting(SqliteConnection connection, SqliteTransaction transaction, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO maintenance_settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$v", value);
        command.ExecuteNonQuery();
    }

    /// <summary>Previews what a retention policy would remove now, whether or not it is enabled.</summary>
    public SnapshotRemovalPlan PlanRetention(RetentionPolicy policy, DateTimeOffset nowUtc)
    {
        policy.Validate();
        var cutoff = nowUtc.ToUniversalTime().AddDays(-policy.MaxAgeDays);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        return PlanRetention(connection, transaction, policy, cutoff);
    }

    /// <summary>Retention candidates at a fixed cutoff: per-root minimums and protection always kept.</summary>
    private static SnapshotRemovalPlan PlanRetention(SqliteConnection connection, SqliteTransaction transaction, RetentionPolicy policy,
        DateTimeOffset cutoff)
    {
        var rows = ReadManagerRows(connection, transaction, null);
        var candidates = rows
            .GroupBy(row => row.RootPath, PathComparer.Instance)
            .SelectMany(group => group.OrderByDescending(row => row.StartedUtc).ThenByDescending(row => row.Id).Skip(policy.MinimumPerRoot))
            .Where(row => !row.Protected && row.StartedUtc < cutoff)
            .Select(row => row.Id)
            .ToArray();
        return candidates.Length == 0
            ? new([], [], [], 0, 0, Revision([]))
            : BuildRemovalPlan(connection, transaction, candidates);
    }

    /// <summary>
    /// Applies the saved retention policy after a successful snapshot save, outside the save's transaction.
    /// The plan is bound to the policy, its revision, the cutoff and the exact candidates. Under one
    /// immediate write transaction the policy and revision are read again, eligibility is recomputed at the
    /// same cutoff with per-root minimums, protection and dependencies, and only the unchanged reviewed set
    /// is removed. A disabled, missing, corrupt or changed policy, or any change in history, skips this
    /// cycle and says why; a pending plan is never expanded. Returns null when retention is disabled.
    /// </summary>
    public MaintenanceReport? ApplyRetentionAfterSave(DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        RetentionAuthorization authorization;
        DateTimeOffset cutoff;
        SnapshotRemovalPlan plan;
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction())
        {
            authorization = ReadRetentionAuthorization(connection, transaction);
            if (!authorization.IsAuthorized)
                return null;
            cutoff = nowUtc.ToUniversalTime().AddDays(-authorization.Policy.MaxAgeDays);
            plan = PlanRetention(connection, transaction, authorization.Policy, cutoff);
        }
        AfterRetentionPlanned?.Invoke();
        if (plan.SnapshotIds.Count == 0)
            return new("Retention", false, true, MeasureStorage(), MeasureStorage(), TimeSpan.Zero, null, "Retention found nothing to remove.");

        var before = MeasureStorage();
        MaintenanceReport Skip(string reason) =>
            new("Retention", false, true, before, before, watch.Elapsed, null, "Automatic retention removed nothing this time: " + reason);
        try
        {
            using var connection = Open();
            using var transaction = BeginImmediate(connection);
            var current = ReadRetentionAuthorization(connection, transaction);
            if (current.State == RetentionAuthorizationState.Invalid)
                return Skip($"the saved retention settings became invalid ({current.Reason}). Review and save retention settings in Snapshot manager.");
            if (!current.IsAuthorized)
                return Skip("it was turned off before removal started.");
            if (current.FormatVersion != authorization.FormatVersion ||
                current.Revision != authorization.Revision ||
                !string.Equals(current.Token, authorization.Token, StringComparison.Ordinal) ||
                current.Policy != authorization.Policy)
                return Skip("the retention settings changed after it planned. It runs again after the next scan.");
            var currentCutoff = nowUtc.ToUniversalTime().AddDays(-current.Policy.MaxAgeDays);
            if (currentCutoff != cutoff)
                return Skip("the retention cutoff changed after it planned. It runs again after the next scan.");
            var recheck = PlanRetention(connection, transaction, current.Policy, currentCutoff);
            if (!recheck.SnapshotIds.SequenceEqual(plan.SnapshotIds) ||
                !recheck.DependentComparisonIds.SequenceEqual(plan.DependentComparisonIds) ||
                recheck.Revision != plan.Revision)
                return Skip("snapshot history, protection or reports changed after it planned. It runs again after the next scan.");
            RemoveSnapshots(connection, transaction, recheck, cancellationToken);
            WriteSetting(connection, transaction, RetentionAppliedKey, Stamp(DateTimeOffset.UtcNow));
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return Skip("the database was busy. Nothing was changed; it runs again after the next scan.");
        }
        return new("Retention", true, true, before, MeasureStorage(), watch.Elapsed, null,
            $"Automatic retention removed {plan.SnapshotIds.Count:N0} snapshot(s) and {plan.DependentComparisonIds.Count:N0} dependent comparison report(s) " +
            "from stored history. Scanned files were not touched.");
    }

    public ComparisonCachePlan PlanComparisonCachePrune(DateTimeOffset? createdBeforeUtc, IEnumerable<long>? comparisonIds)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var ids = comparisonIds?.Distinct().ToArray();
        string where = ids is { Length: > 0 } ? $"id IN ({IdList(ids)})" : "1=1";
        var selected = ReadIds(connection, transaction, $"SELECT id, created_utc FROM comparisons WHERE {where} ORDER BY id;",
            reader => createdBeforeUtc is not { } cutoff || Parse(reader.GetString(1)) < cutoff);
        if (ids is { Length: > 0 } && selected.Count != ids.Length && createdBeforeUtc is null)
            throw new KeyNotFoundException("A selected comparison no longer exists.");
        string list = selected.Count == 0 ? "NULL" : IdList(selected);
        long changes = Count(connection, transaction, $"SELECT count(*) FROM comparison_changes WHERE comparison_id IN ({list});");
        long folders = Count(connection, transaction, $"SELECT count(*) FROM comparison_folder_summaries WHERE comparison_id IN ({list});");
        return new(selected, changes, folders, Revision(selected.Select(id => $"c{id}").Append($"{changes}|{folders}")));
    }

    public MaintenanceReport ApplyComparisonCachePrune(ComparisonCachePlan plan, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var before = MeasureStorage();
        using (var connection = Open())
        using (var transaction = BeginImmediate(connection))
        {
            string list = plan.ComparisonIds.Count == 0 ? "NULL" : IdList(plan.ComparisonIds);
            var present = ReadIds(connection, transaction, $"SELECT id FROM comparisons WHERE id IN ({list}) ORDER BY id;");
            long changes = Count(connection, transaction, $"SELECT count(*) FROM comparison_changes WHERE comparison_id IN ({list});");
            long folders = Count(connection, transaction, $"SELECT count(*) FROM comparison_folder_summaries WHERE comparison_id IN ({list});");
            if (Revision(present.Select(id => $"c{id}").Append($"{changes}|{folders}")) != plan.Revision)
                throw new InvalidOperationException("The selected comparison reports changed. Review the selection again.");
            DeleteComparisons(connection, transaction, present, cancellationToken);
            RequireNoForeignKeyViolations(connection, transaction);
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        return new("Clear comparison reports", true, true, before, MeasureStorage(), watch.Elapsed, null,
            $"Cleared {plan.ComparisonIds.Count:N0} cached comparison report(s). Snapshots were kept; compare again to regenerate them.");
    }

    public DatabaseStorage MeasureStorage()
    {
        long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
        long pageSize, pageCount, freePages;
        using (var connection = Open())
        {
            pageSize = Scalar(connection, "PRAGMA page_size;");
            pageCount = Scalar(connection, "PRAGMA page_count;");
            freePages = Scalar(connection, "PRAGMA freelist_count;");
        }
        return new(Size(DatabasePath), Size(DatabasePath + "-wal"), Size(DatabasePath + "-journal"), pageSize, pageCount, freePages);
    }

    public IReadOnlyList<string> IntegrityCheck()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        using var reader = command.ExecuteReader();
        var results = new List<string>();
        while (reader.Read())
            results.Add(reader.GetString(0));
        return results;
    }

    public IReadOnlyList<string> ForeignKeyCheck()
    {
        using var connection = Open();
        return ReadForeignKeyViolations(connection, null);
    }

    /// <summary>
    /// Writes a consistent copy with SQLite's online backup API, then verifies the copy's integrity,
    /// foreign keys and snapshot count. The live database file and its sidecars are never copied directly.
    /// A verified copy is recorded in this database's backup catalog; nothing older is removed.
    /// </summary>
    public string BackupTo(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(DatabasePath)}-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
        long snapshots;
        try
        {
            using var source = Open();
            using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
            destination.Open();
            ConfigureBackupDestination?.Invoke(destination);
            snapshots = Scalar(source, "SELECT count(*) FROM snapshots;");
            source.BackupDatabase(destination);
        }
        catch
        {
            // A write that fails part-way (for example a full disk) never leaves a partial file behind.
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        try
        {
            using var check = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            check.Open();
            check.CreateCollation("SC_ORDINAL_NOCASE", (a, b) => PathComparer.Instance.Compare(a, b));
            using (var integrity = check.CreateCommand())
            {
                integrity.CommandText = "PRAGMA integrity_check;";
                if (integrity.ExecuteScalar() as string != "ok")
                    throw new InvalidDataException("The backup failed its integrity check.");
            }
            if (ReadForeignKeyViolations(check, null).Count > 0 || Scalar(check, "SELECT count(*) FROM snapshots;") < snapshots)
                throw new InvalidDataException("The backup does not match the database.");
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
            throw;
        }
        RegisterBackup(path, DateTimeOffset.UtcNow);
        return path;
    }

    /// <summary>
    /// Compacts the database with VACUUM on a dedicated connection after a verified backup. It first
    /// checks the resolved path, that the folder is writable and that free space covers the backup and
    /// a full rewrite. It never deletes anything to make room, never removes older backups and refuses
    /// while other connections are busy. Old backups are pruned only by the separate reviewed action.
    /// </summary>
    public MaintenanceReport Compact(string backupDirectory, Func<string, long?> freeSpace, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var before = MeasureStorage();
        MaintenanceReport Refuse(string message, string? backup = null) =>
            new("Compact database", false, false, before, MeasureStorage(), watch.Elapsed, backup, message);

        string folder = Path.GetDirectoryName(DatabasePath)!;
        if (!File.Exists(DatabasePath) || (File.GetAttributes(DatabasePath) & FileAttributes.ReparsePoint) != 0)
            return Refuse("The database path does not resolve to a regular file. Nothing was changed.");
        try
        {
            string probe = Path.Combine(folder, $".storagechronicle-write-test-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, [0]);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse("The database folder is not writable. Nothing was changed. " + ex.Message);
        }
        long required = checked(before.TotalBytes * 3 + 64L * 1024 * 1024); // backup + rewrite + journal, with a margin
        long? databaseFree = freeSpace(folder);
        long? backupFree = freeSpace(Path.GetFullPath(backupDirectory));
        bool sameVolume = string.Equals(Path.GetPathRoot(folder), Path.GetPathRoot(Path.GetFullPath(backupDirectory)), StringComparison.OrdinalIgnoreCase);
        if (databaseFree is null || backupFree is null || databaseFree < (sameVolume ? required : before.TotalBytes * 2 + 64L * 1024 * 1024) ||
            (!sameVolume && backupFree < before.TotalBytes + 64L * 1024 * 1024))
            return Refuse($"Not enough free space to compact safely: about {required / 1048576d:N0} MiB is needed. Nothing was deleted to make room.");
        cancellationToken.ThrowIfCancellationRequested();

        string backup;
        try { backup = BackupTo(backupDirectory); }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Refuse("The backup could not be created and verified, so compaction did not start. " + ex.Message);
        }
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var connection = Open();
            ConfigureVacuumConnection?.Invoke(connection);
            Execute(connection, null, "VACUUM;");
        }
        catch (SqliteException ex)
        {
            return Refuse($"Compaction did not complete ({ex.SqliteErrorCode switch { 5 or 6 => "the database is busy; close other StorageChronicle windows and try again", 13 => "the disk is full", _ => ex.Message }}). " +
                "The database is unchanged and a verified backup was kept.", backup);
        }
        var after = MeasureStorage();
        var integrity = IntegrityCheck();
        if (integrity.Count != 1 || integrity[0] != "ok" || ForeignKeyCheck().Count > 0)
            return new("Compact database", true, false, before, after, watch.Elapsed, backup,
                "Compaction finished but the database failed its checks. Restore the verified backup.");
        long backupBytes = File.Exists(backup) ? new FileInfo(backup).Length : 0;
        return new("Compact database", true, true, before, after, watch.Elapsed, backup,
            $"Compacted the database from {before.TotalBytes / 1048576d:N1} MiB to {after.TotalBytes / 1048576d:N1} MiB in {watch.Elapsed.TotalSeconds:N1} s. " +
            $"The verified backup ({backupBytes / 1048576d:N1} MiB) was kept, so the database and this backup together use " +
            $"{(after.TotalBytes + backupBytes) / 1048576d:N1} MiB. No older backup was removed.");
    }

    private SqliteTransaction BeginImmediate(SqliteConnection connection) => connection.BeginTransaction(deferred: false);

    private static void DeleteComparisons(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyCollection<long> comparisonIds,
        CancellationToken cancellationToken)
    {
        if (comparisonIds.Count == 0)
            return;
        string list = IdList(comparisonIds);
        DeleteBatches(connection, transaction, "comparison_folder_summaries", $"comparison_id IN ({list})", cancellationToken);
        Execute(connection, transaction, $"DELETE FROM comparison_folder_summary_runs WHERE comparison_id IN ({list});");
        DeleteBatches(connection, transaction, "comparison_changes", $"comparison_id IN ({list})", cancellationToken);
        Execute(connection, transaction, $"DELETE FROM comparisons WHERE id IN ({list});");
    }

    private static void DeleteBatches(SqliteConnection connection, SqliteTransaction transaction, string table, string where,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table} WHERE rowid IN (SELECT rowid FROM {table} WHERE {where} LIMIT {DeleteBatch});";
            if (command.ExecuteNonQuery() < DeleteBatch)
                return;
        }
    }

    private static void RequireNoForeignKeyViolations(SqliteConnection connection, SqliteTransaction transaction)
    {
        var violations = ReadForeignKeyViolations(connection, transaction);
        if (violations.Count > 0)
            throw new InvalidDataException("The removal would leave orphaned rows (" + violations[0] + "). Nothing was changed.");
    }

    private static List<string> ReadForeignKeyViolations(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA foreign_key_check;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add($"{reader.GetValue(0)} row {reader.GetValue(1)} -> {reader.GetValue(2)}");
        return rows;
    }

    private static void RequireSnapshots(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyCollection<long> ids)
    {
        var found = ReadIds(connection, transaction, $"SELECT id FROM snapshots WHERE id IN ({IdList(ids)});").ToHashSet();
        var missing = ids.Where(id => !found.Contains(id)).ToArray();
        if (missing.Length > 0)
            throw new KeyNotFoundException($"Snapshot #{string.Join(", #", missing)} does not exist.");
    }

    private static List<long> ReadIds(SqliteConnection connection, SqliteTransaction transaction, string sql,
        Func<SqliteDataReader, bool>? keep = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
            if (keep is null || keep(reader))
                ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static long Count(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // IDs are typed longs, never user text, so they are safe to inline.
    private static string IdList(IEnumerable<long> ids) => string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));

    private static string Revision(IEnumerable<string> parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
}
