using System.Text.Json;
using System.Text.Json.Serialization;

namespace StorageChronicle.Core;

public sealed record DiskJanitorSettings(
    [property: JsonRequired, JsonPropertyName("urgentGiB")] int UrgentGiB,
    [property: JsonRequired, JsonPropertyName("preventiveGiB")] int PreventiveGiB,
    [property: JsonRequired, JsonPropertyName("targetGiB")] int TargetGiB)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public static DiskJanitorSettings Default { get; } = new(8, 15, 20);

    public void Validate()
    {
        if (UrgentGiB <= 0 || UrgentGiB >= PreventiveGiB || PreventiveGiB >= TargetGiB)
            throw new ArgumentException("Enter positive whole GiB values in this order: urgent < preventive < target.");
    }

    public static DiskJanitorSettings Read(string directory)
    {
        var path = SettingsPath(directory);
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var settings = JsonSerializer.Deserialize<DiskJanitorSettings>(stream, JsonOptions)
                ?? throw new InvalidDataException("DiskJanitor settings must be a JSON object.");
            settings.Validate();
            return settings;
        }
        catch (FileNotFoundException)
        {
            return Default;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("DiskJanitor settings are invalid. Save valid thresholds in the DiskJanitor tab.", ex);
        }
    }

    public void Save(string directory)
    {
        Validate();
        var path = SettingsPath(directory);
        var temporary = Path.Combine(directory, $"settings-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            SettingsPath(directory);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string SettingsPath(string directory)
    {
        var root = new DirectoryInfo(directory);
        for (DirectoryInfo? ancestor = root; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (!ancestor.Exists)
                throw new DirectoryNotFoundException($"DiskJanitor folder is unavailable: {ancestor.FullName}");
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"DiskJanitor path uses a reparse point: {ancestor.FullName}");
        }

        var path = Path.Combine(root.FullName, "settings.json");
        var item = new FileInfo(path);
        if (item.LinkTarget is not null ||
            (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("DiskJanitor settings must be a regular file.");
        return path;
    }
}
