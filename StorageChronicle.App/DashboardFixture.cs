using System.ComponentModel;
using System.IO;
using System.Text.Json;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// Test-only inputs for the dashboard, read from dashboard-fixture.json in the sandbox root. It
/// exists only when STORAGECHRONICLE_JANITOR_SANDBOX is set, so the installed app never uses it.
/// Each Record click consumes the next step: a fixed UTC time and one scripted reading per drive.
/// A step can also fail a write, or fail the history reads that follow its commits.
/// <para>
/// Drives are given as plain mounts, or as "drives" entries that become enrolled profiles and go
/// through the same profile-to-mount resolution as the installed app, with a scripted lookup that
/// can find the drive, miss it or fail. With "useDriveSettings" the drives are not scripted at all:
/// they come from the sandbox's own config\drives.json through the installed app's loader, and only
/// the volume query is scripted, by display name, in "lookups".
/// </para>
/// <para>
/// Every scripted lookup, probe and write is appended to dashboard-fixture.log in the sandbox root,
/// so a test can show that a drive was never touched. The log also records when a drive starts
/// waiting for the write turn ("ready"), is given it ("writing") and gives it back ("written"),
/// in the order in which that happens, so a test can wait for a drive to be queued instead of guessing.
/// </para>
/// <para>
/// Gates make ordering observable instead of timed. While dashboard-gates\NAME.hold exists, the
/// named point writes NAME.reached and waits until the hold file is removed. Points: resolve-X,
/// probe-X and write-X for drive letter X, and refresh-read for a Refresh that has already read
/// its rows. A held refresh read fails on release when refresh-read.fail exists.
/// </para>
/// </summary>
internal sealed class DashboardFixture
{
    private static int _consumedSteps;

    private sealed record Reading(long? Free, long? Capacity, string? Unavailable, string? WriteError, string? ReloadError);
    private sealed record Step(DateTimeOffset Utc, int WriteDelayMs, string? ReloadError, Dictionary<string, Reading> Drives);
    private sealed record Drive(string? Mount, string? Name, string? Lookup, int LookupError);
    private sealed record Document(string[]? Mounts, Drive[]? Drives, int RefreshReadDelayMs, Step[]? Steps, bool UseDriveSettings,
        Dictionary<string, string>? Lookups);
    private static readonly object LogLock = new();

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan GateLimit = TimeSpan.FromMinutes(3);
    private readonly Document _document;
    private readonly string _gates;
    private readonly string _log;

    private DashboardFixture(Document document, string root)
    {
        _document = document;
        _gates = Path.Combine(root, "dashboard-gates");
        _log = Path.Combine(root, "dashboard-fixture.log");
    }

    /// <summary>True when the drives come from the sandbox's drives.json through the installed app's loader.</summary>
    public bool UsesDriveSettings => _document.UseDriveSettings;

    /// <summary>Records a stage of the write turn for one drive; see <see cref="FreeSpaceRecording.Trace"/>.</summary>
    public void Trace(string stage, string mount) => Log(stage + " " + mount);

    private void Log(string line)
    {
        lock (LogLock)
            File.AppendAllText(_log, line + Environment.NewLine);
    }

    /// <summary>
    /// The scripted volume query for profiles that were loaded from the settings file: "missing" or no
    /// entry means not connected, "error" fails the lookup, anything else is the mount it is found at.
    /// </summary>
    public Func<string, string?> Lookup(IReadOnlyList<DriveProfile> profiles)
    {
        var names = profiles.Where(profile => profile.VolumeId is not null).ToDictionary(profile => profile.VolumeId!, profile => profile.DisplayName, StringComparer.Ordinal);
        var lookups = new Dictionary<string, string>(_document.Lookups ?? [], StringComparer.Ordinal);
        return volumeId =>
        {
            string name = names.GetValueOrDefault(volumeId, "");
            Log("lookup " + name);
            string answer = lookups.GetValueOrDefault(name, "missing");
            return answer switch
            {
                "missing" => null,
                "error" => throw new Win32Exception(5),
                _ => answer,
            };
        };
    }

