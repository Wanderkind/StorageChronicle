using System.Text.Json;

namespace StorageChronicle.Core;

/// <summary>Throttled progress reported by a running preview or cleanup.</summary>
public sealed record CleanupProgress(
    string Phase,
    string? Rule,
    long Inspected,
    int Eligible,
    long EligibleBytes,
    int Removed,
    long RemovedBytes,
    int Skipped,
    string? Message);

/// <summary>One line of the engine's versioned event stream.</summary>
public sealed record CleanupEvent(
    string Type,
    string RunId,
    CleanupProgress? Progress = null,
    CleanupResult? Result = null,
    string? PlanId = null,
    string? PlanDigest = null,
    int NewCount = 0,
    int ChangedCount = 0,
    int MissingCount = 0,
    string[]? Examples = null,
    string? Message = null);

/// <summary>
/// Parses the engine's event stream. Lines start with <see cref="Prefix"/> followed by one
/// compact JSON object. Other lines are diagnostics and never authorize anything.
/// </summary>
public static class CleanupEventStream
{
    public const string Prefix = "@@DJ1 ";
    public const int MaxEventLength = 1024 * 1024;

    public static bool IsEvent(string line) => line.StartsWith(Prefix, StringComparison.Ordinal);

    public static CleanupEvent Parse(string line)
    {
        if (!IsEvent(line))
            throw new InvalidDataException("Not a DiskJanitor event.");
        if (line.Length > MaxEventLength)
            throw new InvalidDataException("A DiskJanitor event is too large.");
        try
        {
            using var document = JsonDocument.Parse(line.AsMemory(Prefix.Length));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Int(root, "v") != 1)
                throw new InvalidDataException("Unsupported DiskJanitor event version.");
            string type = String(root, "type") ?? throw new InvalidDataException("A DiskJanitor event has no type.");
            string run = String(root, "run") ?? throw new InvalidDataException("A DiskJanitor event has no run ID.");
            return type switch
            {
                "progress" or "phase" => new(type, run, Progress: new(
                    String(root, "phase") ?? "working", String(root, "rule"),
                    Long(root, "inspected"), (int)Long(root, "eligible"), Long(root, "eligibleBytes"),
                    (int)Long(root, "removed"), Long(root, "removedBytes"), (int)Long(root, "skipped"),
                    String(root, "message"))),
                "plan" => new(type, run, PlanId: String(root, "planId") ?? throw new InvalidDataException("A plan event has no ID."),
                    PlanDigest: String(root, "digest") ?? throw new InvalidDataException("A plan event has no digest.")),
                "difference" => new(type, run, NewCount: (int)Long(root, "new"), ChangedCount: (int)Long(root, "changed"),
                    MissingCount: (int)Long(root, "missing"),
                    Examples: root.TryGetProperty("examples", out var examples) && examples.ValueKind == JsonValueKind.Array
                        ? examples.EnumerateArray().Select(item => item.GetString() ?? "").Take(50).ToArray() : []),
                "result" => new(type, run, Result: root.TryGetProperty("result", out var result)
                    ? result.Deserialize<CleanupResult>(CleanupRunRecords.Options) ?? throw new InvalidDataException("Empty result.")
                    : throw new InvalidDataException("A result event has no result.")),
                _ => new(type, run, Message: String(root, "message"))
            };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("A DiskJanitor event is malformed.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("A DiskJanitor event is malformed.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("A DiskJanitor event is malformed.", ex);
        }
    }

    private static string? String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long Long(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : 0;

    private static int Int(JsonElement root, string name) => (int)Long(root, name);
}

/// <summary>Decides the final state of an engine invocation from its exit code and event stream.</summary>
public static class CleanupOutcome
{
    public static CleanupResult Evaluate(string runId, string drive, int exitCode, CleanupResult? terminal,
        IReadOnlyList<string> protocolErrors, DateTimeOffset started, DateTimeOffset finished)
    {
        if (protocolErrors.Count > 0)
            return Failure(runId, drive, started, finished, terminal,
                "The engine report was malformed: " + protocolErrors[0]);
        if (terminal is null)
            return Failure(runId, drive, started, finished, null,
                $"The engine ended without a final report (exit code {exitCode}). Treat the outcome as unknown; check the last-run panel.");
        if (exitCode != 0 && terminal.Status is not (CleanupStatus.Failed or CleanupStatus.Busy))
            return terminal with { Status = CleanupStatus.Failed, StopReason = $"The engine exited with code {exitCode}. " + terminal.StopReason };
        if (!string.Equals(terminal.RunId, runId, StringComparison.Ordinal))
            return Failure(runId, drive, started, finished, terminal, "The engine reported a different run.");
        return terminal;
    }

