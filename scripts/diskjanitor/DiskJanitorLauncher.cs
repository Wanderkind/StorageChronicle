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
        try
        {
            using (var settings = Registry.CurrentUser.OpenSubKey(@"Software\StorageChronicle\DiskJanitor"))
            {
                if (settings == null)
                    return 1;
                if (!AnyScheduleEnabled(settings.GetValueNames(), name => settings.GetValue(name, null)))
                    return 0; // every drive is off: never start PowerShell
            }
        }
        catch (Exception ex)
        {
            if (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException)
                return 1; // unreadable settings never grant permission
            throw;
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

    // Only an explicitly saved, valid, enabled schedule grants permission. A missing, malformed,
    // out-of-range or unreadable value means off for every drive, System and Data included.
    internal static bool AnyScheduleEnabled(string[] names, Func<string, object> read)
    {
        foreach (string name in names)
        {
            if (Regex.IsMatch(name, @"\A(System|Data|Volume[0-9a-f]{16})Schedule\z") && IsEnabled(SafeRead(read, name)))
                return true;
        }
        return false;
    }

    private static object SafeRead(Func<string, object> read, string name)
    {
        try { return read(name); }
        catch (Exception ex)
        {
            if (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException)
                return null;
            throw;
        }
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
