using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

[JsonConverter(typeof(JsonStringEnumConverter<DriveRole>))]
public enum DriveRole { System, Data, Extra }

/// <summary>
/// A per-user DiskJanitor drive. The stable volume identity is the authorization key; the drive
/// letter is only a display and lookup hint. System and Data keep their existing settings files and
/// schedule values (read through adapters); Extra drives store rules in drives\&lt;Key&gt;.json.
/// </summary>
public sealed record DriveProfile(
    string Key,
    DriveRole Role,
    string? VolumeId,
    string DisplayName,
    string Mount,
    DateTimeOffset EnrolledUtc)
{
    /// <summary>Registry value names for this drive's schedule and last automatic check.</summary>
    [JsonIgnore] public string ScheduleValue => Key + "Schedule";
    [JsonIgnore] public string CheckpointValue => Key + "LastAutomaticCheck";

    /// <summary>The rule file for an Extra drive, relative to the configuration directory.</summary>
    [JsonIgnore] public string? RulesFile => Role switch
    {
        DriveRole.Data => "data-drive-cleanup.json",
        DriveRole.Extra => Path.Combine("drives", Key + ".json"),
        _ => null
    };

    public static string KeyFor(string volumeId) =>
        "Volume" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(volumeId)))[..16];
}

public sealed record DriveProfileSet(int Version, string? MigratedFrom, DriveProfile[] Profiles)
{
    public const int CurrentVersion = 1;
    public const string FileName = "drives.json";
    private static readonly Regex KeyPattern = new(@"\A(System|Data|Volume[0-9a-f]{16})\z");
    private static readonly Regex MountPattern = new(@"\A[A-Za-z]:\\\z");

    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public DriveProfile? Find(string key) => Profiles.FirstOrDefault(profile => profile.Key == key);

    public void Validate()
    {
        if (Version != CurrentVersion || Profiles is null)
            throw new InvalidDataException("Unsupported DiskJanitor drive profile version.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var volumes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in Profiles)
        {
            if (profile is null || !KeyPattern.IsMatch(profile.Key ?? "") || !keys.Add(profile.Key!) ||
                !MountPattern.IsMatch(profile.Mount ?? "") || string.IsNullOrWhiteSpace(profile.DisplayName) || profile.DisplayName.Length > 80)
                throw new InvalidDataException("A DiskJanitor drive profile is invalid.");
            bool expectedRole = profile.Key switch { "System" => profile.Role == DriveRole.System, "Data" => profile.Role == DriveRole.Data, _ => profile.Role == DriveRole.Extra };
            if (!expectedRole)
                throw new InvalidDataException("A DiskJanitor drive profile has the wrong role.");
            if (profile.Role == DriveRole.Extra)
            {
                if (string.IsNullOrWhiteSpace(profile.VolumeId) || profile.Key != DriveProfile.KeyFor(profile.VolumeId!))
                    throw new InvalidDataException("An enrolled drive is missing its volume identity.");
            }
            if (profile.VolumeId is not null && (profile.VolumeId.Length > 256 || !volumes.Add(profile.VolumeId)))
                throw new InvalidDataException("Two drive profiles claim the same volume.");
        }
    }

    public static DriveProfileSet? Load(string directory)
    {
        string path = DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        if (!File.Exists(path))
            return null;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 1024 * 1024)
                throw new InvalidDataException("The drive profile file is too large.");
            var set = JsonSerializer.Deserialize<DriveProfileSet>(stream, Options) ?? throw new InvalidDataException("Empty drive profiles.");
            set.Validate();
            return set;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The DiskJanitor drive profiles are unreadable. Enrolled drives are paused.", ex);
        }
    }

    /// <summary>Atomically replaces the profile file and keeps the previous verified copy as drives.json.bak.</summary>
    public void Save(string directory)
    {
        Validate();
        Directory.CreateDirectory(directory);
        string path = DiskJanitorPaths.ConfigurationPath(directory, FileName);
        if (File.Exists(path))
        {
            try
            {
                Load(directory); // only a verified file becomes the backup
                File.Copy(path, path + ".bak", overwrite: true);
            }
            catch (InvalidDataException) { }
        }
        DiskJanitorPaths.WriteConfiguration(directory, FileName, this, Options);
    }
}

/// <summary>
/// The drives the dashboard shows and records, and whether they are the whole picture.
/// <see cref="Failure"/> is set when the drive settings file exists but could not be used. The
/// profiles are then only the built-in defaults: nothing from the rejected file is trusted, so no
/// enrolled drive, no stored drive letter and no count of enrolled drives is taken from it.
/// </summary>
public sealed record DriveProfileLoad(IReadOnlyList<DriveProfile> Profiles, string? Failure)
{
    /// <summary>True when enrolled drives are missing from <see cref="Profiles"/> because their settings could not be loaded.</summary>
    public bool Limited => Failure is not null;

    /// <summary>The drives that are covered, for example "C: and D:".</summary>
    public string Scope
    {
        get
        {
            var names = Profiles.Select(profile => profile.Mount.TrimEnd('\\').ToUpperInvariant()).Distinct().ToList();
            return names.Count switch
            {
                0 => "no drive",
                1 => names[0],
                _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
            };
        }
    }

    /// <summary>What to tell the user for as long as the settings cannot be loaded; null when they loaded.</summary>
    public string? Warning => Failure is null ? null
        : $"Enrolled drive settings could not be loaded: {Sentence(Failure)} Only {Scope} can be shown and recorded until {DriveProfileSet.FileName} can be read again. The settings file has not been changed.";

