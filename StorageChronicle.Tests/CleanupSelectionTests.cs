using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class CleanupSelectionTests
{
    private static CleanupEntry E(string id, string path, string rule, int rank, long length, long? allocated, string? identity = null) =>
        CleanupPlanTests.Entry(id, path, length, identity ?? "", rule, rank) with { AllocatedBytes = allocated, RuleLabel = rule };

    private static CleanupPlan MixedPlan()
    {
        string shared = new('c', 40);
        return CleanupPlanTests.Plan(
            E("a1", @"C:\Fixture\pip\a.whl", "pip", 0, 1000, 4096),
            E("a2", @"C:\Fixture\pip\b.whl", "pip", 0, 2000, null),            // unknown allocation
            E("a3", @"C:\Fixture\pip\linked.bin", "pip", 0, 500, 512, shared),
            E("b1", @"C:\Fixture\temp\linked.bin", "temp", 1, 500, 512, shared), // duplicate identity, later priority
            E("b2", @"C:\Fixture\temp\z.tmp", "temp", 1, 300, 4096)) with
        {
            Skipped = [new(@"C:\Fixture\temp\locked.tmp", "exclusive access failed")]
        };
    }

    [Fact]
    public void FilesCountOnceAtTheirEarliestApprovedPriority()
    {
        var plan = MixedPlan();
        var selection = CleanupSelection.All(plan);
        var groups = CleanupReview.Groups(selection);

        Assert.Equal(["pip", "temp"], groups.Select(group => group.RuleId));
        var pip = groups[0];
        var temp = groups[1];
        Assert.Equal((3, 3), (pip.EligibleCount, pip.SelectedCount));
        Assert.Equal((1, 1), (temp.EligibleCount, temp.SelectedCount)); // the duplicate belongs to pip
        Assert.Equal(1, temp.DuplicateCount);

        var estimate = CleanupReview.Estimate(selection);
        Assert.Equal(4, estimate.Count);
        Assert.Equal(1000 + 2000 + 500 + 300, estimate.LengthBytes);
        Assert.Equal(4096 + 2000 + 512 + 4096, estimate.EstimatedBytes); // allocation where known, else length
        Assert.Equal(1, estimate.UnknownAllocationCount);
        Assert.True(estimate.IsEstimate);
    }

    [Fact]
    public void TriStateInclusionFollowsFileSelection()
    {
        var plan = MixedPlan();
        var selection = CleanupSelection.All(plan).Exclude("a2");
        var pip = CleanupReview.Groups(selection)[0];
        Assert.Null(pip.Inclusion);
        Assert.Equal(2, pip.SelectedCount);

        selection = CleanupReview.SetGroup(selection, "pip", include: false);
        Assert.False(CleanupReview.Groups(selection)[0].Inclusion);
        Assert.True(CleanupReview.Groups(selection)[1].Inclusion);
        selection = CleanupReview.SetGroup(selection, "pip", include: true);
        Assert.True(CleanupReview.Groups(selection)[0].Inclusion);
    }

    [Fact]
    public void SkippedItemsAreSeparateAndNeverSelectable()
    {
        var plan = MixedPlan();
        var selection = CleanupSelection.All(plan);
        Assert.DoesNotContain(selection.SelectedIds, id => id.Contains("locked"));
        Assert.Single(plan.Skipped);
        Assert.Throws<ArgumentException>(() => selection.Include("locked"));
    }

    [Fact]
    public void FilterAndSortAffectDisplayOnly()
    {
        var plan = MixedPlan();
        var selection = CleanupSelection.All(plan).Exclude("b2");
        var view = CleanupReview.Query(selection, filter: "pip", CleanupSort.SizeDescending);

        Assert.Equal(["a2", "a1", "a3"], view.VisibleIds);
        Assert.Equal(0, view.HiddenSelectedCount); // b1 is a duplicate owned by pip, b2 is excluded
        Assert.Equal(selection.SelectedIds, CleanupSelection.All(plan).Exclude("b2").SelectedIds);

        var none = CleanupReview.Query(selection, filter: "z.tmp", CleanupSort.Path);
        Assert.Equal(["b2"], none.VisibleIds);
        Assert.Equal(3, none.HiddenSelectedCount);

        // Sorting and filtering never change the selection.
        var after = CleanupReview.Query(selection, filter: "", CleanupSort.Priority);
        Assert.Equal(["a1", "a2", "a3", "b1", "b2"], after.VisibleIds);
        Assert.Equal(["a1", "a2", "a3", "b1"], selection.SelectedIds);
    }

    [Fact]
    public void ExclusionsSurviveSortingAndPagingAcrossLargeInventories()
    {
        var entries = Enumerable.Range(0, 20_000)
            .Select(i => E($"e{i}", $@"C:\Fixture\큰 폴더\{i % 13}\파일-{i}.tmp", $"rule{i % 4}", i % 4, i + 1, null))
            .ToArray();
        var plan = CleanupPlanTests.Plan(entries);
        var selection = CleanupSelection.All(plan);
        for (int i = 0; i < 20_000; i += 7)
            selection = selection.Exclude($"e{i}");
        var sorted = CleanupReview.Query(selection, "", CleanupSort.SizeDescending);
        var page = sorted.VisibleIds.Skip(5000).Take(100).ToArray();
        Assert.Equal(100, page.Length);
        Assert.Equal(20_000 - 2858, CleanupReview.Estimate(selection).Count);
        Assert.All(page.Where(id => int.Parse(id[1..]) % 7 == 0), id => Assert.False(selection.IsSelected(id)));
    }

    [Fact]
    public void EmptyAndPartialInventoriesAreDescribed()
    {
        var empty = CleanupPlanTests.Plan();
        Assert.Empty(CleanupReview.Groups(CleanupSelection.All(empty)));
        Assert.Equal(0, CleanupReview.Estimate(CleanupSelection.All(empty)).Count);
        var partial = MixedPlan() with { Complete = false, Warnings = ["time limit"] };
        Assert.False(CleanupReview.Estimate(CleanupSelection.All(partial)).Runnable);
    }
}
