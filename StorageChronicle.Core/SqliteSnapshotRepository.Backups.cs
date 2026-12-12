using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace StorageChronicle.Core;

public enum BackupStatus
{
    /// <summary>The cataloged file is in place with the recorded identity.</summary>
    Verified,
    /// <summary>The cataloged file is gone.</summary>
    Missing,
    /// <summary>A different file, or changed contents, sits at the cataloged location.</summary>
    Changed,
    /// <summary>The location is a link, resolves elsewhere or cannot be inspected.</summary>
    Unsafe
}

/// <summary>A backup this database created and verified, as recorded in its private catalog.</summary>
public sealed record ManagedBackup(string BackupId, string Path, long SizeBytes, DateTimeOffset VerifiedUtc, BackupStatus Status, string? Problem);

/// <summary>
/// An exact, reviewed list of managed backups to delete. The newest verified backup is always kept,
/// files the catalog does not own are never listed, and the plan is rechecked before anything is removed.
/// </summary>
public sealed record BackupPrunePlan(
    string BackupDirectory,
    int Keep,
    IReadOnlyList<ManagedBackup> Candidates,
    ManagedBackup? NewestRetained,
    int RetainedCount,
    IReadOnlyList<ManagedBackup> Unavailable,
    long TotalBytes,
    string Revision);

/// <summary>
/// Backup ownership. Every backup the app writes and verifies is recorded in a private catalog in the
/// source database, bound to the database identity and path, the canonical backup location, the
/// volume and file identity, the verification time and a SHA-256 fingerprint. Files are never adopted
/// by name, prefix or age: legacy, copied, unknown and ambiguous files stay unmanaged and untouched.
/// Pruning is a separate, explicitly reviewed action; compaction never deletes backups.
/// </summary>
public sealed partial class SqliteSnapshotRepository
{
    public const int MaximumBackupKeepCount = 100;
    private const string DatabaseIdKey = "database.id";
    private const string BackupKeepKey = "backups.keep";

    /// <summary>Test hook: runs after a backup is verified and before it is recorded in the catalog.</summary>
    internal Action<string>? BeforeBackupRegistration { get; set; }

    private static void EnsureBackupCatalogSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS backup_catalog (
                backup_id TEXT PRIMARY KEY,
                database_id TEXT NOT NULL,
                source_path TEXT NOT NULL,
                backup_path TEXT NOT NULL,
                volume_serial INTEGER NOT NULL,
                file_index TEXT NOT NULL,
                size_bytes INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                verified_utc TEXT NOT NULL
            );
            INSERT OR IGNORE INTO maintenance_settings (key, value) VALUES ('database.id', lower(hex(randomblob(16))));
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>A stable identifier persisted in this database. Copies carry it, so ownership also checks the path.</summary>
    public string DatabaseId
    {
        get
        {
            using var connection = Open();
            return ReadSetting(connection, null, DatabaseIdKey) ?? throw new InvalidDataException("The database has no identity.");
        }
    }

