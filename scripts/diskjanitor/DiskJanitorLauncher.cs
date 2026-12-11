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
            if (!AnyScheduleEnabled(settings.GetValueNames(), name => settings.GetValue(name, null)))
                return 0; // every drive is off: never start PowerShell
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

    // System and Data default to on (their historical default); enrolled drives default to off.
    internal static bool AnyScheduleEnabled(string[] names, Func<string, object> read)
    {
        if (IsEnabled(read("SystemSchedule") ?? "1:30") || IsEnabled(read("DataSchedule") ?? "1:30"))
            return true;
        foreach (string name in names)
        {
            if (Regex.IsMatch(name, @"\AVolume[0-9a-f]{16}Schedule\z") && IsEnabled(read(name) ?? "0:30"))
                return true;
        }
        return false;
    }

    private static bool IsEnabled(object stored)
    {
        var value = stored as string;
        var match = Regex.Match(value ?? "", @"\A1:([1-9][0-9]{0,3})\z");
        int minutes;
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out minutes) && minutes <= 1440;
    }
}
