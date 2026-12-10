using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

public sealed record DiskJanitorPriority(string Id, string Label);

public static class DiskJanitorPriorities
{
    private const string FileName = "priorities.json";
    private const int MaxFileBytes = 65536;
    private static readonly Regex FolderId = new(@"\Afolder:[0-9a-f]{64}:(?<path>[A-Za-z0-9+/]+={0,2})\z");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static IReadOnlyList<DiskJanitorPriority> Defaults { get; } = Array.AsReadOnly<DiskJanitorPriority>(
    [
        new("installer-temp", "Installer leftovers in Temp"),
        new("old-temp", "Old temporary files"),
        new("pip", "pip cache"),
        new("gradle", "Gradle caches"),
        new("opam", "opam switch cleanup"),
        new("nuget", "NuGet caches"),
        new("app-update-installers", "App update installers"),
        new("other-developer-caches", "Other developer caches")
    ]);

    public static string Token(IEnumerable<DiskJanitorPriority> order)
    {
        string token = string.Join(',', order.Select(step => step.Id));
        if (token.Contains(':'))
            return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return token.Length == 0 ? "none" : token;
    }

    public static bool IsFolder(DiskJanitorPriority step) => step.Id.StartsWith("folder:", StringComparison.Ordinal);

    public static string FolderPreviewArgument(string path) => Convert.ToBase64String(Utf8.GetBytes(path));

    public static DiskJanitorPriority ApprovedFolder(string id)
    {
        var match = FolderId.Match(id);
        if (!match.Success)
            throw new ArgumentException("Invalid folder approval.");
        string path;
        try
        {
            string encoded = match.Groups["path"].Value;
            path = Utf8.GetString(Convert.FromBase64String(encoded));
            if (FolderPreviewArgument(path) != encoded || !Regex.IsMatch(path, @"\A[A-Za-z]:\\[^\x00-\x1f:*?""<>|/]+\z") ||
                path[3..].Split('\\').Any(component => component is "" or "." or "..") ||
                (OperatingSystem.IsWindows() && Path.GetFullPath(path) != path))
                throw new ArgumentException("Invalid folder approval path.");
        }
        catch (FormatException ex)
        {
            throw new ArgumentException("Invalid folder approval path.", ex);
        }
        return new(id, path);
    }

    public static DiskJanitorPriority[] Read(string directory)
    {
        var path = DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxFileBytes)
                throw new JsonException("The cleanup priorities file is too large.");
            return ResolveOrder(JsonSerializer.Deserialize<string[]>(stream)
                ?? throw new JsonException("Expected cleanup priorities as a JSON array."));
        }
        catch (FileNotFoundException)
        {
            return Defaults.ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return Defaults.ToArray();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException(
                "Cleanup priorities are invalid. Restore the default order or save a valid order.", ex);
        }
    }

    public static void Save(string directory, IEnumerable<DiskJanitorPriority> order)
    {
        string[] ids = order.Select(step => step.Id).ToArray();
        ResolveOrder(ids);
        if (JsonSerializer.SerializeToUtf8Bytes(ids, JsonOptions).Length > MaxFileBytes)
            throw new ArgumentException("The cleanup priorities file is too large.");
        DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        Directory.CreateDirectory(directory);
        DiskJanitorPaths.WriteConfiguration(directory, FileName, ids, JsonOptions);
    }

    private static DiskJanitorPriority[] ResolveOrder(string[] ids)
    {
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Include each enabled cleanup step only once.");

        var order = ids.Select(id => id?.StartsWith("folder:", StringComparison.Ordinal) == true
            ? ApprovedFolder(id)
            : Defaults.FirstOrDefault(step => step.Id == id)
                ?? throw new ArgumentException("Unknown cleanup step in the saved order.")).ToArray();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in order.Where(IsFolder))
        {
            if (!folders.Add(step.Label))
                throw new ArgumentException("Include each cleanup folder only once.");
        }
        return order;
    }
}
