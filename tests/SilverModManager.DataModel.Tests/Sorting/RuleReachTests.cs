using FluentAssertions;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Sorting;
using SilverModManager.MnemonicDB.Abstractions;

namespace SilverModManager.DataModel.Tests.Sorting;

public class RuleReachTests
{
    private static readonly LoadoutItemGroupId A = Id(1), B = Id(2), C = Id(3), D = Id(4);

    [Fact]
    public void AnAfterRuleMakesTheSourceSitAboveTheOther()
    {
        var reach = new RuleReach([new GroupRule(A, B, GroupRuleKind.After)]);

        reach.MustSitAbove(A, B).Should().BeTrue();
        reach.MustSitAbove(B, A).Should().BeFalse();
    }

    [Fact]
    public void ABeforeRuleMakesTheOtherSitAboveTheSource()
    {
        var reach = new RuleReach([new GroupRule(A, B, GroupRuleKind.Before)]);

        reach.MustSitAbove(B, A).Should().BeTrue();
        reach.MustSitAbove(A, B).Should().BeFalse();
    }

    [Fact]
    public void AChainOfRulesReachesThroughTheGroupsBetween()
    {
        var reach = new RuleReach([new GroupRule(B, C, GroupRuleKind.After), new GroupRule(A, B, GroupRuleKind.After)]);

        reach.MustSitAbove(A, C).Should().BeTrue();
        reach.MustSitAbove(C, A).Should().BeFalse();
    }

    [Fact]
    public void GroupsNoRuleConnectsAreUnrelatedAndNoGroupIsAboveItself()
    {
        var reach = new RuleReach([new GroupRule(A, B, GroupRuleKind.After)]);

        reach.MustSitAbove(C, B).Should().BeFalse();
        reach.MustSitAbove(A, D).Should().BeFalse();
        reach.MustSitAbove(A, A).Should().BeFalse();
    }

    [Fact]
    public void ACycleInTheRulesEndsTheSearch()
    {
        var reach = new RuleReach([new GroupRule(A, B, GroupRuleKind.After), new GroupRule(B, A, GroupRuleKind.After)]);

        reach.MustSitAbove(C, A).Should().BeFalse();
    }

    private static LoadoutItemGroupId Id(ulong n) => LoadoutItemGroupId.From(EntityId.From(n));
}
