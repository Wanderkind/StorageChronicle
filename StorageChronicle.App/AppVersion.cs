using System.Reflection;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>The version this build reports, from the validated release version given at build time.</summary>
internal static class AppVersion
{
    public static string Informational { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    /// <summary>For example "0.2.0 (02051edaac1d)" or "development build (02051edaac1d)".</summary>
    public static string Display { get; } = ReleaseVersion.Display(Informational);
}
