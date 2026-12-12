using System.Diagnostics;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class CleanupLifecycleTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-12T01:00:00Z");

    private static CleanupResult Result(CleanupStatus status, string run = "r1") => new(
        1, run, null, "System", null, "Manual", CleanupMode.ReachTarget, status, null, 2, 200, 1, 100, 0,
        100, 200, Start, Start.AddMinutes(1), [], [], 42, Start, Start.AddMinutes(1));

    [Fact]
    public void ParsesProgressPlanDifferenceAndResultEvents()
    {
        var progress = CleanupEventStream.Parse("""@@DJ1 {"v":1,"run":"r1","type":"progress","phase":"execute","rule":"pip","removed":3,"removedBytes":30,"skipped":1}""");
        Assert.Equal(("execute", 3, 30L, 1), (progress.Progress!.Phase, progress.Progress.Removed, progress.Progress.RemovedBytes, progress.Progress.Skipped));
        var plan = CleanupEventStream.Parse($$"""@@DJ1 {"v":1,"run":"r1","type":"plan","planId":"{{new string('a', 32)}}","digest":"{{new string('b', 64)}}"}""");
        Assert.Equal(new string('b', 64), plan.PlanDigest);
        var difference = CleanupEventStream.Parse("""@@DJ1 {"v":1,"run":"r1","type":"difference","new":2,"changed":1,"missing":0,"examples":["C:\\a"]}""");
        Assert.Equal((2, 1), (difference.NewCount, difference.ChangedCount));
        var result = CleanupEventStream.Parse("""@@DJ1 {"v":1,"run":"r1","type":"result","result":{"schemaVersion":1,"runId":"r1","drive":"System","source":"Manual","status":"Cancelled","selectedCount":3,"selectedBytes":30,"removedCount":1,"removedBytes":10,"skippedCount":0,"startedUtc":"2026-12-12T01:00:00Z"}}""");
        Assert.Equal(CleanupStatus.Cancelled, result.Result!.Status);
    }

    [Fact]
    public void AStopOnAChangedReviewedFileIsReadAsReviewRequired()
    {
        var stopped = CleanupEventStream.Parse("""@@DJ1 {"v":1,"run":"r1","type":"result","result":{"schemaVersion":1,"runId":"r1","drive":"System","source":"Manual","status":"Partial","selectedCount":3,"selectedBytes":30,"removedCount":1,"removedBytes":10,"skippedCount":0,"startedUtc":"2026-12-12T01:00:00Z","reviewRequired":true,"unattemptedCount":1,"offendingEntry":{"id":"e1","path":"C:\\fixture\\B.tmp","ruleId":"old-temp","code":"identity-changed","message":"file replaced since review"}}}""").Result!;
        Assert.Equal(CleanupStatus.Partial, stopped.Status);
        Assert.True(stopped.ReviewRequired);
        Assert.Equal(1, stopped.UnattemptedCount);
        Assert.Equal(("e1", "identity-changed"), (stopped.OffendingEntry!.Id, stopped.OffendingEntry.Code));
        Assert.Equal(CleanupStatus.Partial, CleanupOutcome.Evaluate("r1", "System", 0, stopped, [], Start, Start).Status);

        // Older records without the new fields still read, as not requiring review.
        var older = CleanupEventStream.Parse("""@@DJ1 {"v":1,"run":"r1","type":"result","result":{"schemaVersion":1,"runId":"r1","drive":"System","source":"Manual","status":"Partial","selectedCount":3,"selectedBytes":30,"removedCount":1,"removedBytes":10,"skippedCount":1,"startedUtc":"2026-12-12T01:00:00Z"}}""").Result!;
        Assert.False(older.ReviewRequired);
        Assert.Null(older.OffendingEntry);
        Assert.Null(older.UnattemptedCount);
    }

    [Fact]
    public void AFailedFinalMeasurementLeavesTheChangeUnknownAndKeepsRealDeltas()
    {
        var unknown = CleanupEventStream.Parse("""@@DJ1 {"v":1,"run":"r1","type":"result","result":{"schemaVersion":1,"runId":"r1","drive":"System","source":"Manual","mode":"AllSelected","status":"SelectionCompleted","selectedCount":2,"selectedBytes":200,"removedCount":2,"removedBytes":200,"skippedCount":0,"freeBeforeBytes":5000,"freeAfterBytes":null,"lastObservedFreeBytes":5100,"measurementWarning":"Final free space unavailable (fixture). The measured change is unknown.","startedUtc":"2026-12-12T01:00:00Z"}}""").Result!;
        Assert.Null(unknown.FreeAfterBytes);
        Assert.Null(unknown.MeasuredFreeChangeBytes); // never the stale 5100 - 5000
        Assert.Equal(5100, unknown.LastObservedFreeBytes);
        Assert.Equal((2, 200L), (unknown.RemovedCount, unknown.RemovedBytes));
        Assert.Contains("unavailable", unknown.MeasurementWarning);

        // Real measurements keep zero and negative deltas visible.
        var zero = Result(CleanupStatus.SelectionCompleted) with { FreeBeforeBytes = 0, FreeAfterBytes = 0 };
        Assert.Equal(0, zero.MeasuredFreeChangeBytes);
        var negative = Result(CleanupStatus.SelectionCompleted) with { FreeBeforeBytes = 1000, FreeAfterBytes = 900 };
        Assert.Equal(-100, negative.MeasuredFreeChangeBytes);
        Assert.Null(negative.MeasurementWarning); // older records have no warning
    }

    [Theory]
    [InlineData("@@DJ1 {")]
    [InlineData("@@DJ1 {\"v\":2,\"run\":\"r1\",\"type\":\"progress\"}")]
    [InlineData("@@DJ1 {\"v\":1,\"type\":\"progress\"}")]
    [InlineData("@@DJ1 {\"v\":1,\"run\":\"r1\",\"type\":\"result\",\"result\":{\"status\":\"Exploded\"}}")]
    public void MalformedEventsAreRejected(string line) =>
        Assert.Throws<InvalidDataException>(() => CleanupEventStream.Parse(line));

    [Fact]
    public void MissingTerminalEventIsAFailureEvenWithExitCodeZero()
    {
        var outcome = CleanupOutcome.Evaluate("r1", "System", 0, null, [], Start, Start.AddSeconds(5));
        Assert.Equal(CleanupStatus.Failed, outcome.Status);
        Assert.Contains("without a final report", outcome.StopReason);
    }

    [Fact]
    public void MalformedProtocolIsAFailure()
    {
        var outcome = CleanupOutcome.Evaluate("r1", "System", 0, Result(CleanupStatus.SelectionCompleted), ["bad line"], Start, Start);
        Assert.Equal(CleanupStatus.Failed, outcome.Status);
    }

    [Fact]
    public void NonZeroExitCannotReportSuccess()
    {
        var outcome = CleanupOutcome.Evaluate("r1", "System", 1, Result(CleanupStatus.TargetReached), [], Start, Start);
        Assert.Equal(CleanupStatus.Failed, outcome.Status);
        Assert.Equal(CleanupStatus.Busy, CleanupOutcome.Evaluate("r1", "System", 0, Result(CleanupStatus.Busy), [], Start, Start).Status);
        Assert.Equal(CleanupStatus.Failed, CleanupOutcome.Evaluate("r2", "System", 0, Result(CleanupStatus.TargetReached), [], Start, Start).Status);
    }

    [Fact]
    public void RestartLabelsUnfinishedRunsInterruptedAndKeepsProgress()
    {
        var running = Result(CleanupStatus.Running) with { RemovedCount = 7 };
        var classified = CleanupRunRecords.Classify(running, (_, _) => false);
        Assert.Equal(CleanupStatus.Interrupted, classified.Status);
        Assert.Contains("7 file", classified.StopReason);
        Assert.Equal(CleanupStatus.Running, CleanupRunRecords.Classify(running, (pid, start) => pid == 42 && start == Start).Status);
    }

    [Fact]
    public void ReadsTheLatestRecordAndIgnoresTornFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string directory = CleanupRunRecords.DirectoryFor(root.FullName, "System");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "old.json"), System.Text.Json.JsonSerializer.Serialize(
                Result(CleanupStatus.TargetReached, "old") with { FinishedUtc = Start }, CleanupRunRecords.Options));
            File.WriteAllText(Path.Combine(directory, "new.json"), System.Text.Json.JsonSerializer.Serialize(
                Result(CleanupStatus.Running, "new") with { FinishedUtc = null, LastUpdateUtc = Start.AddHours(1) }, CleanupRunRecords.Options));
            File.WriteAllText(Path.Combine(directory, "torn.json"), "{\"schemaVersion\":1,\"runId\":");
            var latest = CleanupRunRecords.ReadLatest(directory, (_, _) => false);
            Assert.Equal("new", latest?.RunId);
            Assert.Equal(CleanupStatus.Interrupted, latest?.Status);
            Assert.Null(CleanupRunRecords.ReadLatest(Path.Combine(root.FullName, "missing"), (_, _) => false));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void OversizedDiagnosticsStayBounded()
    {
        var log = new BoundedLog(1000);
        for (int i = 0; i < 10_000; i++)
            log.Add($"line {i} " + new string('x', 50));
        string text = log.ToString();
        Assert.True(log.Truncated);
        Assert.True(text.Length < 1200);
        Assert.Contains("line 9999", text);
        Assert.DoesNotContain("line 0 ", text);
    }

    [Fact]
    public void MeasuredChangeIsSeparateFromSummedSizes()
    {
        var result = Result(CleanupStatus.TargetReached) with { RemovedBytes = 500, FreeBeforeBytes = 1000, FreeAfterBytes = 1300 };
        Assert.Equal(300, result.MeasuredFreeChangeBytes);
        Assert.Null((result with { FreeAfterBytes = null }).MeasuredFreeChangeBytes);
    }

    [Fact]
    public async Task IsolatedEngineLifecycleHarnessPasses()
    {
        if (!OperatingSystem.IsWindows())
            return; // The engine is Windows PowerShell only.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                     RepositoryFiles.Path("scripts", "tests", "Test-JanitorLifecycle.ps1") })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await process.WaitForExitAsync(timeout.Token);
        string report = string.Join(Environment.NewLine, (await output).Split('\n').Where(line => !line.StartsWith("@@DJ1", StringComparison.Ordinal)));
        Assert.True(process.ExitCode == 0, report + await errors);
        Assert.Contains("Lifecycle checks failed: 0", report);
    }
}
