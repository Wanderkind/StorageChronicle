using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DiskJanitorPriorityTests
{
    [Fact]
    public void UsesExistingCleanupOrderWhenNoUserFileExists()
    {
        var absent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Equal("installer-temp,old-temp,pip,gradle,opam,nuget,app-update-installers,other-developer-caches",
            DiskJanitorPriorities.Token(DiskJanitorPriorities.Read(absent)));
        Assert.False(Directory.Exists(absent));
    }

    [Fact]
    public void PersistsReorderingAndCanRestoreDefaults()
    {
        var root = Directory.CreateTempSubdirectory();
        string path = Path.Combine(root.FullName, "priorities.json");
        try
        {
            var reversed = DiskJanitorPriorities.Defaults.Reverse().ToArray();
            DiskJanitorPriorities.Save(root.FullName, reversed);
            Assert.Equal(reversed, DiskJanitorPriorities.Read(root.FullName));
            DiskJanitorPriorities.Save(root.FullName, DiskJanitorPriorities.Defaults);
            Assert.Equal(DiskJanitorPriorities.Defaults, DiskJanitorPriorities.Read(root.FullName));
            Assert.Empty(root.EnumerateFiles("*.tmp"));
        }
        finally
        {
            File.Delete(path);
            root.Delete();
        }
    }

    [Fact]
    public void RejectsMissingDuplicateAndUnknownSteps()
    {
        var root = Directory.CreateTempSubdirectory();
        string path = Path.Combine(root.FullName, "priorities.json");
        try
        {
            var defaults = DiskJanitorPriorities.Defaults;
            Assert.Throws<ArgumentException>(() => DiskJanitorPriorities.Save(root.FullName, defaults.Skip(1)));
            Assert.Throws<ArgumentException>(() => DiskJanitorPriorities.Save(root.FullName, defaults.Skip(1).Append(defaults[1])));
            File.WriteAllText(path,
                """["installer-temp","old-temp","pip","gradle","opam","nuget","app-update-installers","other-folder"]""");
            Assert.Throws<InvalidDataException>(() => DiskJanitorPriorities.Read(root.FullName));
        }
        finally
        {
            File.Delete(path);
            root.Delete();
        }
    }
}
