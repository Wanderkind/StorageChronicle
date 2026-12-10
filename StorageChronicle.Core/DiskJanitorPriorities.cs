using System.Text.Json;

namespace StorageChronicle.Core;

public sealed record DiskJanitorPriority(string Id, string Label);

public static class DiskJanitorPriorities
{
    private const string FileName = "priorities.json";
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
        return token.Length == 0 ? "none" : token;
    }

    public static DiskJanitorPriority[] Read(string directory)
    {
        var path = DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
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
        DiskJanitorPaths.ConfigurationPath(directory, FileName, allowMissingDirectory: true);
        Directory.CreateDirectory(directory);
        DiskJanitorPaths.WriteConfiguration(directory, FileName, ids, JsonOptions);
    }

    private static DiskJanitorPriority[] ResolveOrder(string[] ids)
    {
        if (ids.Length > Defaults.Count || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Include each enabled cleanup step only once.");

        return ids.Select(id => Defaults.FirstOrDefault(step => step.Id == id)
            ?? throw new ArgumentException("Unknown cleanup step in the saved order.")).ToArray();
    }
}
