using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class DiskJanitorPriorityTests
{
    [Fact]
    public void PersistsAnApprovedFolderBetweenBuiltInSteps()
    {
        var root = Directory.CreateTempSubdirectory();
        const string folder = @"C:\Users\Example\Build cache α";
        try
        {
            string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(folder));
            var custom = DiskJanitorPriorities.ApprovedFolder($"folder:{new string('a', 64)}:{encoded}");
            DiskJanitorPriority[] order = [DiskJanitorPriorities.Defaults[0], custom, DiskJanitorPriorities.Defaults[4]];
            DiskJanitorPriorities.Save(root.FullName, order);
            Assert.Equal(order, DiskJanitorPriorities.Read(root.FullName));
            Assert.Equal(folder, custom.Label);
            Assert.Matches("^sha256:[0-9a-f]{64}$", DiskJanitorPriorities.Token(order));
            Assert.NotEqual(DiskJanitorPriorities.Token(order), DiskJanitorPriorities.Token(order.Reverse()));
            Assert.Throws<ArgumentException>(() => DiskJanitorPriorities.Save(root.FullName,
                [custom, DiskJanitorPriorities.ApprovedFolder($"folder:{new string('b', 64)}:{encoded}")]));
            string traversal = DiskJanitorPriorities.FolderPreviewArgument(@"C:\Users\Example\Cache\..\Other");
            Assert.Throws<ArgumentException>(() => DiskJanitorPriorities.ApprovedFolder($"folder:{new string('a', 64)}:{traversal}"));
        }
        finally
        {
            File.Delete(Path.Combine(root.FullName, "priorities.json"));
            root.Delete();
        }
    }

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
    public void KeepsOnlySelectedStepsAndAllowsDisablingAll()
    {
        var root = Directory.CreateTempSubdirectory();
        string path = Path.Combine(root.FullName, "priorities.json");
        try
        {
            var selected = new[] { DiskJanitorPriorities.Defaults[5], DiskJanitorPriorities.Defaults[1] };
            DiskJanitorPriorities.Save(root.FullName, selected);
            Assert.Equal(selected, DiskJanitorPriorities.Read(root.FullName));
            DiskJanitorPriorities.Save(root.FullName, []);
            Assert.Empty(DiskJanitorPriorities.Read(root.FullName));
            Assert.Equal("none", DiskJanitorPriorities.Token(DiskJanitorPriorities.Read(root.FullName)));
        }
        finally
        {
            File.Delete(path);
            root.Delete();
        }
    }

    [Fact]
    public void RejectsDuplicateAndUnknownSteps()
    {
        var root = Directory.CreateTempSubdirectory();
        string path = Path.Combine(root.FullName, "priorities.json");
        try
        {
            var defaults = DiskJanitorPriorities.Defaults;
            Assert.Throws<ArgumentException>(() => DiskJanitorPriorities.Save(root.FullName, defaults.Skip(1).Append(defaults[1])));
            File.WriteAllText(path,
                """["installer-temp","old-temp","pip","gradle","opam","nuget","app-update-installers","other-folder"]""");
            Assert.Throws<InvalidDataException>(() => DiskJanitorPriorities.Read(root.FullName));
            File.WriteAllText(path, "null");
            Assert.Throws<InvalidDataException>(() => DiskJanitorPriorities.Read(root.FullName));
        }
        finally
        {
            File.Delete(path);
            root.Delete();
        }
    }
}
