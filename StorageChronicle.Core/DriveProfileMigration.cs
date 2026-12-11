using System.Text.Json;

namespace StorageChronicle.Core;

/// <summary>The effective settings of one legacy drive, read through the existing adapters.</summary>
public sealed record EffectiveDriveSettings(string Drive, string Thresholds, string Rules, string Schedule, string Checkpoint);

public enum MigrationStatus { AlreadyCurrent, Migrated, Failed }

public sealed record DriveMigrationResult(MigrationStatus Status, DriveProfileSet? Profiles, string Message, string? BackupDirectory,
    IReadOnlyList<EffectiveDriveSettings> Before, IReadOnlyList<EffectiveDriveSettings> After);

/// <summary>
/// Creates drives.json from an existing preview.7 (or older) configuration without changing any
/// existing setting. System and Data keep reading settings.json, priorities.json,
/// data-drive-cleanup.json and their registry schedule values through adapters, so their effective
/// permissions, order, thresholds, timing and enabled state cannot change. The originals are backed
/// up first, the new file is written to a staging file and moved into place atomically, and the
/// effective settings are compared before and after. Running it again changes nothing.
/// </summary>
public static class DriveProfileMigration
{
    public const string MigratedFrom = "preview.7-legacy-files";

    public static IReadOnlyList<EffectiveDriveSettings> ReadEffective(string configurationDirectory, string engineDirectory,
        IReadOnlyDictionary<string, object?> registry)
    {
        string Describe(Func<string> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return "invalid: " + ex.GetType().Name; // still invalid, so still paused, after migration
            }
        }
        string Value(string name) => registry.TryGetValue(name, out var value) && value is not null
            ? $"{value.GetType().Name}:{value}" : "absent";

        var system = new EffectiveDriveSettings("System",
            Describe(() => DiskJanitorSettings.Read(engineDirectory) is var s ? $"{s.UrgentGiB}/{s.PreventiveGiB}/{s.TargetGiB}" : ""),
            Describe(() => DiskJanitorPriorities.Token(DiskJanitorPriorities.Read(configurationDirectory))),
            Value("SystemSchedule"), Value("SystemLastAutomaticCheck"));
        var data = new EffectiveDriveSettings("Data",
            Describe(() => DiskJanitorDataPlan.Load(configurationDirectory) is var p ? $"{p.Plan.UrgentGiB}/{p.Plan.PreventiveGiB}/{p.Plan.TargetGiB}" : ""),
            Describe(() => DiskJanitorDataPlan.Load(configurationDirectory).Revision ?? "absent"),
            Value("DataSchedule"), Value("DataLastAutomaticCheck"));
        return [system, data];
    }

    public static DriveMigrationResult Migrate(string configurationDirectory, string engineDirectory,
        IReadOnlyDictionary<string, object?> registry, string systemMount, string? systemVolumeId, string? dataVolumeId, DateTimeOffset now)
    {
        var before = ReadEffective(configurationDirectory, engineDirectory, registry);
        DriveProfileSet? existing;
        try { existing = DriveProfileSet.Load(configurationDirectory); }
        catch (InvalidDataException ex)
        {
            // Never replace an unreadable file: it may hold enrolled drives. They stay paused until restored.
            return new(MigrationStatus.Failed, null, ex.Message + " Restore drives.json.bak or re-enroll the drives.", null, before, before);
        }
        if (existing is not null)
            return new(MigrationStatus.AlreadyCurrent, existing, "Drive profiles are current.", null, before, before);

        Directory.CreateDirectory(configurationDirectory);
        foreach (var stale in new DirectoryInfo(configurationDirectory).EnumerateFiles(DriveProfileSet.FileName + ".staging-*"))
            stale.Delete(); // an interrupted migration never became current

        string backup = Path.Combine(configurationDirectory, "migration-backup-" + now.UtcDateTime.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(backup);
        foreach (var (folder, name) in new[] { (engineDirectory, "settings.json"), (configurationDirectory, "priorities.json"),
                     (configurationDirectory, "data-drive-cleanup.json") })
        {
            string source = Path.Combine(folder, name);
            if (File.Exists(source) && (File.GetAttributes(source) & FileAttributes.ReparsePoint) == 0)
                File.Copy(source, Path.Combine(backup, name), overwrite: false);
        }
        File.WriteAllText(Path.Combine(backup, "registry-values.json"), JsonSerializer.Serialize(
            registry.ToDictionary(pair => pair.Key, pair => pair.Value?.ToString()), new JsonSerializerOptions { WriteIndented = true }));

        var set = new DriveProfileSet(DriveProfileSet.CurrentVersion, MigratedFrom,
        [
            new DriveProfile("System", DriveRole.System, systemVolumeId, systemMount.TrimEnd('\\'), systemMount.ToUpperInvariant(), now),
            new DriveProfile("Data", DriveRole.Data, dataVolumeId, "D:", @"D:\", now)
        ]);
        set.Validate();
        string staging = Path.Combine(configurationDirectory, $"{DriveProfileSet.FileName}.staging-{Guid.NewGuid():N}");
        string target = Path.Combine(configurationDirectory, DriveProfileSet.FileName);
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(set, DriveProfileSet.Options));
            var check = JsonSerializer.Deserialize<DriveProfileSet>(File.ReadAllText(staging), DriveProfileSet.Options)!;
            check.Validate();
            File.Move(staging, target, overwrite: false); // another app instance may have finished first
        }
        catch (IOException) when (File.Exists(target))
        {
            File.Delete(staging);
            return new(MigrationStatus.AlreadyCurrent, DriveProfileSet.Load(configurationDirectory), "Drive profiles are current.", null, before, before);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }

        var after = ReadEffective(configurationDirectory, engineDirectory, registry);
        if (!before.SequenceEqual(after))
        {
            File.Delete(target); // keep the last verified state
            return new(MigrationStatus.Failed, null, "Settings changed during migration. Nothing was migrated; try again.", backup, before, after);
        }
        return new(MigrationStatus.Migrated, set, "Drive profiles created. Existing settings, priorities and schedules were kept unchanged.",
            backup, before, after);
    }

    /// <summary>
    /// Enrolls a supported volume as an Extra drive. It starts with no approved candidates, standard
    /// thresholds and automatic checks off. A different volume that later uses the same letter is a
    /// different profile and inherits nothing.
    /// </summary>
    public static (DriveProfileSet Profiles, DriveProfile Profile, DiskJanitorDataPlan Rules) Enroll(
        DriveProfileSet set, VolumeCandidate candidate, string displayName, DateTimeOffset now)
    {
        if (!candidate.Supported || candidate.VolumeId is null)
            throw new InvalidOperationException(candidate.Reason);
        if (set.Profiles.Any(profile => profile.VolumeId == candidate.VolumeId))
            throw new InvalidOperationException("This volume is already enrolled.");
        if (candidate.Mount.Equals(@"D:\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("D: has its own tab. Use it to manage this drive.");
        string name = string.IsNullOrWhiteSpace(displayName) ? candidate.Mount.TrimEnd('\\') : displayName.Trim();
        if (name.Length > 80) name = name[..80];
        var profile = new DriveProfile(DriveProfile.KeyFor(candidate.VolumeId), DriveRole.Extra, candidate.VolumeId, name,
            candidate.Mount.ToUpperInvariant(), now);
        var next = set with { Profiles = [.. set.Profiles, profile] };
        next.Validate();
        return (next, profile, DiskJanitorDataPlan.EmptyFor(profile.Mount));
    }
}
