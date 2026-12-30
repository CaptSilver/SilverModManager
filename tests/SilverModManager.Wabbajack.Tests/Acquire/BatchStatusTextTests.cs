using FluentAssertions;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Wabbajack.Acquire;
using SilverModManager.Wabbajack.Cli;
using SilverModManager.Wabbajack.Format;

namespace SilverModManager.Wabbajack.Tests.Acquire;

public class BatchStatusTextTests
{
    private static ArchivePlanRow Row(ArchiveState state, string name)
        => new(new ArchiveEntry(FileIdentity.XxHash64(NexusMods.Hashing.xxHash3.Hash.From((ulong)name.GetHashCode())), 100, name, "", new HttpState(new Uri("https://example.test/" + name), [])), state, null, null, null);

    [Fact]
    public void PlanCountsCountsSignInUnderBrowser()
    {
        var onlySignIn = new ArchivePlan([Row(ArchiveState.SignIn, "forum.7z")]);

        var counts = PlanCounts.Of(onlySignIn);

        counts.Should().Be(new PlanCounts(Have: 0, Automatic: 0, Browser: 1, Manual: 0));
        counts.Total.Should().Be(1);
        BatchStatusText.Describe(new AcquireStatus(null, false, 0, 0, 0, TimeSpan.Zero, [], counts), "List")
            .Should().Contain("Waiting on the browser: 1");
    }

    [Fact]
    public void ArchiveStatePredicatesGroupUserActionStatesConsistently()
    {
        var all = Enum.GetValues<ArchiveState>();

        all.Where(s => s.WaitsForUser()).Should().BeEquivalentTo([ArchiveState.Browser, ArchiveState.SignIn, ArchiveState.Manual]);
        all.Where(s => s.SendsToPage()).Should().BeEquivalentTo([ArchiveState.Browser, ArchiveState.SignIn, ArchiveState.Manual, ArchiveState.Unsupported]);
        all.Where(s => s.NeedsUser()).Should().BeEquivalentTo([ArchiveState.Browser, ArchiveState.SignIn, ArchiveState.Manual, ArchiveState.Unsupported, ArchiveState.GameFileVersion]);
    }

    [Fact]
    public void AFinishedBatchSaysItIsNotRunningAndShowsNoWaitingLinesWithoutAPlan()
    {
        var lines = BatchStatusText.Describe(new AcquireStatus(null, false, 4, 4, 0, TimeSpan.Zero, []), "List");

        lines.Should().Contain("Downloading 'List': not running (the last batch has ended)").And.Contain("Archives: 4 of 4 done");
        lines.Should().NotContain(l => l.StartsWith("Waiting"));
        lines.Should().NotContain(l => l.Contains("failures"));
    }

    [Fact]
    public void TheSpeedIsLeftOutUntilTheBatchHasRunASecond()
    {
        var young = BatchStatusText.Describe(new AcquireStatus(null, true, 1, 4, 2048, TimeSpan.FromMilliseconds(300), []), "List");
        var old = BatchStatusText.Describe(new AcquireStatus(null, true, 1, 4, 2048, TimeSpan.FromSeconds(2), []), "List");

        young.Should().Contain(l => l.StartsWith("Downloaded:") && !l.Contains("average"));
        old.Should().Contain(l => l.StartsWith("Downloaded:") && l.Contains("on average") && l.EndsWith("/s"));
    }

    [Fact]
    public void AFinishedBatchListsWhatStillWaitsOnTheUser()
    {
        var status = new AcquireStatus(null, false, 0, 0, 0, TimeSpan.Zero, [], new PlanCounts(2, 0, 9, 1));

        var lines = BatchStatusText.Describe(status, "List");

        lines.Should().Contain("Downloading 'List': not running (the last batch has ended)")
            .And.Contain("Waiting on the browser: 9").And.Contain("Waiting on you (by hand): 1");
    }
}
