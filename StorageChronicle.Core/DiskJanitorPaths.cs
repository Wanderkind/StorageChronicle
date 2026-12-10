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
}
