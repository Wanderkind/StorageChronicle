using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class CleanupRuleTests
{
    [Theory]
    [InlineData("*.tmp", "report.TMP", true)]
    [InlineData("*.tmp", "report.tmp.keep", false)]
    [InlineData("backup-????.zip", "backup-2024.zip", true)]
    [InlineData("backup-????.zip", "backup-24.zip", false)]
    [InlineData("a.b", "aXb", false)]
    [InlineData("섬네일*", "섬네일 캐시.db", true)]
    public void PatternsMatchAnchoredFileNamesOnly(string pattern, string name, bool expected) =>
        Assert.Equal(expected, CleanupRules.Matches(pattern, name));

    [Theory]
    [InlineData(@"sub\*.tmp")]
    [InlineData("*.[tT]mp")]
    [InlineData("C:*.tmp")]
    [InlineData("")]
    [InlineData(" *.tmp")]
    public void PatternsCannotNameFoldersOrUseOtherSyntax(string name) =>
        Assert.False(CleanupRules.TryValidate(new(name, false, 0, 30), out _));

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 30)]
    [InlineData(true, 33, 30)]
    [InlineData(false, 2, 30)]
    public void RecursionAgeAndDepthAreExplicit(bool recurse, int depth, int days) =>
        Assert.False(CleanupRules.TryValidate(new("*.tmp", recurse, depth, days), out _));

    [Fact]
    public void ValidPatternRulesIncludeFutureFiles()
    {
        Assert.True(CleanupRules.TryValidate(new("*.log", true, 3, 7), out _));
        var group = new DiskJanitorDataGroup(@"E:\Logs", "pattern", new string('a', 64), [], new("*.log", true, 3, 7));
        var description = CleanupRules.Describe(group);
        Assert.Equal(CleanupRuleKind.FilenamePattern, description.Kind);
        Assert.True(description.IncludesFutureFiles);
        Assert.Contains("includes future files", group.Label);
        Assert.False(CleanupRules.Describe(new DiskJanitorDataGroup(@"E:\Old", "exact", new string('a', 64), [])).IncludesFutureFiles);
    }

    [Fact]
    public void AgeCutoffIsWholeDaysInUtc()
    {
        var now = new DateTime(2026, 12, 12, 5, 53, 0, DateTimeKind.Utc);
        Assert.Equal(now.AddDays(-30), CleanupRules.CutoffUtc(now, 30));
        Assert.Equal(now.AddDays(-1), CleanupRules.CutoffUtc(now, 0)); // never younger than one day
    }

    [Theory]
    [InlineData("lichess_db_standard_rated_????-??.pgn*")]
    [InlineData("lichess_db_standard_rated_*.pgn*")]
    [InlineData("lichess_db_standard_rated_????-??.pgn")]
    public void LegacyMonthlyRuleIsNotReplacedByABroaderWildcard(string candidate)
    {
        Assert.False(CleanupRules.LegacyLichessEquivalent(candidate, out string reason));
        Assert.Contains("legacy rule", reason);
        // The legacy matcher itself is unchanged.
        Assert.Matches(CleanupRules.LegacyLichessName, "lichess_db_standard_rated_2024-01.pgn.zst");
        Assert.DoesNotMatch(CleanupRules.LegacyLichessName, "lichess_db_standard_rated_2024-13.pgn");
    }

    [Fact]
    public void SystemRulesKeepTheirRestrictions()
    {
        var builtIn = CleanupRules.Describe(DiskJanitorPriorities.Defaults[2]);
        Assert.Equal(CleanupRuleKind.ApplicationCache, builtIn.Kind);
        Assert.Contains("System drive", builtIn.Restriction);
    }

    [Fact]
    public void PatternGroupsNeedVersionFourAndAFolderApproval()
    {
        string volume = new('a', 64);
        var pattern = new DiskJanitorDataGroup(@"E:\Cache", "pattern", new string('b', 64), [], new("*.tmp", false, 0, 7));
        var plan = DiskJanitorDataPlan.EmptyFor(@"E:\") with { VolumeIdentity = volume, Groups = [pattern] };
        var parsed = DiskJanitorDataPlan.Parse(plan.ToPreviewJson());
        Assert.Equal(4, parsed.Version);
        Assert.Equal(@"E:\", parsed.RootPath);
        Assert.Equal("*.tmp", Assert.Single(parsed.Groups).Pattern?.Name);

        // A pattern on another drive letter, or without its folder approval, is rejected.
        Assert.Throws<InvalidDataException>(() => DiskJanitorDataPlan.Parse(plan.ToPreviewJson().Replace(@"E:\\Cache", @"F:\\Cache")));
        Assert.Throws<ArgumentException>(() => (plan with { Groups = [pattern with { FolderIdentity = null }] }).ToPreviewJson());
        // Old D: plans keep their version and semantics.
        Assert.Equal(3, DiskJanitorDataPlan.Parse(DiskJanitorDataPlan.Empty.ToPreviewJson()).Version);
    }
}
