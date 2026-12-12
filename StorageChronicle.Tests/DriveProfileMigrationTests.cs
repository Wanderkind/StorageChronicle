using System.Security.Cryptography;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DriveProfileMigrationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sc-profiles-");
    private string Config => Path.Combine(_root.FullName, "config");
    private string Engine => Path.Combine(_root.FullName, "engine");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-12T05:53:00Z");
    private const string SystemVolume = @"\\?\Volume{00000000-0000-0000-0000-00000000000c}\|0000000c|NTFS";

    public DriveProfileMigrationTests()
    {
        Directory.CreateDirectory(Config);
        Directory.CreateDirectory(Engine);
    }

    public void Dispose() => _root.Delete(true);

    /// <summary>A synthetic preview.7 profile: two disabled 480-minute schedules, independent lists and thresholds.</summary>
    private Dictionary<string, object?> Preview7()
    {
        new DiskJanitorSettings(9, 16, 24).Save(Engine);
        DiskJanitorPriorities.Save(Config, [DiskJanitorPriorities.Defaults[3], DiskJanitorPriorities.Defaults[0]]);
        File.WriteAllText(Path.Combine(Config, "data-drive-cleanup.json"), $$"""
            {"version":3,"volumeIdentity":"{{new string('a', 64)}}","groups":[{"path":"D:\\old.iso","kind":"exact","folderIdentity":null,
            "files":[{"path":"D:\\old.iso","identity":"{{new string('b', 40)}}","written":120,"length":5}]}],"triggerGiB":6,"targetGiB":30,"preventiveTriggerGiB":12}
            """);
        return new()
        {
            ["SystemSchedule"] = "0:480", ["DataSchedule"] = "0:480",
            ["SystemLastAutomaticCheck"] = 134000000000000000L, ["DataLastAutomaticCheck"] = 134000000000000001L,
            ["InstallDirectory"] = Engine, ["ScheduleVersion"] = 1
        };
    }

    private string Fingerprint() => string.Join("|", new[] { Path.Combine(Engine, "settings.json"), Path.Combine(Config, "priorities.json"),
            Path.Combine(Config, "data-drive-cleanup.json") }
        .Select(path => File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "absent"));

    private DriveMigrationResult Migrate(IReadOnlyDictionary<string, object?> registry) =>
        DriveProfileMigration.Migrate(Config, Engine, registry, @"C:\", SystemVolume, null, Now);

    [Fact]
    public void Preview7ProfileKeepsEffectiveSettingsAndFiles()
    {
        var registry = Preview7();
        string fingerprint = Fingerprint();
        var registryBefore = registry.ToDictionary();

        var result = Migrate(registry);

        Assert.Equal(MigrationStatus.Migrated, result.Status);
        Assert.Equal(result.Before, result.After);
        Assert.Equal(fingerprint, Fingerprint());
        Assert.Equal(registryBefore, registry); // migration never writes schedules or checkpoints
        Assert.Equal("Object:0:480", "Object:" + registry["SystemSchedule"]);
        Assert.Contains(result.Before, drive => drive.Drive == "System" && drive.Thresholds == "9/16/24" && drive.Rules == "gradle,installer-temp");
        Assert.Contains(result.Before, drive => drive.Drive == "Data" && drive.Thresholds == "6/12/30");
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "priorities.json")));
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "registry-values.json")));
        var profiles = DriveProfileSet.Load(Config)!;
        Assert.Equal(["System", "Data"], profiles.Profiles.Select(profile => profile.Key));
        Assert.Equal(DriveProfileMigration.MigratedFrom, profiles.MigratedFrom);
    }

    [Fact]
    public void MigratingTwiceChangesNothing()
    {
        var registry = Preview7();
        Migrate(registry);
        string profiles = File.ReadAllText(Path.Combine(Config, DriveProfileSet.FileName));
        int backups = Directory.GetDirectories(Config, "migration-backup-*").Length;
        var again = Migrate(registry);
        Assert.Equal(MigrationStatus.AlreadyCurrent, again.Status);
        Assert.Equal(profiles, File.ReadAllText(Path.Combine(Config, DriveProfileSet.FileName)));
        Assert.Equal(backups, Directory.GetDirectories(Config, "migration-backup-*").Length);
    }

    [Fact]
    public void CleanInstallCreatesNeutralProfilesWithoutEnablingAnything()
    {
        var registry = new Dictionary<string, object?>();
        var result = Migrate(registry);
        Assert.Equal(MigrationStatus.Migrated, result.Status);
        Assert.Empty(registry);
        Assert.Equal(DiskJanitorPriorities.Defaults, DiskJanitorPriorities.Read(Config)); // built-in order preserved
        Assert.False(File.Exists(Path.Combine(Config, "priorities.json")));
        Assert.False(File.Exists(Path.Combine(Config, "data-drive-cleanup.json")));
    }

    [Fact]
    public void OlderAndCorruptSettingsStayAsTheyWere()
    {
        File.WriteAllText(Path.Combine(Engine, "settings.json"), "{\"urgentGiB\":8}");
        File.WriteAllText(Path.Combine(Config, "priorities.json"), "[]");
        File.WriteAllText(Path.Combine(Config, "data-drive-cleanup.json"), $$"""
            {"version":1,"volumeIdentity":null,"groups":[]}
            """);
        var result = Migrate(new Dictionary<string, object?> { ["DataSchedule"] = "1:30" });
        Assert.Equal(MigrationStatus.Migrated, result.Status);
        var system = result.After.Single(drive => drive.Drive == "System");
        Assert.StartsWith("invalid", system.Thresholds); // still invalid, so still paused
        Assert.Equal("none", system.Rules);              // an empty saved list is never replaced by defaults
        Assert.Equal("8/8/20", result.After.Single(drive => drive.Drive == "Data").Thresholds); // urgent-only stays urgent-only
        Assert.Equal(result.Before, result.After);
    }

    [Fact]
    public void CorruptProfilesAreNeverOverwritten()
    {
        string path = Path.Combine(Config, DriveProfileSet.FileName);
        File.WriteAllText(path, "{not json");
        var result = Migrate(Preview7());
        Assert.Equal(MigrationStatus.Failed, result.Status);
        Assert.Equal("{not json", File.ReadAllText(path));
    }

    [Fact]
    public void InterruptedMigrationIsRedoneFromScratch()
    {
        File.WriteAllText(Path.Combine(Config, DriveProfileSet.FileName + ".staging-0123"), "{\"version\":1,\"profiles\":[");
        var result = Migrate(Preview7());
        Assert.Equal(MigrationStatus.Migrated, result.Status);
        Assert.Empty(Directory.GetFiles(Config, DriveProfileSet.FileName + ".staging-*"));
    }

    [Fact]
    public void RollbackRestoresLegacyBehavior()
    {
        var registry = Preview7();
        var migrated = Migrate(registry);
        File.Delete(Path.Combine(Config, DriveProfileSet.FileName));
        Assert.Equal(migrated.Before, DriveProfileMigration.ReadEffective(Config, Engine, registry));
    }

    [Fact]
    public void NewDrivesStartOffWithNoCandidatesAndNeverInheritALetter()
    {
        Migrate(Preview7());
        var set = DriveProfileSet.Load(Config)!;
        var usb = VolumeIdentity.Describe(@"E:\", DriveType.Removable, true, "NTFS", "Backup", 100, 50,
            @"\\?\Volume{11111111-0000-0000-0000-000000000000}\|11111111|NTFS", @"C:\");
        var (withUsb, profile, rules) = DriveProfileMigration.Enroll(set, usb, "Backup disk", Now);
        Assert.Equal(DriveRole.Extra, profile.Role);
        Assert.Empty(rules.Groups);
        Assert.Equal(@"E:\", rules.RootPath);
        Assert.Equal((8, 15, 20), (rules.UrgentGiB, rules.PreventiveGiB, rules.TargetGiB));
        withUsb.Save(Config);

        // A different device later mounted as E: is a different, unenrolled volume.
        var other = usb with { VolumeId = @"\\?\Volume{22222222-0000-0000-0000-000000000000}\|22222222|NTFS" };
        Assert.NotEqual(profile.Key, DriveProfile.KeyFor(other.VolumeId!));
        Assert.Null(DriveProfileSet.Load(Config)!.Find(DriveProfile.KeyFor(other.VolumeId!)));
        Assert.Throws<InvalidOperationException>(() => DriveProfileMigration.Enroll(withUsb, usb, "", Now));
        Assert.True(File.Exists(Path.Combine(Config, DriveProfileSet.FileName + ".bak")));
    }

    [Theory]
    [InlineData(DriveType.Network, "NTFS", "Network")]
    [InlineData(DriveType.Fixed, "exFAT", "stable file identities")]
    [InlineData(DriveType.CDRom, "UDF", "Optical")]
    public void UnsupportedVolumesExplainWhy(DriveType type, string fileSystem, string reason)
    {
        var candidate = VolumeIdentity.Describe(@"F:\", type, true, fileSystem, "", 1, 1, "id", @"C:\");
        Assert.False(candidate.Supported);
        Assert.Contains(reason, candidate.Reason);
        Assert.False(VolumeIdentity.Describe(@"G:\", DriveType.Removable, false, null, null, null, null, null, @"C:\").Supported);
    }
}
