using System.Diagnostics;
using System.IO;
using System.Text;

namespace StorageChronicle.App;

internal static class DiskJanitorProcess
{
    internal const string RegistrationKey = @"HKEY_CURRENT_USER\Software\StorageChronicle\DiskJanitor";

    internal static async Task<(int ExitCode, string Output, string Errors)> RunAsync(
        string enginePath, IEnumerable<string> arguments, bool utf8)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = utf8 ? Encoding.UTF8 : null,
            StandardErrorEncoding = utf8 ? Encoding.UTF8 : null,
            WorkingDirectory = Path.GetDirectoryName(enginePath)!
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                     "-File", enginePath }.Concat(arguments))
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException("Windows could not start DiskJanitor.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await errors);
    }
}
