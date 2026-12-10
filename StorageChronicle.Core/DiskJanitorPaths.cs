using System.Text.Json;

namespace StorageChronicle.Core;

public static class DiskJanitorPaths
{
    public static string Resolve(string localApplicationData, string? registeredDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(registeredDirectory))
        {
            if (!Path.IsPathFullyQualified(localApplicationData))
                throw new ArgumentException("Windows did not provide an absolute local application data path.");
            registeredDirectory = Path.Combine(localApplicationData, "DiskJanitor");
        }

        if (!Path.IsPathFullyQualified(registeredDirectory))
            throw new ArgumentException("DiskJanitor needs an absolute installation path.");

        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(registeredDirectory));
        string root = Path.GetPathRoot(path)!;
        if (path == Path.TrimEndingDirectorySeparator(root) ||
            (OperatingSystem.IsWindows() && (root.Length != 3 || new DriveInfo(root).DriveType != DriveType.Fixed)))
            throw new ArgumentException("DiskJanitor needs a directory on a local fixed drive.");
        return path;
    }
    internal static string ConfigurationPath(string directory, string filename, bool allowMissingDirectory = false)
    {
        var root = new DirectoryInfo(directory);
        for (DirectoryInfo? ancestor = root; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.LinkTarget is not null ||
                (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new IOException($"DiskJanitor path uses a reparse point: {ancestor.FullName}");
            if (!ancestor.Exists && (!allowMissingDirectory || File.Exists(ancestor.FullName)))
                throw new DirectoryNotFoundException($"DiskJanitor folder is unavailable: {ancestor.FullName}");
        }

        var path = Path.Combine(root.FullName, filename);
        var item = new FileInfo(path);
        if (item.LinkTarget is not null || Directory.Exists(path) ||
            (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("DiskJanitor settings must be a regular file.");
        return path;
    }

    internal static void WriteConfiguration<T>(string directory, string filename, T value, JsonSerializerOptions options)
    {
        string path = ConfigurationPath(directory, filename);
        string temporary = Path.Combine(directory, $"diskjanitor-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, options);
                stream.Flush(flushToDisk: true);
            }

            ConfigurationPath(directory, filename);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