    public static DashboardFixture? Load(JanitorEnvironment? janitor)
    {
        if (janitor is not { IsSandbox: true, SandboxRoot: { } root })
            return null;
        string path = Path.Combine(root, "dashboard-fixture.json");
        if (!File.Exists(path))
            return null;
        try { return JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Options) is { } document ? new(document, root) : null; }
        catch (JsonException ex) { throw new InvalidDataException("The dashboard fixture is malformed: " + ex.Message); }
    }

    /// <summary>How long a Refresh holds its already-read (and so possibly stale) history before returning it.</summary>
    public int RefreshReadDelayMs => Math.Max(0, _document.RefreshReadDelayMs);

    private static string Letter(string? mount) => string.IsNullOrEmpty(mount) ? "unknown" : mount[..1].ToUpperInvariant();

    /// <summary>Waits at a named point while its hold file exists, after reporting that the point was reached.</summary>
    public void Gate(string name)
    {
        string hold = Path.Combine(_gates, name + ".hold");
        if (!File.Exists(hold))
            return;
        File.WriteAllText(Path.Combine(_gates, name + ".reached"), DateTimeOffset.UtcNow.ToString("O"));
        var limit = DateTime.UtcNow + GateLimit; // a forgotten gate must not hang a sandboxed app forever
        while (File.Exists(hold))
        {
            if (DateTime.UtcNow > limit)
                throw new IOException($"The fixture gate '{name}' was never released.");
            Thread.Sleep(15);
        }
    }

    /// <summary>Holds a Refresh that has already read its rows. On release it returns them, or fails if asked to.</summary>
    public void HoldRefreshRead()
    {
        bool held = File.Exists(Path.Combine(_gates, "refresh-read.hold"));
        Gate("refresh-read");
        string fail = Path.Combine(_gates, "refresh-read.fail");
        if (held && File.Exists(fail))
            throw new IOException(File.ReadAllText(fail).Trim());
    }

    /// <summary>
    /// The drives to record, as enrolled profiles resolved by <see cref="RecordingCandidates.FromProfiles"/>:
    /// the same resolution the installed app uses, with a scripted lookup in place of the volume query.
    /// </summary>
    public IReadOnlyList<RecordingCandidate> Candidates()
    {
        var drives = _document.Drives ?? (_document.Mounts ?? []).Select(mount => new Drive(mount, null, null, 0)).ToArray();
        var lookups = new Dictionary<string, Drive>(StringComparer.Ordinal);
        var profiles = new List<DriveProfile>();
        for (int i = 0; i < drives.Length; i++)
        {
            var drive = drives[i];
            if (drive.Name is null && drive.Lookup is null && drive.LookupError == 0)
            {
                string mount = drive.Mount ?? "";
                profiles.Add(new(i == 0 ? "System" : "Data" + i, i == 0 ? DriveRole.System : DriveRole.Data, null, mount.TrimEnd('\\'), mount, DateTimeOffset.MinValue));
                continue;
            }
            string id = "fixture-volume-" + i;
            lookups[id] = drive;
            profiles.Add(new("Volume" + i, DriveRole.Extra, id, drive.Name ?? "Fixture drive " + i, drive.Mount ?? "", DateTimeOffset.MinValue));
        }
        return RecordingCandidates.FromProfiles(profiles, id =>
        {
            var drive = lookups[id];
            Log("lookup " + drive.Name);
            Gate("resolve-" + Letter(drive.Mount));
            if (drive.LookupError != 0)
                throw new Win32Exception(drive.LookupError);
            return string.IsNullOrEmpty(drive.Lookup) || drive.Lookup == "missing" ? null : drive.Lookup;
        });
    }

    /// <summary>Takes the next scripted step. Every drive fails when the script is exhausted.</summary>
    public RecordingStep NextStep()
    {
        int index = Interlocked.Increment(ref _consumedSteps) - 1;
        if (_document.Steps is not { } steps || index >= steps.Length)
            return new(DateTimeOffset.UtcNow, 0, _ => VolumeProbe.NotMeasured("the fixture has no more steps"), _ => null, _ => null, _ => { });
        var step = steps[index];
        var drives = new Dictionary<string, Reading>(step.Drives, StringComparer.OrdinalIgnoreCase);
        return new(step.Utc, Math.Max(0, step.WriteDelayMs),
            mount =>
            {
                Log("probe " + mount);
                Gate("probe-" + Letter(mount));
                return !drives.TryGetValue(mount, out var reading) ? VolumeProbe.NotMeasured("not in the fixture step")
                    : reading.Unavailable is { } reason ? VolumeProbe.NotMeasured(reason)
                    : new VolumeProbe(reading.Free, reading.Capacity, null);
            },
            mount => drives.TryGetValue(mount, out var reading) ? reading.WriteError : null,
            mount => (drives.TryGetValue(mount, out var reading) ? reading.ReloadError : null) ?? step.ReloadError,
            mount => { Log("write " + mount); Gate("write-" + Letter(mount)); });
    }
}

/// <summary>One scripted recording: its clock, readings, write failures, and the failure of the history read that follows a drive's commit.</summary>
internal sealed record RecordingStep(DateTimeOffset Utc, int WriteDelayMs, Func<string, VolumeProbe> Probe, Func<string, string?> WriteError,
    Func<string, string?> ReloadError, Action<string> BeforeWrite);
