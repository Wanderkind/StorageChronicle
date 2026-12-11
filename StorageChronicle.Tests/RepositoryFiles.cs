namespace StorageChronicle.Tests;

/// <summary>Locates checked-in repository files (scripts) from the test output directory.</summary>
internal static class RepositoryFiles
{
    private static readonly Lazy<string> Root = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "StorageChronicle.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate the repository root from the test output directory.");
    });

    public static string Path(params string[] parts) => System.IO.Path.Combine([Root.Value, .. parts]);
}
