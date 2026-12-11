using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

public sealed record DiskJanitorDataFile(string Path, string Identity, long Written, long Length);

public sealed record DiskJanitorDataGroup(
    string Path, string Kind, string? FolderIdentity, DiskJanitorDataFile[] Files)
{
    [JsonIgnore]
    public string Label => Kind == "lichess" ? $"{Path}  (monthly Lichess downloads)" : Path;
}

public sealed record DiskJanitorDataPlanState(DiskJanitorDataPlan Plan, string? Revision);

public sealed record DiskJanitorDataPlan(
    int Version, string? VolumeIdentity, DiskJanitorDataGroup[] Groups, int TriggerGiB = 8, int TargetGiB = 20,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreventiveTriggerGiB = null)
{
    private const string FileName = "data-drive-cleanup.json";
    private const int MaxPlanBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public static DiskJanitorDataPlan Empty { get; } = new(3, null, [], DiskJanitorSettings.Default.UrgentGiB,
        DiskJanitorSettings.Default.TargetGiB, DiskJanitorSettings.Default.PreventiveGiB);

    [JsonIgnore] public int UrgentGiB => TriggerGiB;
    [JsonIgnore] public int PreventiveGiB => PreventiveTriggerGiB ?? TriggerGiB;

    public static bool ValidThresholds(int urgent, int preventive, int target) =>
        urgent > 0 && urgent <= preventive && preventive < target;

    public static DiskJanitorDataPlan Parse(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxPlanBytes)
            throw new InvalidDataException("The D: cleanup plan is too large.");
        return Parse(Encoding.UTF8.GetBytes(json));
    }

    private static DiskJanitorDataPlan Parse(byte[] json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var plan = root.Deserialize<DiskJanitorDataPlan>(JsonOptions)
                ?? throw new JsonException("Expected a D: plan object.");
            if (plan.Version >= 2 && (!root.TryGetProperty("triggerGiB", out _) || !root.TryGetProperty("targetGiB", out _)))
                throw new JsonException("The D: plan requires explicit thresholds.");
            if (plan.Version == 1 && (plan.TriggerGiB != 8 || plan.TargetGiB != 20))
                throw new JsonException("Version 1 uses the default thresholds.");
            plan.Validate();
            return plan;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The D: cleanup plan is invalid. Its saved candidates are unavailable.", ex);
        }
    }

    public static DiskJanitorDataPlanState Load(string directory)
    {
        string path = DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxPlanBytes)
                throw new InvalidDataException("The D: cleanup plan is too large.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            byte[] json = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;
            return new(Parse(json), Convert.ToHexString(SHA256.HashData(bytes)));
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(Empty, null);
        }
    }

    public static DiskJanitorDataPlanState Save(string directory, DiskJanitorDataPlan plan, string? expectedRevision)
    {
        plan = plan.WithCurrentVersion();
        plan.Validate();
        if (JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions).Length > MaxPlanBytes)
            throw new ArgumentException("The D: cleanup plan is too large.");

        string path = DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, "StorageChronicle-DiskJanitor-D-" + key);
        bool entered = false;
        try
        {
            try { entered = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered || Load(directory).Revision != expectedRevision)
                throw new IOException("The saved D: settings changed. Reload them and apply your edits again.");

            Directory.CreateDirectory(directory);
            DiskJanitorPaths.WriteConfiguration(directory, FileName, plan, JsonOptions);
            return Load(directory);
        }
        finally { if (entered) mutex.ReleaseMutex(); }
    }

    public string ToPreviewJson()
    {
        var draft = WithCurrentVersion();
        draft.Validate();
        string json = JsonSerializer.Serialize(draft, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxPlanBytes)
            throw new ArgumentException("The D: cleanup plan is too large.");
        return json;
    }

    private DiskJanitorDataPlan WithCurrentVersion() => PreventiveGiB == UrgentGiB
        ? this with { Version = 2, PreventiveTriggerGiB = null }
        : this with { Version = 3 };

    private void Validate()
    {
        if (!ValidThresholds(UrgentGiB, PreventiveGiB, TargetGiB))
            throw new ArgumentException("Enter positive whole GiB values in this order: urgent ≤ preventive < target.");
        if (Version is not (1 or 2 or 3) || (Version == 3) != PreventiveTriggerGiB.HasValue || Groups is null ||
            (VolumeIdentity is null ? Groups.Length > 0 : !IsHex(VolumeIdentity, 64)))
            throw new ArgumentException("The D: cleanup plan is missing its volume approval.");

        var roots = new List<string>();
        foreach (var group in Groups)
        {
            if (group is null || !IsDPath(group.Path) || group.Files is null ||
                !IsGroupApproval(group) || roots.Any(path => Overlaps(path, group.Path)))
                throw new ArgumentException("Each D: candidate needs a valid approval and a separate path.");
            roots.Add(group.Path);
        }
    }

    private static bool IsGroupApproval(DiskJanitorDataGroup group)
    {
        if (group.Kind == "lichess")
            return IsHex(group.FolderIdentity, 64) && group.Files.Length == 0 &&
                group.Path.EndsWith(@"\lichess-database", StringComparison.Ordinal);
        if (group.Kind != "exact" || (group.FolderIdentity is null ? group.Files.Length != 1 : !IsHex(group.FolderIdentity, 64)))
            return false;

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return group.Files.All(file => file is not null && IsDPath(file.Path) &&
            (group.FolderIdentity is null ? file.Path.Equals(group.Path, StringComparison.OrdinalIgnoreCase) : Under(file.Path, group.Path)) &&
            IsHex(file.Identity, 40) && file.Written > 0 && file.Length >= 0 && files.Add(file.Path));
    }

    public static bool Overlaps(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase) || Under(first, second) || Under(second, first);

    private static bool Under(string path, string root) => path.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase);

    private static bool IsDPath(string? path) => path is not null &&
        Regex.IsMatch(path, @"\A[Dd]:\\[^\x00-\x1f:*?""<>|/]+\z") &&
        !path[3..].Split('\\').Any(part => part is "" or "." or "..");

    private static bool IsHex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