    /// <summary>What a recording made under this load must say about its coverage; null when coverage is complete.</summary>
    public string? RecordingNote => Failure is null ? null
        : $"Enrolled drives were not recorded: their settings could not be loaded. This recording covered only {Scope}.";

    private static string Sentence(string text)
    {
        text = new string(text.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (text.Length > 300) text = text[..300] + "…";
        return text.Length == 0 ? "the file is not usable." : ".!?。…".Contains(text[^1]) ? text : text + ".";
    }
}

public static class DriveProfileSource
{
    /// <summary>
    /// Loads the enrolled drives for display and recording. A missing settings file is the normal state
    /// before any drive is enrolled and gives the defaults with no failure. A file that exists but is
    /// invalid, corrupt or unreadable gives the same defaults together with the reason, so the caller can
    /// say that enrolled drives are not covered. Validation is exactly <see cref="DriveProfileSet.Load"/>;
    /// nothing is repaired, rewritten or deleted here.
    /// </summary>
    public static DriveProfileLoad Load(string configurationDirectory, string systemMount, bool dataDrivePresent)
    {
        string? failure = null;
        try
        {
            if (DriveProfileSet.Load(configurationDirectory) is { } set)
                return new(set.Profiles, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            failure = ex.Message;
        }
        var defaults = new List<DriveProfile> { new("System", DriveRole.System, null, systemMount.TrimEnd('\\'), systemMount, DateTimeOffset.MinValue) };
        if (dataDrivePresent)
            defaults.Add(new("Data", DriveRole.Data, null, "D:", @"D:\", DateTimeOffset.MinValue));
        return new(defaults, failure);
    }
}

/// <summary>A mounted volume seen during discovery, with whether DiskJanitor can manage it.</summary>
public sealed record VolumeCandidate(string Mount, string? VolumeId, string Label, string Type, string FileSystem,
    long? TotalBytes, long? FreeBytes, bool Supported, string Reason);

/// <summary>Windows volume identity: the volume GUID path, serial number and file system.</summary>
public static class VolumeIdentity
{
    public static bool IsSupportedFileSystem(string? fileSystem) => fileSystem is "NTFS" or "ReFS";

    /// <summary>Describes whether a volume can be enrolled, without touching its files.</summary>
    public static VolumeCandidate Describe(string mount, DriveType type, bool ready, string? fileSystem, string? label,
        long? total, long? free, string? volumeId, string systemMount)
    {
        string reason;
        bool supported = false;
        if (!ready) reason = "Not ready or not connected.";
        else if (type is DriveType.Network) reason = "Network drives are not supported: file identity and free space cannot be verified locally.";
        else if (type is DriveType.CDRom) reason = "Optical drives are not supported.";
        else if (type is DriveType.Ram) reason = "RAM disks are not supported.";
        else if (type is not (DriveType.Fixed or DriveType.Removable)) reason = "This kind of drive is not supported.";
        else if (!IsSupportedFileSystem(fileSystem)) reason = $"{fileSystem ?? "This file system"} does not provide stable file identities. Use NTFS or ReFS.";
        else if (volumeId is null) reason = "Windows did not report a stable volume identity.";
        else if (string.Equals(mount, systemMount, StringComparison.OrdinalIgnoreCase)) reason = "The Windows system drive is managed on its own tab.";
        else { supported = true; reason = "Supported."; }
        return new(mount, volumeId, string.IsNullOrWhiteSpace(label) ? "Local Disk" : label!, type.ToString(), fileSystem ?? "unknown",
            total, free, supported, reason);
    }

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<VolumeCandidate> Discover(string systemMount)
    {
        var results = new List<VolumeCandidate>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            string mount = drive.Name;
            bool ready = false;
            string? fileSystem = null, label = null, id = null;
            long? total = null, free = null;
            try
            {
                ready = drive.IsReady;
                if (ready)
                {
                    fileSystem = drive.DriveFormat;
                    label = drive.VolumeLabel;
                    total = drive.TotalSize;
                    free = drive.AvailableFreeSpace;
                    id = TryVolumeId(mount);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ready = false; }
            results.Add(Describe(mount, drive.DriveType, ready, fileSystem, label, total, free, id, systemMount));
        }
        return results;
    }

    /// <summary>"\\?\Volume{GUID}\|serial|filesystem", or null when Windows cannot report it.</summary>
    [SupportedOSPlatform("windows")]
    public static string? TryVolumeId(string mount)
    {
        var name = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(mount, name, (uint)name.Capacity))
            return null;
        var fileSystem = new StringBuilder(64);
        if (!GetVolumeInformation(mount, null, 0, out uint serial, out _, out _, fileSystem, (uint)fileSystem.Capacity))
            return null;
        return $"{name}|{serial:x8}|{fileSystem}";
    }

    /// <summary>The drive-letter mount of a volume GUID path, or null when it is not connected.</summary>
    [SupportedOSPlatform("windows")]
    public static string? FindMount(string volumeId)
    {
        string guidPath = volumeId.Split('|')[0];
        var buffer = new char[1024];
        if (!GetVolumePathNamesForVolumeName(guidPath, buffer, (uint)buffer.Length, out uint length))
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 2 or 3 or 21 or 1168) return null; // not found or not ready
            throw new Win32Exception(error);
        }
        foreach (string path in new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Regex.IsMatch(path, @"\A[A-Za-z]:\\\z"))
                return TryVolumeId(path) == volumeId ? path.ToUpperInvariant() : null;
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, StringBuilder? label, uint labelSize, out uint serial,
        out uint maximumComponent, out uint flags, StringBuilder fileSystem, uint fileSystemSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeName(string volumeName, char[] names, uint size, out uint length);
}
