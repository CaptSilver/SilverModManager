using FluentAssertions;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.DataModel.Sorting;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tests.Sorting;

/// <summary>Orders are ascending: the last group has the highest priority.</summary>
public class OutputOrderRuleTests
{
    private static readonly LoadoutItemGroupId A = Id(1), B = Id(2), C = Id(3), D = Id(4), Out1 = Id(10), Out2 = Id(11);
    private static readonly GeneratedOutputId First = new("first"), Second = new("second"), Unknown = new("unknown");
    private static readonly GeneratedOutputId[] Graph = [First, Second];

    [Fact]
    public void WithNoOutputsTheOrderIsUnchanged()
    {
        var result = Apply([C, A, B], placed: [A, B, C], basis: [], new(), Graph);

        result.Order.Should().Equal(C, A, B);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void ANewGroupOnTopOfAnOutputEndsDirectlyBelowIt()
    {
        var result = Apply([A, Out1, B], placed: [B], basis: [A, Out1], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(A, B, Out1);
        result.Lowered.Should().Equal([(B, Out1)]);
    }

    [Fact]
    public void WithOutputsAtTwoPlacesANewGroupEndsBelowTheLowerOne()
    {
        var result = Apply([Out1, A, Out2, B], placed: [B], basis: [Out1, A, Out2], Marked((Out1, First), (Out2, Second)), Graph);

        result.Order.Should().Equal(B, Out1, A, Out2);
        result.Lowered.Should().Equal([(B, Out1)]);
    }

    [Fact]
    public void TwoNewGroupsKeepTheirOrderBelowTheOutput()
    {
        var result = Apply([A, Out1, B, C], placed: [B, C], basis: [A, Out1], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(A, B, C, Out1);
        result.Lowered.Should().BeEquivalentTo([(B, Out1), (C, Out1)]);
    }

    [Fact]
    public void AnExistingGroupAboveAnOutputStays()
    {
        var result = Apply([Out1, A], placed: [A], basis: [Out1, A], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(Out1, A);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void AnExistingGroupBetweenTwoOutputsStays()
    {
        var result = Apply([Out1, A, Out2], placed: [A], basis: [Out1, A, Out2], Marked((Out1, First), (Out2, Second)), Graph);

        result.Order.Should().Equal(Out1, A, Out2);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void ANewGroupAlreadyBelowEveryOutputStays()
    {
        var result = Apply([B, Out1, A], placed: [B], basis: [Out1, A], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(B, Out1, A);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void APlacedGroupThatOutrankedTheOutputInTheBasisMayStayAboveIt()
    {
        var result = Apply([A, Out1, B], placed: [A, B], basis: [Out1, B, A], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(A, Out1, B);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void APlacedGroupWhoseBasisPlaceWasBelowTheOutputMayNotEndAboveIt()
    {
        var result = Apply([Out1, A], placed: [A], basis: [A, Out1], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(A, Out1);
        result.Lowered.Should().Equal([(A, Out1)]);
    }

    [Fact]
    public void APlacedGroupThatOutrankedTheLowerOutputMayNotPassTheUpperOne()
    {
        var result = Apply([Out1, Out2, A], placed: [A], basis: [Out1, A, Out2], Marked((Out1, First), (Out2, Second)), Graph);

        result.Order.Should().Equal(Out1, A, Out2);
        result.Lowered.Should().Equal([(A, Out2)]);
    }

    [Fact]
    public void ANewOutputWithALaterInGraphOutputLandsDirectlyBelowIt()
    {
        var result = Apply([A, B, Out2, Out1], placed: [Out1], basis: [A, B, Out2], Marked((Out1, First), (Out2, Second)), Graph);

        result.Order.Should().Equal(A, B, Out1, Out2);
    }

    [Fact]
    public void ANewOutputWithOnlyAnEarlierInGraphOutputLandsDirectlyAboveIt()
    {
        var result = Apply([A, Out1, B, Out2], placed: [Out2], basis: [A, Out1, B], Marked((Out1, First), (Out2, Second)), Graph);

        result.Order.Should().Equal(A, Out1, Out2, B);
    }

    [Fact]
    public void ANewOutputWithNoGraphNeighbourLandsAboveEveryExistingGroupAndANewPlainGroupLandsBelowIt()
    {
        var result = Apply([A, B, Out1, C], placed: [Out1, C], basis: [A, B], Marked((Out1, First)), Graph);

        result.Order.Should().Equal(A, B, C, Out1);
        result.Lowered.Should().Equal([(C, Out1)]);
    }

    [Fact]
    public void AnOutputIdTheGraphDoesNotKnowIsStillProtected()
    {
        var result = Apply([Out1, A], placed: [A], basis: [A, Out1], Marked((Out1, Unknown)), Graph);

        result.Order.Should().Equal(A, Out1);
        result.Lowered.Should().Equal([(A, Out1)]);
    }

    [Fact]
    public void ExistingOutputsOutOfGraphOrderAreNotRearranged()
    {
        var result = Apply([Out2, A, Out1], placed: [A], basis: [Out2, A, Out1], Marked((Out1, First), (Out2, Second)), Graph);

        result.Order.Should().Equal(Out2, A, Out1);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void ANewGroupThatARuleForcesAboveTheOutputIsNotLowered()
    {
        var result = Apply([A, Out1, B], placed: [B], basis: [A, Out1], Marked((Out1, First)), Graph, mustOutrank: (group, other) => group == B && other == Out1);

        result.Order.Should().Equal(A, Out1, B);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void ANewGroupThatARuleForcesAboveAGroupAboveTheOutputIsNotLowered()
    {
        var result = Apply([Out1, A, B], placed: [B], basis: [Out1, A], Marked((Out1, First)), Graph, mustOutrank: (group, other) => group == B && other == A);

        result.Order.Should().Equal(Out1, A, B);
        result.Lowered.Should().BeEmpty();
    }

    [Fact]
    public void ARuleToAGroupBelowTheOutputDoesNotStopTheLowering()
    {
        var result = Apply([A, Out1, B], placed: [B], basis: [A, Out1], Marked((Out1, First)), Graph, mustOutrank: (group, other) => group == B && other == A);

        result.Order.Should().Equal(A, B, Out1);
        result.Lowered.Should().Equal([(B, Out1)]);
    }

    [Fact]
    public void ANewGroupBlockedBelowOneOutputIsStillLoweredBelowTheOutputAboveIt()
    {
        var result = Apply([Out1, A, Out2, B], placed: [B], basis: [Out1, A, Out2], Marked((Out1, First), (Out2, Second)), Graph, mustOutrank: (group, other) => group == B && other == Out1);

        result.Order.Should().Equal(Out1, A, B, Out2);
        result.Lowered.Should().Equal([(B, Out2)]);
    }

    [Fact]
    public void TwoNewGroupsWhereOneMustOutrankTheOtherBothGoBelowTheOutputInThatOrder()
    {
        var result = Apply([A, Out1, B, C], placed: [B, C], basis: [A, Out1], Marked((Out1, First)), Graph, mustOutrank: (group, other) => group == C && other == B);

        result.Order.Should().Equal(A, B, C, Out1);
        result.Lowered.Should().BeEquivalentTo([(B, Out1), (C, Out1)]);
    }

    [Fact]
    public void APlacedGroupIsLoweredBelowAHigherOutputWhenItsPrerequisiteMovesBelowAnEarlierOutput()
    {
        var result = Apply(
            [Out1, Out2, C, A],
            placed: [C, A],
            basis: [Out1, Out2],
            Marked((Out1, First), (Out2, Second)),
            Graph,
            mustOutrank: (group, other) => group == A && (other == Out1 || other == C));

        result.Order.Should().Equal(C, Out1, A, Out2);
        result.Lowered.Should().Equal([(C, Out1), (A, Out2)]);
    }

    [Fact]
    public void ANewOutputWithALaterOutputThatDoesNotBuildOnItLandsOnTop()
    {
        var result = Apply([A, B, Out2, Out1], placed: [Out1], basis: [A, B, Out2], Marked((Out1, First), (Out2, Second)), Graph, dependsOn: static (_, _) => false);

        result.Order.Should().Equal(A, B, Out2, Out1);
    }

    [Fact]
    public void ANewOutputWithAnEarlierOutputItDoesNotBuildOnLandsOnTop()
    {
        var result = Apply([A, Out1, B, Out2], placed: [Out2], basis: [A, Out1, B], Marked((Out1, First), (Out2, Second)), Graph, dependsOn: static (_, _) => false);

        result.Order.Should().Equal(A, Out1, B, Out2);
    }

    [Fact]
    public void ANewOutputLandsBelowTheLaterOutputThatBuildsOnIt()
    {
        var result = Apply([A, B, Out2, Out1], placed: [Out1], basis: [A, B, Out2], Marked((Out1, First), (Out2, Second)), Graph, dependsOn: (later, earlier) => later == Second && earlier == First);

        result.Order.Should().Equal(A, B, Out1, Out2);
    }

    private static OutputOrder Apply(LoadoutItemGroupId[] ascending, LoadoutItemGroupId[] placed, LoadoutItemGroupId[] basis,
        Dictionary<LoadoutItemGroupId, GeneratedOutputId> outputs, GeneratedOutputId[] graph,
        Func<LoadoutItemGroupId, LoadoutItemGroupId, bool>? mustOutrank = null, Func<GeneratedOutputId, GeneratedOutputId, bool>? dependsOn = null) =>
        OutputOrderRule.Apply(ascending, placed.ToHashSet(), basis, outputs, graph, mustOutrank, dependsOn);

    private static Dictionary<LoadoutItemGroupId, GeneratedOutputId> Marked(params (LoadoutItemGroupId Group, GeneratedOutputId Id)[] pairs) =>
        pairs.ToDictionary(p => p.Group, p => p.Id);

    private static LoadoutItemGroupId Id(ulong n) => LoadoutItemGroupId.From(EntityId.From(n));
}
