using System.Text;
using StorageChronicle.Core;

namespace StorageChronicle.Tests;

public sealed class CleanupPlanTests
{
    internal const string VolumeId = @"\\?\Volume{00000000-0000-0000-0000-000000000001}\|1a2b3c4d|NTFS";

    internal static CleanupEntry Entry(string id, string path, long length = 100, string identity = "",
        string rule = "pip", int rank = 0, long written = 132000000000000000) =>
        new(id, rule, "Fixture rule", rank, path,
            identity.Length == 0 ? Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(
                Encoding.UTF8.GetBytes(path))) : identity,
            null, length, written, length, "older than 1 hour");

    internal static CleanupPlan Plan(params CleanupEntry[] entries) => new(
        CleanupPlan.CurrentSchema, "2.0.0", new string('a', 32), DateTimeOffset.Parse("2026-12-12T00:00:00Z"),
        "System", VolumeId, @"C:\", new string('1', 64), new string('2', 64), true, [],
        20L * CleanupPolicy.GiB, 18L * CleanupPolicy.GiB, entries.Length, entries.Sum(e => e.Length), entries, []);

    private static CleanupRequest Request(CleanupPlan plan, byte[] bytes, params string[] selected) => new(
        CleanupRequest.CurrentSchema, plan.PlanId, CleanupPlanSerializer.Digest(bytes), selected,
        CleanupMode.ReachTarget, null, plan.TargetBytes, plan.VolumeId);

    [Fact]
    public void PlanRoundTripsAndDigestCoversExactBytes()
    {
        var plan = Plan(Entry("e1", @"C:\Users\Example\AppData\Local\pip\cache\http\a"));
        byte[] bytes = CleanupPlanSerializer.Serialize(plan);
        var parsed = CleanupPlanSerializer.Parse(bytes);
        Assert.Equal(plan.PlanId, parsed.PlanId);
        Assert.Equal(plan.Entries[0], parsed.Entries[0]);
        byte[] changed = (byte[])bytes.Clone();
        changed[^2] ^= 1;
        Assert.NotEqual(CleanupPlanSerializer.Digest(bytes), CleanupPlanSerializer.Digest(changed));
        Assert.Matches("^[0-9a-f]{64}$", CleanupPlanSerializer.Digest(bytes));
    }

    [Fact]
    public void NewEligibleFileRequiresReview()
    {
        var a = Entry("e1", @"C:\Fixture\a.tmp");
        var b = Entry("e2", @"C:\Fixture\b.tmp");
        var reviewed = Plan(a, b);
        var fresh = Plan(a, b, Entry("e3", @"C:\Fixture\c.tmp"));

        var difference = CleanupPlanComparer.Compare(reviewed, fresh, ["e1"]);

        Assert.True(difference.RequiresReview);
        Assert.Equal(@"C:\Fixture\c.tmp", Assert.Single(difference.NewEntries).Path);
        Assert.Empty(difference.ChangedSelected);
        Assert.Contains("newly eligible", difference.Summary());
    }

    [Fact]
    public void SamePathReplacementSurvives()
    {
        var a = Entry("e1", @"C:\Fixture\a.tmp", identity: new string('a', 40));
        var replaced = a with { Identity = new string('b', 40) };
        var touched = a with { LastWriteFileTimeUtc = a.LastWriteFileTimeUtc + 1 };
        var grown = a with { Length = a.Length + 1 };

        foreach (var fresh in new[] { replaced, touched, grown })
        {
            var difference = CleanupPlanComparer.Compare(Plan(a), Plan(fresh), ["e1"]);
            Assert.True(difference.RequiresReview);
            Assert.Single(difference.ChangedSelected);
        }

        // A replacement of an excluded file is not selected, so it can never be deleted by this request.
        var b = Entry("e2", @"C:\Fixture\b.tmp");
        var unselectedChange = CleanupPlanComparer.Compare(Plan(a, b), Plan(a, b with { Identity = new string('c', 40) }), ["e1"]);
        Assert.False(unselectedChange.RequiresReview);
    }

    [Fact]
    public void ChangedSettingsInvalidatePlan()
    {
        var plan = Plan(Entry("e1", @"C:\Fixture\a.tmp"));
        var current = new CleanupRevisions(plan.SettingsRevision, new string('9', 64));
        var error = Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.RequireCurrent(plan, current));
        Assert.Contains("changed", error.Message);
        CleanupPlanValidator.RequireCurrent(plan, new CleanupRevisions(plan.SettingsRevision, plan.PrioritiesRevision));
    }

    [Fact]
    public void ExcludedItemNeverReturns()
    {
        var a = Entry("e1", @"C:\Fixture\a.tmp");
        var b = Entry("e2", @"C:\Fixture\b.tmp");
        var plan = Plan(a, b);
        var selection = CleanupSelection.All(plan).Exclude("e2");

        // The request contains only the selected entry.
        Assert.Equal(["e1"], selection.SelectedIds);

        // A later preview with the same file keeps it excluded by identity.
        var later = Plan(a with { Id = "x1" }, b with { Id = "x2" });
        var carried = selection.CarryTo(later);
        Assert.Equal(["x1"], carried.SelectedIds);
        Assert.Empty(carried.NeedsDecision);

        // A changed identity needs a fresh decision and is not silently included.
        var changed = Plan(a with { Id = "y1" }, b with { Id = "y2", Identity = new string('d', 40) });
        var decided = selection.CarryTo(changed);
        Assert.Equal(["y1"], decided.SelectedIds);
        Assert.Equal(["y2"], decided.NeedsDecision);
    }

    [Fact]
    public void LegacyEngineCannotExecuteNewPlan()
    {
        Assert.False(CleanupEngineCompatibility.Evaluate(["ordered-cleanup-v1", "drive-controls-v3"], "1.0.0").CanRun);
        var current = CleanupEngineCompatibility.Evaluate(
            ["ordered-cleanup-v1", "drive-controls-v3", CleanupEngineCompatibility.RequiredCapability], CleanupPlan.EngineVersion);
        Assert.True(current.CanRun);

        var plan = Plan(Entry("e1", @"C:\Fixture\a.tmp")) with { SchemaVersion = CleanupPlan.CurrentSchema + 1 };
        byte[] bytes = CleanupPlanSerializer.Serialize(plan);
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(bytes));
    }

    [Fact]
    public void RequestValidationRejectsUnsafeRequests()
    {
        var plan = Plan(Entry("e1", @"C:\Fixture\a.tmp"), Entry("e2", @"C:\Fixture\b.tmp"));
        byte[] bytes = CleanupPlanSerializer.Serialize(plan);
        var good = Request(plan, bytes, "e1");
        CleanupPlanValidator.ValidateRequest(plan, good);

        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { Selected = ["e1", "e1"] }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { Selected = ["e9"] }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { Selected = [] }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { PlanId = new string('b', 32) }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { VolumeId = "other" }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { TargetBytes = 1 }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { Mode = CleanupMode.FreeAmount }));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan, good with { RequestedBytes = 5 }));
        CleanupPlanValidator.ValidateRequest(plan, good with { Mode = CleanupMode.FreeAmount, RequestedBytes = 5 });
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan with { Complete = false }, good));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan with { TotalBytes = 1 }, good));
        Assert.Throws<InvalidDataException>(() => CleanupPlanValidator.ValidateRequest(plan with { EntryCount = 3 }, good));
    }

    [Fact]
    public void PlanParsingRejectsMalformedOrDuplicatedEntries()
    {
        var a = Entry("e1", @"C:\Fixture\a.tmp");
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(
            CleanupPlanSerializer.Serialize(Plan(a, a with { Id = "e2" }))));
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(
            CleanupPlanSerializer.Serialize(Plan(a, a with { Path = @"C:\Fixture\b.tmp" }))));
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(
            CleanupPlanSerializer.Serialize(Plan(a with { Path = @"C:\Fixture\..\a.tmp" }))));
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(
            CleanupPlanSerializer.Serialize(Plan(a with { Path = @"relative\a.tmp" }))));
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(
            CleanupPlanSerializer.Serialize(Plan(a with { Identity = "nothex" }))));
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse("{"u8.ToArray()));
        byte[] valid = CleanupPlanSerializer.Serialize(Plan(a));
        Assert.Throws<InvalidDataException>(() => CleanupPlanSerializer.Parse(valid[..(valid.Length / 2)]));
    }
}
