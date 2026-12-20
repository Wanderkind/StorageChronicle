using System.IO;
using System.Text.Json;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// Test-only inputs for the dashboard, read from dashboard-fixture.json in the sandbox root. It
/// exists only when STORAGECHRONICLE_JANITOR_SANDBOX is set, so the installed app never uses it.
/// Each Record click consumes the next step: a fixed UTC time and one scripted reading per drive.
/// A step can also delay or fail a write, or fail the history read that follows the commit once.
/// </summary>
internal sealed class DashboardFixture
{
    private static int _consumedSteps;
    private static string? _pendingReloadError;

    private sealed record Reading(long? Free, long? Capacity, string? Unavailable, string? WriteError);
    private sealed record Step(DateTimeOffset Utc, int WriteDelayMs, string? ReloadError, Dictionary<string, Reading> Drives);
    private sealed record Document(string[]? Mounts, int RefreshReadDelayMs, Step[]? Steps);

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private readonly Document _document;

    private DashboardFixture(Document document) => _document = document;

    public static DashboardFixture? Load(JanitorEnvironment? janitor)
    {
        if (janitor is not { IsSandbox: true, SandboxRoot: { } root })
            return null;
        string path = Path.Combine(root, "dashboard-fixture.json");
        if (!File.Exists(path))
            return null;
        try { return JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Options) is { } document ? new(document) : null; }
        catch (JsonException ex) { throw new InvalidDataException("The dashboard fixture is malformed: " + ex.Message); }
    }

    public IReadOnlyList<string> Mounts => _document.Mounts ?? [];

    /// <summary>How long a Refresh holds its already-read (and so possibly stale) history before returning it.</summary>
    public int RefreshReadDelayMs => Math.Max(0, _document.RefreshReadDelayMs);

    /// <summary>Takes the next scripted step. Every drive fails when the script is exhausted.</summary>
    public RecordingStep NextStep()
    {
        int index = Interlocked.Increment(ref _consumedSteps) - 1;
        if (_document.Steps is not { } steps || index >= steps.Length)
            return new(DateTimeOffset.UtcNow, 0, _ => VolumeProbe.NotMeasured("the fixture has no more steps"), _ => null);
        var step = steps[index];
        _pendingReloadError = step.ReloadError;
        var drives = new Dictionary<string, Reading>(step.Drives, StringComparer.OrdinalIgnoreCase);
        return new(step.Utc, Math.Max(0, step.WriteDelayMs),
            mount => !drives.TryGetValue(mount, out var reading) ? VolumeProbe.NotMeasured("not in the fixture step")
                : reading.Unavailable is { } reason ? VolumeProbe.NotMeasured(reason)
                : new VolumeProbe(reading.Free, reading.Capacity, null),
            mount => drives.TryGetValue(mount, out var reading) ? reading.WriteError : null);
    }

    /// <summary>Throws once for the history read that follows a step with a reload error.</summary>
    public static void ThrowPendingReloadError()
    {
        if (Interlocked.Exchange(ref _pendingReloadError, null) is { } message)
            throw new IOException(message);
    }
}

internal sealed record RecordingStep(DateTimeOffset Utc, int WriteDelayMs, Func<string, VolumeProbe> Probe, Func<string, string?> WriteError);