    /// <summary>How many recent verified backups a prune review proposes to keep, or null when pruning is off.</summary>
    public int? ReadBackupKeepCount()
    {
        using var connection = Open();
        string? text = ReadSetting(connection, null, BackupKeepKey);
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int keep) && IsValidKeep(keep) ? keep : null;
    }

    /// <summary>Saves the keep count used to propose candidates. Saving never deletes anything.</summary>
    public void SaveBackupKeepCount(int? keep)
    {
        if (keep is { } value && !IsValidKeep(value))
            throw new ArgumentOutOfRangeException(nameof(keep), $"Keep from 1 to {MaximumBackupKeepCount} verified backups.");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = keep is null
            ? "DELETE FROM maintenance_settings WHERE key=$k;"
            : "INSERT INTO maintenance_settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
        command.Parameters.AddWithValue("$k", BackupKeepKey);
        command.Parameters.AddWithValue("$v", keep?.ToString(CultureInfo.InvariantCulture) ?? "");
        command.ExecuteNonQuery();
    }

    private static bool IsValidKeep(int keep) => keep is >= 1 and <= MaximumBackupKeepCount;

    /// <summary>Managed backups in a folder, newest first, with their current state. Unmanaged files are not listed.</summary>
    public IReadOnlyList<ManagedBackup> ListManagedBackups(string backupDirectory)
    {
        using var connection = Open();
        return ReadCatalog(connection, null, CanonicalDirectory(backupDirectory))
            .Select(row => Evaluate(row, fingerprint: false, CancellationToken.None)).ToList();
    }

    /// <summary>Proposes the managed backups beyond the newest <paramref name="keep"/> verified ones. Nothing is deleted.</summary>
    public BackupPrunePlan PlanBackupPrune(string backupDirectory, int keep)
    {
        if (!IsValidKeep(keep))
            throw new ArgumentOutOfRangeException(nameof(keep), $"Keep from 1 to {MaximumBackupKeepCount} verified backups.");
        using var connection = Open();
        return BuildBackupPlan(connection, null, CanonicalDirectory(backupDirectory), keep);
    }

    /// <summary>
    /// Deletes exactly the reviewed backups. Under the write lock the catalog, database identity and
    /// plan are rechecked, and the newest retained backup must still verify. Each file is then opened
    /// without following links, its location, identity and fingerprint are checked through that
    /// handle, and only then is it deleted through the same handle. The first problem stops the action.
    /// </summary>
    public MaintenanceReport ApplyBackupPrune(BackupPrunePlan plan, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        var before = MeasureStorage();
        int removed = 0;
        long removedBytes = 0;
        string? stopped = null;
        using (var connection = Open())
        using (var transaction = BeginImmediate(connection))
        {
            var current = BuildBackupPlan(connection, transaction, plan.BackupDirectory, plan.Keep);
            if (current.Revision != plan.Revision)
                throw new InvalidOperationException("The backups changed since they were reviewed. Nothing was deleted; review them again.");
            if (current.NewestRetained is not { } newest ||
                Evaluate(ReadCatalogRow(connection, transaction, newest.BackupId)!, fingerprint: true, cancellationToken).Status != BackupStatus.Verified)
                throw new InvalidOperationException("The newest backup no longer verifies, so no older backup was deleted.");

            foreach (var candidate in current.Candidates)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    stopped = "Cancelled.";
                    break;
                }
                var row = ReadCatalogRow(connection, transaction, candidate.BackupId);
                if (row is null)
                {
                    stopped = $"{Path.GetFileName(candidate.Path)} is no longer in the catalog.";
                    break;
                }
                try
                {
                    using var handle = BackupFiles.Open(row.BackupPath, forDelete: true);
                    if (Problem(row, BackupFiles.Observe(handle)) is { } problem)
                        throw new InvalidDataException(problem);
                    if (BackupFiles.Fingerprint(handle, cancellationToken) != row.Sha256)
                        throw new InvalidDataException("its contents changed after it was verified");
                    BackupFiles.MarkForDeletion(handle);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
                {
                    stopped = ex is OperationCanceledException ? "Cancelled." : $"{Path.GetFileName(row.BackupPath)} was kept: {ex.Message}";
                    break;
                }
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "DELETE FROM backup_catalog WHERE backup_id=$id;";
                    command.Parameters.AddWithValue("$id", row.BackupId);
                    command.ExecuteNonQuery();
                }
                removed++;
                removedBytes += row.SizeBytes;
            }
            transaction.Commit();
        }
        string summary = $"Deleted {removed:N0} of {plan.Candidates.Count:N0} reviewed backup(s), {removedBytes / 1048576d:N1} MiB. " +
            $"Kept the newest verified backup {Path.GetFileName(plan.NewestRetained!.Path)}.";
        return new("Remove old backups", removed > 0, stopped is null, before, MeasureStorage(), watch.Elapsed, null,
            stopped is null ? summary : $"Stopped: {stopped} {summary} Nothing else was deleted; review again.");
    }

    private sealed record CatalogRow(string BackupId, string BackupPath, uint VolumeSerial, string FileIndex, long SizeBytes, string Sha256, DateTimeOffset VerifiedUtc);

    private BackupPrunePlan BuildBackupPlan(SqliteConnection connection, SqliteTransaction? transaction, string directory, int keep)
    {
        var evaluated = ReadCatalog(connection, transaction, directory)
            .Select(row => (Row: row, Backup: Evaluate(row, fingerprint: false, CancellationToken.None))).ToList();
        var verified = evaluated.Where(item => item.Backup.Status == BackupStatus.Verified).ToList();
        // Oldest first, so a stop part-way always leaves the newer recovery points.
        var candidates = verified.Skip(keep).Select(item => item.Backup).Reverse().ToList();
        var newest = verified.Select(item => item.Backup).FirstOrDefault();
        string revision = Revision(new[] { ReadSetting(connection, transaction, DatabaseIdKey) ?? "", DatabasePath, directory,
                keep.ToString(CultureInfo.InvariantCulture), "newest:" + newest?.BackupId }
            .Concat(verified.Skip(keep).Select(item => $"{item.Row.BackupId}|{item.Row.BackupPath}|{item.Row.VolumeSerial}|{item.Row.FileIndex}|{item.Row.SizeBytes}|{item.Row.Sha256}")));
        return new(directory, keep, candidates, newest, Math.Min(keep, verified.Count),
            evaluated.Where(item => item.Backup.Status != BackupStatus.Verified).Select(item => item.Backup).ToList(),
            candidates.Sum(item => item.SizeBytes), revision);
    }

    /// <summary>Catalog rows owned by this database at this path and in this folder, newest first.</summary>
    private List<CatalogRow> ReadCatalog(SqliteConnection connection, SqliteTransaction? transaction, string directory)
    {
        string? databaseId = ReadSetting(connection, transaction, DatabaseIdKey);
        if (databaseId is null || !TableExists(connection, transaction, "backup_catalog"))
            return [];
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT backup_id, backup_path, volume_serial, file_index, size_bytes, sha256, verified_utc, source_path
            FROM backup_catalog WHERE database_id=$db ORDER BY verified_utc DESC, backup_id DESC;
            """;
        command.Parameters.AddWithValue("$db", databaseId);
        using var reader = command.ExecuteReader();
        var rows = new List<CatalogRow>();
        while (reader.Read())
        {
            var row = ReadRow(reader);
            if (string.Equals(reader.GetString(7), DatabasePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(row.BackupPath), directory, StringComparison.OrdinalIgnoreCase))
                rows.Add(row);
        }
        return rows;
    }

    private CatalogRow? ReadCatalogRow(SqliteConnection connection, SqliteTransaction transaction, string backupId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT backup_id, backup_path, volume_serial, file_index, size_bytes, sha256, verified_utc
            FROM backup_catalog WHERE backup_id=$id AND database_id=$db;
            """;
        command.Parameters.AddWithValue("$id", backupId);
        command.Parameters.AddWithValue("$db", ReadSetting(connection, transaction, DatabaseIdKey) ?? "");
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    private static CatalogRow ReadRow(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), checked((uint)reader.GetInt64(2)), reader.GetString(3),
            reader.GetInt64(4), reader.GetString(5), Parse(reader.GetString(6)));

    private static ManagedBackup Evaluate(CatalogRow row, bool fingerprint, CancellationToken cancellationToken)
    {
        ManagedBackup Result(BackupStatus status, string? problem) =>
            new(row.BackupId, row.BackupPath, row.SizeBytes, row.VerifiedUtc, status, problem);
        try
        {
            using var handle = BackupFiles.Open(row.BackupPath, forDelete: false);
            var identity = BackupFiles.Observe(handle);
            if (identity.IsReparsePoint || identity.Links != 1 || !SamePath(identity.FinalPath, row.BackupPath))
                return Result(BackupStatus.Unsafe, Problem(row, identity));
            if (Problem(row, identity) is { } changed)
                return Result(BackupStatus.Changed, changed);
            if (fingerprint && BackupFiles.Fingerprint(handle, cancellationToken) != row.Sha256)
                return Result(BackupStatus.Changed, "its contents changed after it was verified");
            return Result(BackupStatus.Verified, null);
        }
        catch (FileNotFoundException) { return Result(BackupStatus.Missing, "the file no longer exists"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result(BackupStatus.Unsafe, ex.Message); }
    }

    private static string? Problem(CatalogRow row, BackupFileIdentity identity)
    {
        if (identity.IsReparsePoint)
            return "it is a link or reparse point";
        if (identity.Links != 1)
            return "it has other hard links";
        if (!SamePath(identity.FinalPath, row.BackupPath))
            return "its location now resolves elsewhere";
        if (identity.VolumeSerial != row.VolumeSerial || identity.FileIndex != row.FileIndex)
            return "a different file now has its name";
        if (identity.SizeBytes != row.SizeBytes)
            return "its size changed after it was verified";
        return null;
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string CanonicalDirectory(string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    /// <summary>Records a verified backup. Any failure leaves the file unmanaged rather than guessing.</summary>
    private void RegisterBackup(string path, DateTimeOffset verifiedUtc)
    {
        BeforeBackupRegistration?.Invoke(path);
        try
        {
            var (identity, fingerprint) = BackupFiles.Describe(path, CancellationToken.None);
            if (identity.IsReparsePoint || identity.Links != 1 || !SamePath(identity.FinalPath, Path.GetFullPath(path)))
                return;
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO backup_catalog (backup_id, database_id, source_path, backup_path, volume_serial, file_index, size_bytes, sha256, verified_utc)
                SELECT $id, value, $source, $path, $volume, $index, $size, $sha, $verified FROM maintenance_settings WHERE key='database.id';
                """;
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$source", DatabasePath);
            command.Parameters.AddWithValue("$path", identity.FinalPath);
            command.Parameters.AddWithValue("$volume", (long)identity.VolumeSerial);
            command.Parameters.AddWithValue("$index", identity.FileIndex);
            command.Parameters.AddWithValue("$size", identity.SizeBytes);
            command.Parameters.AddWithValue("$sha", fingerprint);
            command.Parameters.AddWithValue("$verified", Stamp(verifiedUtc));
            command.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or PlatformNotSupportedException)
        {
            // The backup is valid but unmanaged; it is reported and never pruned.
        }
    }

    private static string? ReadSetting(SqliteConnection connection, SqliteTransaction? transaction, string key)
    {
        if (!TableExists(connection, transaction, "maintenance_settings"))
            return null;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM maintenance_settings WHERE key=$k;";
        command.Parameters.AddWithValue("$k", key);
        return command.ExecuteScalar() as string;
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction? transaction, string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$t;";
        command.Parameters.AddWithValue("$t", table);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }
}
