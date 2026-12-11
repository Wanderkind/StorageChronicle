using System.Globalization;
using System.Text.RegularExpressions;

namespace StorageChronicle.Core;

/// <summary>
/// One validated release version for build, package, engine manifest and About display.
/// A leading "v" is stripped for SemVer. The prerelease suffix stays in the informational
/// version, and numeric Windows file and assembly versions remain valid.
/// scripts/Get-ReleaseVersion.ps1 implements the same rules for packaging.
/// </summary>
public sealed partial record ReleaseVersion(string SemVer, string FileVersion, string AssemblyVersion)
{
    public static ReleaseVersion Parse(string tag)
    {
        var match = Pattern().Match(tag ?? "");
        if (!match.Success)
            throw new ArgumentException("Use a release version such as v0.2.0 or 0.1.0-preview.8.");
        int Part(string name) => int.Parse(match.Groups[name].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        int major = Part("major"), minor = Part("minor"), patch = Part("patch");
        string pre = match.Groups["pre"].Value;
        int revision = 0;
        if (pre.Length > 0)
        {
            var number = Regex.Match(pre, @"(?<n>[0-9]+)\z");
            revision = number.Success ? int.Parse(number.Groups["n"].Value, CultureInfo.InvariantCulture) : 0;
        }
        if (major > 65534 || minor > 65534 || patch > 65534 || revision > 65534)
            throw new ArgumentException("Each numeric version part must be at most 65534.");
        string semver = $"{major}.{minor}.{patch}" + (pre.Length > 0 ? "-" + pre : "");
        return new(semver, $"{major}.{minor}.{patch}.{revision}", $"{major}.{minor}.0.0");
    }

    /// <summary>Formats an informational version ("0.2.0+abcdef…") for display; dev builds say so.</summary>
    public static string Display(string informational)
    {
        string version = informational;
        string? commit = null;
        int plus = informational.IndexOf('+');
        if (plus >= 0)
        {
            version = informational[..plus];
            commit = informational[(plus + 1)..];
            if (commit.Length > 12) commit = commit[..12];
        }
        string name = version.StartsWith("0.0.0-dev", StringComparison.Ordinal) ? "development build" : version;
        return commit is null || commit.Length == 0 ? name : $"{name} ({commit})";
    }

    [GeneratedRegex(@"\Av?(?<major>0|[1-9][0-9]{0,4})\.(?<minor>0|[1-9][0-9]{0,4})\.(?<patch>0|[1-9][0-9]{0,4})(?:-(?<pre>[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*))?\z")]
    private static partial Regex Pattern();
}
