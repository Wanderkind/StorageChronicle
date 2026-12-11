using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

public sealed record DiskJanitorDataFile(string Path, string Identity, long Written, long Length);

/// <summary>A filename pattern rule inside one approved folder. It includes future matches.</summary>
public sealed record DiskJanitorPattern(string Name, bool Recurse, int MaxDepth, int OlderThanDays);

public sealed record DiskJanitorDataGroup(
    string Path, string Kind, string? FolderIdentity, DiskJanitorDataFile[] Files,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DiskJanitorPattern? Pattern = null)
{
    [JsonIgnore]
    public string Label => Kind switch
    {
        "lichess" => $"{Path}  (legacy monthly download rule, includes future files)",
        "pattern" when Pattern is { } rule =>
            $"{System.IO.Path.Combine(Path, rule.Name)}  ({(rule.Recurse ? $"subfolders to depth {rule.MaxDepth}, " : "")}older than {rule.OlderThanDays} day(s), includes future files)",
        _ when FolderIdentity is not null => $"{Path}  (reviewed files only)",
        _ => Path
    };
}

public sealed record DiskJanitorDataPlanState(DiskJanitorDataPlan Plan, string? Revision);

public sealed record DiskJanitorDataPlan(
    int Version, string? VolumeIdentity, DiskJanitorDataGroup[] Groups, int TriggerGiB = 8, int TargetGiB = 20,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreventiveTriggerGiB = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Root = null)
{
    public const string DataFileName = "data-drive-cleanup.json";
    private const string FileName = DataFileName;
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

    /// <summary>A new enrolled drive: standard thresholds and no approved candidates.</summary>
    public static DiskJanitorDataPlan EmptyFor(string root) => new(4, null, [], DiskJanitorSettings.Default.UrgentGiB,
        DiskJanitorSettings.Default.TargetGiB, DiskJanitorSettings.Default.PreventiveGiB, root.ToUpperInvariant());

    [JsonIgnore] public string RootPath => Root ?? @"D:\";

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
            if (plan.Version == 4 && !root.TryGetProperty("preventiveTriggerGiB", out _))
                throw new JsonException("Version 4 requires every threshold.");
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

    public static DiskJanitorDataPlanState Load(string directory) => Load(directory, FileName, Empty);

    public static DiskJanitorDataPlanState Load(string directory, string fileName, DiskJanitorDataPlan empty)
    {
        string path = DiskJanitorPaths.ConfigurationPath(directory, fileName, allowMissingDirectory: true);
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
            return new(empty, null);
        }
    }

    public static DiskJanitorDataPlanState Save(string directory, DiskJanitorDataPlan plan, string? expectedRevision) =>
        Save(directory, FileName, plan, expectedRevision);

    public static DiskJanitorDataPlanState Save(string directory, string fileName, DiskJanitorDataPlan plan, string? expectedRevision)
    {
        plan = plan.WithCurrentVersion();
        plan.Validate();
        if (JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions).Length > MaxPlanBytes)
            throw new ArgumentException("The D: cleanup plan is too large.");

        string path = DiskJanitorPaths.ConfigurationPath(directory, fileName, allowMissingDirectory: true);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, "StorageChronicle-DiskJanitor-D-" + key);
        bool entered = false;
        try
        {
            try { entered = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered || Load(directory, fileName, plan with { Groups = [] }).Revision != expectedRevision)
                throw new IOException("The saved drive settings changed. Reload them and apply your edits again.");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            DiskJanitorPaths.WriteConfiguration(Path.GetDirectoryName(path)!, Path.GetFileName(path), plan, JsonOptions);
            return Load(directory, fileName, plan with { Groups = [] });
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

    // Older engines read versions 1-3. Roots and pattern rules need version 4, which they refuse,
    // so an old engine fails closed instead of misreading a new rule.
    private DiskJanitorDataPlan WithCurrentVersion() =>
        Root is not null || Groups.Any(group => group.Kind == "pattern")
            ? this with { Version = 4, PreventiveTriggerGiB = PreventiveGiB }
            : PreventiveGiB == UrgentGiB
                ? this with { Version = 2, PreventiveTriggerGiB = null }
                : this with { Version = 3 };

    private void Validate()
    {
        if (!ValidThresholds(UrgentGiB, PreventiveGiB, TargetGiB))
            throw new ArgumentException("Enter positive whole GiB values in this order: urgent ≤ preventive < target.");
        if (Version is not (1 or 2 or 3 or 4) || (Version >= 3) != PreventiveTriggerGiB.HasValue || Groups is null ||
            (VolumeIdentity is null ? Groups.Length > 0 : !IsHex(VolumeIdentity, 64)))
            throw new ArgumentException("The drive cleanup plan is missing its volume approval.");
        if (Root is not null && (Version != 4 || !Regex.IsMatch(Root, @"\A[A-Z]:\\\z")))
            throw new ArgumentException("The drive cleanup plan has an invalid root.");

        var roots = new List<string>();
        foreach (var group in Groups)
        {
            if (group is null || !IsUnderRoot(group.Path, RootPath) || group.Files is null ||
                !IsGroupApproval(group, RootPath) || roots.Any(path => Overlaps(path, group.Path)) ||
                (group.Kind == "pattern" && Version != 4))
                throw new ArgumentException("Each candidate needs a valid approval and a separate path on this drive.");
            roots.Add(group.Path);
        }
    }

    private static bool IsGroupApproval(DiskJanitorDataGroup group, string root)
    {
        if (group.Kind == "pattern")
            return IsHex(group.FolderIdentity, 64) && group.Files.Length == 0 && group.Pattern is { } pattern &&
                CleanupRules.TryValidate(pattern, out _);
        if (group.Pattern is not null)
            return false;
        if (group.Kind == "lichess")
            return IsHex(group.FolderIdentity, 64) && group.Files.Length == 0 &&
                group.Path.EndsWith(@"\lichess-database", StringComparison.Ordinal);
        if (group.Kind != "exact" || (group.FolderIdentity is null ? group.Files.Length != 1 : !IsHex(group.FolderIdentity, 64)))
            return false;

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return group.Files.All(file => file is not null && IsUnderRoot(file.Path, root) &&
            (group.FolderIdentity is null ? file.Path.Equals(group.Path, StringComparison.OrdinalIgnoreCase) : Under(file.Path, group.Path)) &&
            IsHex(file.Identity, 40) && file.Written > 0 && file.Length >= 0 && files.Add(file.Path));
    }

    public static bool Overlaps(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase) || Under(first, second) || Under(second, first);

    private static bool Under(string path, string root) => path.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderRoot(string? path, string root) => path is not null && root.Length == 3 &&
        path.Length > 3 && char.ToUpperInvariant(path[0]) == root[0] &&
        Regex.IsMatch(path, @"\A[A-Za-z]:\\[^\x00-\x1f:*?""<>|/]+\z") &&
        !path[3..].Split('\\').Any(part => part is "" or "." or "..");

    private static bool IsHex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
