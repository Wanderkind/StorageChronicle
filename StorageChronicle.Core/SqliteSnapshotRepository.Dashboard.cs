using System.Globalization;
using Microsoft.Data.Sqlite;

namespace StorageChronicle.Core;

/// <summary>The latest two snapshots of one scan root and any stored comparison with folder summaries.</summary>
public sealed record ComparablePair(string RootPath, string VolumeRoot, long BaselineId, DateTimeOffset BaselineUtc, long CurrentId,
    DateTimeOffset CurrentUtc, long? ComparisonId, bool HasFolderSummary, int BaselineErrors, int CurrentErrors);

public sealed partial class SqliteSnapshotRepository
{
    private static void EnsureDashboardSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS volume_measurements (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                volume_root TEXT NOT NULL,
                observed_utc TEXT NOT NULL,
                free_bytes INTEGER NULL,
                capacity_bytes INTEGER NULL,
                source TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_volume_measurements_time ON volume_measurements(volume_root, observed_utc);
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Records an explicit free-space reading and returns it as stored, with its row identity
    /// ("m:&lt;row&gt;"). The insert is committed when this returns.
    /// </summary>
    public VolumeMeasurement RecordVolumeMeasurement(VolumeMeasurement measurement)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO volume_measurements (volume_root, observed_utc, free_bytes, capacity_bytes, source)
            VALUES ($volume, $time, $free, $capacity, $source);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$volume", measurement.VolumeRoot);
        command.Parameters.AddWithValue("$time", Stamp(measurement.ObservedUtc));
        command.Parameters.AddWithValue("$free", DbValue(measurement.FreeBytes));
        command.Parameters.AddWithValue("$capacity", DbValue(measurement.CapacityBytes));
        command.Parameters.AddWithValue("$source", measurement.Source);
        long row = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        return measurement with { ObservedUtc = measurement.ObservedUtc.ToUniversalTime(), SampleId = "m:" + row.ToString(CultureInfo.InvariantCulture) };
    }

    /// <summary>
    /// Every stored, time-stamped free-space reading: each snapshot's free space at its start and end,
    /// plus explicit readings. Nothing is inferred from file sizes.
    /// </summary>
    public IReadOnlyList<VolumeMeasurement> ListVolumeMeasurements(int limit = 2000)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT volume_root, started_utc, free_bytes_before, volume_capacity_bytes, 'Snapshot #' || id || ' start', 's:' || id || ':start', 0, id FROM snapshots
            UNION ALL
            SELECT volume_root, finished_utc, free_bytes_after, volume_capacity_bytes, 'Snapshot #' || id || ' end', 's:' || id || ':end', 1, id FROM snapshots
            UNION ALL
            SELECT volume_root, observed_utc, free_bytes, capacity_bytes, source, 'm:' || id, 2, id FROM volume_measurements
            ORDER BY 2 DESC, 7 DESC, 8 DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var results = new List<VolumeMeasurement>();
        while (reader.Read())
            results.Add(new(reader.GetString(0), Parse(reader.GetString(1)), ReadNullableInt64(reader, 2), ReadNullableInt64(reader, 3), reader.GetString(4),
                reader.GetString(5)));
        // Stored text sorts chronologically only when every timestamp has the same shape, so order the parsed times.
        results.Sort(FreeSpaceHistory.Compare);
        return results;
    }

    /// <summary>The latest comparable pair per scan root (same root, so the same volume), newest root first.</summary>
    public IReadOnlyList<ComparablePair> LatestComparablePairs()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, root_path, volume_root, started_utc,
                   (SELECT count(*) FROM snapshot_issues i WHERE i.snapshot_id=s.id AND i.severity=2)
            FROM snapshots s ORDER BY id DESC LIMIT 500;
            """;
        var rows = new List<(long Id, string Root, string Volume, DateTimeOffset Started, int Errors)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Parse(reader.GetString(3)), checked((int)reader.GetInt64(4))));
        }
        var pairs = new List<ComparablePair>();
        foreach (var group in rows.GroupBy(row => row.Root, PathComparer.Instance))
        {
            var latest = group.OrderByDescending(row => row.Id).Take(2).ToList();
            if (latest.Count < 2)
                continue;
            var (current, baseline) = (latest[0], latest[1]);
            using var find = connection.CreateCommand();
            find.CommandText = """
                SELECT c.id, EXISTS (SELECT 1 FROM comparison_folder_summary_runs r WHERE r.comparison_id=c.id)
                FROM comparisons c WHERE c.baseline_id=$b AND c.current_id=$c ORDER BY c.id DESC LIMIT 1;
                """;
            find.Parameters.AddWithValue("$b", baseline.Id);
            find.Parameters.AddWithValue("$c", current.Id);
            using var reader = find.ExecuteReader();
            long? comparison = null;
            bool folders = false;
            if (reader.Read())
            {
                comparison = reader.GetInt64(0);
                folders = reader.GetInt64(1) != 0;
            }
            pairs.Add(new(group.Key, current.Volume, baseline.Id, baseline.Started, current.Id, current.Started, comparison, folders,
                baseline.Errors, current.Errors));
        }
        return pairs.OrderByDescending(pair => pair.CurrentId).ToList();
    }

    public SnapshotSummary? LatestSnapshot() => List(1).FirstOrDefault();
}
