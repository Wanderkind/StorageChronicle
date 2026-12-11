using System.Diagnostics;
using System.Text.Json;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class ReleaseVersionTests
{
    [Theory]
    [InlineData("v0.1.0-preview.8", "0.1.0-preview.8", "0.1.0.8", "0.1.0.0")]
    [InlineData("0.1.0-preview.10", "0.1.0-preview.10", "0.1.0.10", "0.1.0.0")]
    [InlineData("v0.2.0", "0.2.0", "0.2.0.0", "0.2.0.0")]
    [InlineData("1.4.2-rc", "1.4.2-rc", "1.4.2.0", "1.4.0.0")]
    public void ParsesReleaseTags(string tag, string semver, string file, string assembly)
    {
        Assert.Equal(new ReleaseVersion(semver, file, assembly), ReleaseVersion.Parse(tag));
    }

    [Theory]
    [InlineData("")]
    [InlineData("vv1.0.0")]
    [InlineData("1.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+abc")]
    [InlineData("1.0.0-preview.70000")]
    public void RejectsInvalidTags(string tag) => Assert.Throws<ArgumentException>(() => ReleaseVersion.Parse(tag));

    [Theory]
    [InlineData("0.1.0-preview.8+02051edaac1df8f4994c0eab513696e7b3903fc2", "0.1.0-preview.8 (02051edaac1d)")]
    [InlineData("0.0.0-dev+abc", "development build (abc)")]
    [InlineData("0.2.0", "0.2.0")]
    public void DisplaysVersionsAndLabelsDevelopmentBuilds(string informational, string display) =>
        Assert.Equal(display, ReleaseVersion.Display(informational));

    [Fact]
    public async Task PackagingScriptUsesTheSameRules()
    {
        if (!OperatingSystem.IsWindows())
            return;
        foreach (string tag in new[] { "v0.1.0-preview.8", "v0.2.0", "1.4.2-rc" })
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                         RepositoryFiles.Path("scripts", "Get-ReleaseVersion.ps1"), "-Tag", tag })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            using var json = JsonDocument.Parse(output);
            var expected = ReleaseVersion.Parse(tag);
            Assert.Equal(expected.SemVer, json.RootElement.GetProperty("SemVer").GetString());
            Assert.Equal(expected.FileVersion, json.RootElement.GetProperty("FileVersion").GetString());
            Assert.Equal(expected.AssemblyVersion, json.RootElement.GetProperty("AssemblyVersion").GetString());
        }
    }
}
