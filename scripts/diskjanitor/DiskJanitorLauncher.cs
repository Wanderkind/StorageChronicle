using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

internal static class DiskJanitorLauncher
{
    private static int Main()
    {
        using (var settings = Registry.CurrentUser.OpenSubKey(@"Software\StorageChronicle\DiskJanitor"))
        {
            if (settings == null)
                return 1;
            if (!IsEnabled(settings, "SystemSchedule") && !IsEnabled(settings, "DataSchedule"))
                return 0;
        }

        string directory = AppDomain.CurrentDomain.BaseDirectory;
        string dispatcher = Path.Combine(directory, "DiskJanitorSchedule.ps1");
        var script = new FileInfo(dispatcher);
        if (!script.Exists || (script.Attributes & FileAttributes.ReparsePoint) != 0)
            return 1;

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + dispatcher + "\" -Dispatch",
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var process = Process.Start(start))
        {
            if (process == null)
                return 1;
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    private static bool IsEnabled(RegistryKey settings, string key)
    {
        var value = settings.GetValue(key, "1:30") as string;
        var match = Regex.Match(value ?? "", @"\A1:([1-9][0-9]{0,3})\z");
        int minutes;
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out minutes) && minutes <= 1440;
    }
}
