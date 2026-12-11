using System.Globalization;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class CleanupPolicyTests
{
    private const long GiB = CleanupPolicy.GiB;

    [Fact]
    public void ManualRunNeverIgnoresTheTarget()
    {
        // Regression pin: preview.7 engines set $ignoreTarget for every manual run above the
        // target, so a manual run could remove every eligible item. Interactive runs must stop.
        string engine = File.ReadAllText(RepositoryFiles.Path("scripts", "diskjanitor", "Invoke-DiskJanitor.ps1"));
        string data = File.ReadAllText(RepositoryFiles.Path("scripts", "diskjanitor", "DataDriveCleanup.ps1"));
        Assert.DoesNotMatch(@"\$ignoreTarget\s*=\s*\(\$Force\s+-or\s+\$Manual\)", engine);
        Assert.DoesNotMatch(@"\$ignoreTarget\s*=\s*\$ManualRun", data);
    }

    [Theory]
    [InlineData(20, 20, true)]   // equality at target stops
    [InlineData(21, 20, true)]
    public void ReachTargetStopsAtOrAboveTarget(long freeGiB, long targetGiB, bool stop)
    {
        var decision = CleanupPolicy.Evaluate(CleanupMode.ReachTarget, 10 * GiB, freeGiB * GiB, targetGiB * GiB, null);
        Assert.Equal(stop, decision.Stop);
        Assert.Equal(CleanupStatus.TargetReached, decision.Status);
    }

    [Fact]
    public void ReachTargetContinuesOneByteShort()
    {
        var decision = CleanupPolicy.Evaluate(CleanupMode.ReachTarget, 10 * GiB, 20 * GiB - 1, 20 * GiB, null);
        Assert.False(decision.Stop);
    }

    [Fact]
    public void FreeAmountMeasuresGainSinceStart()
    {
        long start = 22 * GiB;
        Assert.False(CleanupPolicy.Evaluate(CleanupMode.FreeAmount, start, start + GiB - 1, 20 * GiB, GiB).Stop);
        Assert.True(CleanupPolicy.Evaluate(CleanupMode.FreeAmount, start, start + GiB, 20 * GiB, GiB).Stop);
        // A negative free-space delta (another program writing) never counts as progress.
        Assert.False(CleanupPolicy.Evaluate(CleanupMode.FreeAmount, start, start - 5 * GiB, 20 * GiB, GiB).Stop);
        // Concurrent external frees count, because the goal is measured free space.
        Assert.True(CleanupPolicy.Evaluate(CleanupMode.FreeAmount, start, start + 2 * GiB, 20 * GiB, GiB).Stop);
    }

    [Fact]
    public void AllSelectedOnlyStopsWhenSelectionIsExhausted()
    {
        Assert.False(CleanupPolicy.Evaluate(CleanupMode.AllSelected, 22 * GiB, 40 * GiB, 20 * GiB, null).Stop);
    }

    [Fact]
    public void RunIsDisabledAtTargetAndForEmptySelections()
    {
        Assert.False(CleanupPolicy.CanRun(CleanupMode.ReachTarget, 20 * GiB, 20 * GiB, 3, null).Allowed);
        Assert.True(CleanupPolicy.CanRun(CleanupMode.ReachTarget, 18 * GiB, 20 * GiB, 3, null).Allowed);
        Assert.False(CleanupPolicy.CanRun(CleanupMode.AllSelected, 18 * GiB, 20 * GiB, 0, null).Allowed);
        Assert.True(CleanupPolicy.CanRun(CleanupMode.FreeAmount, 22 * GiB, 20 * GiB, 1, GiB).Allowed);
        Assert.False(CleanupPolicy.CanRun(CleanupMode.FreeAmount, 22 * GiB, 20 * GiB, 1, null).Allowed);
        Assert.True(CleanupPolicy.CanRun(CleanupMode.AllSelected, 22 * GiB, 20 * GiB, 2, null).Allowed);
    }

    [Fact]
    public void ProjectionShowsStoppingPointOvershootAndShortfall()
    {
        // 18 GiB free, 20 GiB target: needs about 2 GiB.
        var projection = CleanupPolicy.Project(CleanupMode.ReachTarget, 18 * GiB, 20 * GiB, null,
            [GiB, GiB / 2, 3 * GiB, GiB]);
        Assert.Equal(3, projection.EntriesNeeded);
        Assert.Equal(2 * GiB, projection.BytesNeeded);
        Assert.Equal(18 * GiB + 4 * GiB + GiB / 2, projection.ProjectedFreeBytes);
        Assert.Equal(2 * GiB + GiB / 2, projection.PossibleOvershootBytes); // the large last file
        Assert.Equal(0, projection.ShortfallBytes);

        var shortfall = CleanupPolicy.Project(CleanupMode.ReachTarget, 18 * GiB, 20 * GiB, null, [GiB / 2]);
        Assert.Equal(GiB + GiB / 2, shortfall.ShortfallBytes);
        Assert.Equal(1, shortfall.EntriesNeeded);

        var amount = CleanupPolicy.Project(CleanupMode.FreeAmount, 22 * GiB, 20 * GiB, GiB, [GiB / 2, GiB / 2, GiB]);
        Assert.Equal(2, amount.EntriesNeeded);
        Assert.Equal(23 * GiB, amount.ProjectedFreeBytes);

        var all = CleanupPolicy.Project(CleanupMode.AllSelected, 22 * GiB, 20 * GiB, null, [GiB, GiB]);
        Assert.Equal(2, all.EntriesNeeded);
        Assert.Equal(24 * GiB, all.ProjectedFreeBytes);

        var empty = CleanupPolicy.Project(CleanupMode.AllSelected, 22 * GiB, 20 * GiB, null, []);
        Assert.Equal(0, empty.EntriesNeeded);
    }

    [Theory]
    [InlineData("1", "en-US", 1073741824L)]
    [InlineData("1.5", "en-US", 1610612736L)]
    [InlineData("1,5", "de-DE", 1610612736L)]
    [InlineData("2", "ko-KR", 2147483648L)]
    public void ParsesLocalizedPositiveAmounts(string input, string culture, long expected)
    {
        Assert.True(CleanupPolicy.TryParseGiB(input, CultureInfo.GetCultureInfo(culture), out long bytes, out _));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1e400")]
    [InlineData("99999999999999")]
    [InlineData("NaN")]
    public void RejectsImpossibleAmounts(string input)
    {
        Assert.False(CleanupPolicy.TryParseGiB(input, CultureInfo.InvariantCulture, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
