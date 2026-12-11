using System.Diagnostics;
using System.IO;
using System.Text;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>The outcome of one engine invocation that speaks the cleanup event protocol.</summary>
internal sealed record EngineRun(
    int ExitCode,
    string RunId,
    IReadOnlyList<CleanupEvent> Events,
    CleanupResult Result,
    string Diagnostics,
    DateTimeOffset Started,
    DateTimeOffset Finished)
{
    public CleanupEvent? Plan => Events.LastOrDefault(item => item.Type == "plan");
    public CleanupEvent? Difference => Events.LastOrDefault(item => item.Type == "difference");
}

/// <summary>
/// Starts the DiskJanitor engine without a console window and streams its output. Cancellation
/// signals the engine to stop at its next safe boundary and then waits for its final report;
/// it never kills the engine or any other PowerShell process.
/// </summary>
internal static class DiskJanitorProcess
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private static ProcessStartInfo StartInfo(string enginePath, IEnumerable<string> arguments, bool utf8)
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
        return start;
    }

    /// <summary>Runs a read-only helper command (step approvals) and returns bounded output.</summary>
    internal static async Task<(int ExitCode, string Output, string Errors)> RunAsync(
        string enginePath, IEnumerable<string> arguments, bool utf8)
    {
        using var process = Process.Start(StartInfo(enginePath, arguments, utf8))
            ?? throw new IOException("Windows could not start DiskJanitor.");
        var output = new BoundedLog();
        var errors = new BoundedLog(64 * 1024);
        await Task.WhenAll(Pump(process.StandardOutput, output.Add), Pump(process.StandardError, errors.Add),
            process.WaitForExitAsync());
        return (process.ExitCode, output.ToString(), errors.ToString());
    }

    /// <summary>Runs a reviewed-plan preview or execution and returns its terminal result.</summary>
    internal static async Task<EngineRun> RunProtocolAsync(string enginePath, string drive, IEnumerable<string> arguments,
        IProgress<CleanupProgress>? progress, CancellationToken cancellation)
    {
        string stopName = @"Local\StorageChronicle-Stop-" + Guid.NewGuid().ToString("N");
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName, out bool created);
        if (!created)
            throw new IOException("Could not create a private stop signal for DiskJanitor.");
        var all = arguments.Concat(["-StopEvent", stopName, "-OwnerPid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var started = DateTimeOffset.UtcNow;
        using var process = Process.Start(StartInfo(enginePath, all, utf8: true))
            ?? throw new IOException("Windows could not start DiskJanitor.");
        using var registration = cancellation.Register(() => stop.Set());

        var events = new List<CleanupEvent>();
        var protocolErrors = new List<string>();
        var diagnostics = new BoundedLog();
        var lastReport = DateTime.MinValue;
        string? lastPhase = null;
        void OnLine(string line)
        {
            if (!CleanupEventStream.IsEvent(line))
            {
                diagnostics.Add(line);
                return;
            }
            try
            {
                var item = CleanupEventStream.Parse(line);
                lock (events) events.Add(item);
                if (item.Progress is { } update && progress is not null &&
                    (update.Phase != lastPhase || DateTime.UtcNow - lastReport >= ProgressInterval))
                {
                    lastPhase = update.Phase;
                    lastReport = DateTime.UtcNow;
                    progress.Report(update);
                }
            }
            catch (InvalidDataException ex)
            {
                lock (protocolErrors) protocolErrors.Add(ex.Message);
                diagnostics.Add(line.Length > 500 ? line[..500] + "…" : line);
            }
        }

        // Never cancel the reads or the wait: the engine must finish its current file and report.
        await Task.WhenAll(Pump(process.StandardOutput, OnLine), Pump(process.StandardError, diagnostics.Add),
            process.WaitForExitAsync());
        var finished = DateTimeOffset.UtcNow;
        string runId = events.FirstOrDefault()?.RunId ?? "unknown";
        var terminal = events.LastOrDefault(item => item.Type == "result")?.Result;
        var result = CleanupOutcome.Evaluate(runId, drive, process.ExitCode, terminal, protocolErrors, started, finished);
        return new(process.ExitCode, runId, events, result, diagnostics.ToString(), started, finished);
    }

    private static async Task Pump(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync() is { } line)
            onLine(line);
    }

    /// <summary>True when the process with this ID is still the one that started at that time.</summary>
    internal static bool ProcessAlive(int processId, DateTimeOffset startedUtc)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return Math.Abs((process.StartTime.ToUniversalTime() - startedUtc.UtcDateTime).TotalSeconds) < 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