    private static CleanupResult Failure(string runId, string drive, DateTimeOffset started, DateTimeOffset finished,
        CleanupResult? partial, string reason) =>
        partial is not null
            ? partial with { Status = CleanupStatus.Failed, StopReason = reason }
            : new(1, runId, null, drive, null, "Manual", null, CleanupStatus.Failed, reason, 0, 0, 0, 0, 0,
                null, null, started, finished, null, [reason], null, null, finished);
}

/// <summary>
/// Reads structured run records written by the engine. Records are per drive. A record left
/// in the Running state by a process that no longer exists is reported as Interrupted. The
/// app never resumes deletion from a record.
/// </summary>
public static class CleanupRunRecords
{
    public const int MaxRecordBytes = 256 * 1024;

    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false
    };

    public static string DirectoryFor(string stateRoot, string drive) => Path.Combine(stateRoot, "runs", drive.Replace(':', '-'));

    public static CleanupResult? ReadLatest(string directory, Func<int, DateTimeOffset, bool> processAlive, int maxFiles = 200)
    {
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists)
            return null;
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The DiskJanitor run history folder is redirected.");
        CleanupResult? latest = null;
        foreach (var file in folder.EnumerateFiles("*.json").OrderByDescending(file => file.LastWriteTimeUtc).Take(maxFiles))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaxRecordBytes)
                continue;
            CleanupResult? record;
            try
            {
                using var stream = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                record = JsonSerializer.Deserialize<CleanupResult>(stream, Options);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                continue; // A torn or locked record never replaces readable history.
            }
            if (record is null)
                continue;
            record = Classify(record, processAlive);
            if (latest is null || Time(record) > Time(latest))
                latest = record;
        }
        return latest;
    }

    public static CleanupResult Classify(CleanupResult record, Func<int, DateTimeOffset, bool> processAlive)
    {
        if (record.Status != CleanupStatus.Running)
            return record;
        bool alive = record.OwnerProcessId is { } pid && record.OwnerStartUtc is { } start && processAlive(pid, start);
        return alive ? record : record with
        {
            Status = CleanupStatus.Interrupted,
            StopReason = $"Interrupted before the run finished. Last confirmed progress: {record.RemovedCount:N0} file(s) removed. " +
                "Deletion is never resumed automatically."
        };
    }

    private static DateTimeOffset Time(CleanupResult record) => record.FinishedUtc ?? record.LastUpdateUtc ?? record.StartedUtc;
}

/// <summary>
/// Keeps the most recent diagnostics within a fixed character budget, so verbose engine output
/// cannot exhaust memory. Older text is dropped and the drop is reported.
/// </summary>
public sealed class BoundedLog(int maxCharacters = 256 * 1024)
{
    private readonly LinkedList<string> _lines = new();
    private int _length;

    public bool Truncated { get; private set; }

    public void Add(string line)
    {
        lock (_lines) AddCore(line);
    }

    private void AddCore(string line)
    {
        if (line.Length > maxCharacters)
            line = line[..maxCharacters];
        _lines.AddLast(line);
        _length += line.Length + Environment.NewLine.Length;
        while (_length > maxCharacters && _lines.First is { } first)
        {
            _length -= first.Value.Length + Environment.NewLine.Length;
            _lines.RemoveFirst();
            Truncated = true;
        }
    }

    public override string ToString()
    {
        lock (_lines) return Text();
    }

    private string Text() =>
        (Truncated ? "… earlier diagnostics were omitted …" + Environment.NewLine : "") + string.Join(Environment.NewLine, _lines);
}

/// <summary>Stores the summary of the last complete preview per drive, for the dashboard estimate.</summary>
public static class CleanupPreviewSummaries
{
    public static string PathFor(string stateRoot, string drive) => Path.Combine(stateRoot, "previews", drive.Replace(':', '-') + ".json");

    public static void Save(string stateRoot, CleanupPreviewSummary summary)
    {
        string path = PathFor(stateRoot, summary.Drive);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(summary, CleanupRunRecords.Options));
        File.Move(temporary, path, overwrite: true);
    }

    public static CleanupPreviewSummary? Read(string stateRoot, string drive)
    {
        string path = PathFor(stateRoot, drive);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
            return JsonSerializer.Deserialize<CleanupPreviewSummary>(File.ReadAllText(path), CleanupRunRecords.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
