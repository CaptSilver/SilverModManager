using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Tools;
using SilverModManager.DataModel.Undo;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tests;

public class GeneratedOutputGroupsTests(ITestOutputHelper helper) : ANexusCollectionTest<GeneratedOutputGroupsTests>(helper)
{
    private static readonly GeneratedOutputId Dyndolod = new("dyndolod");
    private static readonly GeneratedOutputId Patch = new("bashed-patch");

    private UndoService UndoService => ServiceProvider.GetRequiredService<UndoService>();

    [Fact]
    public async Task In_ReturnsMarkedGroupsWithAPriorityRow()
    {
        var loadout = await CreateLoadout();
        var marked = await AddMarkedGroup(loadout.LoadoutId, "Renamed freely", Dyndolod, withPriority: true);

        GeneratedOutputGroups.In(Connection.Db, loadout.LoadoutId).Should()
            .BeEquivalentTo(new Dictionary<LoadoutItemGroupId, GeneratedOutputId> { [marked] = Dyndolod });
    }

    [Fact]
    public async Task In_LeavesOutUnmarkedGroupsAndMarkedGroupsWithoutAPriorityRow()
    {
        var loadout = await CreateLoadout();
        var unmarked = await AddLinkedItem(loadout.LoadoutId, "Plain mod");
        await AddPriority(loadout.LoadoutId, unmarked);
        await AddMarkedGroup(loadout.LoadoutId, "No priority", Patch, withPriority: false);

        GeneratedOutputGroups.In(Connection.Db, loadout.LoadoutId).Should().BeEmpty();
    }

    [Fact]
    public async Task In_LeavesOutGroupsOfAnotherLoadout()
    {
        var loadout = await CreateLoadout();
        var other = await LoadoutManager.CreateLoadout(GameInstallation, "Other loadout");
        await AddMarkedGroup(other.LoadoutId, "Elsewhere", Dyndolod, withPriority: true);

        GeneratedOutputGroups.In(Connection.Db, loadout.LoadoutId).Should().BeEmpty();
    }

    [Fact]
    public async Task Find_ReturnsTheGroupForAnIdAndNullForAnUnknownOne()
    {
        var loadout = await CreateLoadout();
        var marked = await AddMarkedGroup(loadout.LoadoutId, "Output", Dyndolod, withPriority: true);

        GeneratedOutputGroups.Find(Connection.Db, loadout.LoadoutId, Dyndolod)!.Value.LoadoutItemGroupId.Should().Be(marked);
        GeneratedOutputGroups.Find(Connection.Db, loadout.LoadoutId, Patch).Should().BeNull();
    }

    [Fact]
    public async Task Find_IgnoresAGroupOfAnotherLoadout()
    {
        var loadout = await CreateLoadout();
        var other = await LoadoutManager.CreateLoadout(GameInstallation, "Other loadout");
        await AddMarkedGroup(other.LoadoutId, "Elsewhere", Dyndolod, withPriority: true);

        GeneratedOutputGroups.Find(Connection.Db, loadout.LoadoutId, Dyndolod).Should().BeNull();
    }

    [Fact]
    public async Task Find_PicksTheLowestEntityIdWhenSeveralGroupsHoldTheOutput()
    {
        var loadout = await CreateLoadout();
        var first = await AddMarkedGroup(loadout.LoadoutId, "First", Dyndolod, withPriority: true);
        var second = await AddMarkedGroup(loadout.LoadoutId, "Second", Dyndolod, withPriority: true);
        second.Value.Value.Should().BeGreaterThan(first.Value.Value);

        GeneratedOutputGroups.Find(Connection.Db, loadout.LoadoutId, Dyndolod)!.Value.LoadoutItemGroupId.Should().Be(first);
    }

    [Fact]
    public async Task CopyLoadout_KeepsTheMarkerOnTheCopy()
    {
        var loadout = await CreateLoadout();
        await AddMarkedGroup(loadout.LoadoutId, "Output", Dyndolod, withPriority: true);

        var copy = await LoadoutManager.CopyLoadout(loadout.LoadoutId);

        var copied = GeneratedOutputGroups.Find(Connection.Db, copy.LoadoutId, Dyndolod);
        copied.Should().NotBeNull("the copy holds the output too");
        GeneratedOutputGroups.In(Connection.Db, copy.LoadoutId).Values.Should().Equal(Dyndolod);
    }

    [Fact]
    public async Task RevertingToARestorePointWrittenBeforeTheMarkerTakesTheMarkerOff()
    {
        var loadout = await CreateLoadout();
        var group = await AddLinkedItem(loadout.LoadoutId, "Becomes an output");
        await AddPriority(loadout.LoadoutId, group);
        await StampRevision(loadout.Id);
        var restorePoint = UndoService.RevisionsFor(loadout.Id).OrderBy(r => r.Revision.TxEntity).Last().Revision;

        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(group.Value, LoadoutItemGroup.GeneratedOutputGroup, Dyndolod.Value);
            await tx.Commit();
        }
        GeneratedOutputGroups.In(Connection.Db, loadout.LoadoutId).Should().ContainKey(group);

        var result = await UndoService.RevertTo(restorePoint);

        result.Residual.Should().BeEmpty();
        GeneratedOutputGroups.In(Connection.Db, loadout.LoadoutId).Should().BeEmpty();
        GeneratedOutputGroups.Find(Connection.Db, loadout.LoadoutId, Dyndolod).Should().BeNull();
    }

    [Fact]
    public async Task PriorityByGroup_HoldsTheHighestRowOfEveryGroupWithALiveRowAndSkipsOtherLoadouts()
    {
        var loadout = await CreateLoadout();
        var low = await AddLinkedItem(loadout.LoadoutId, "Low");
        await AddPriority(loadout.LoadoutId, low);
        var high = await AddMarkedGroup(loadout.LoadoutId, "High", Dyndolod, withPriority: true);
        await AddLinkedItem(loadout.LoadoutId, "No row");
        var other = await LoadoutManager.CreateLoadout(GameInstallation, "Other loadout");
        await AddMarkedGroup(other.LoadoutId, "Elsewhere", Patch, withPriority: true);

        var priorities = GeneratedOutputGroups.PriorityByGroup(Connection.Db, loadout.LoadoutId);

        priorities.Keys.Should().BeEquivalentTo([low, high]);
        priorities[high].Should().BeGreaterThan(priorities[low]);
    }

    [Fact]
    public async Task CanMarkInPlace_IsTrueForTheTopGroupAndForOneWithOnlyMarkedGroupsAboveIt()
    {
        var loadout = await CreateLoadout();
        var plain = await AddLinkedItem(loadout.LoadoutId, "Plain output");
        await AddPriority(loadout.LoadoutId, plain);
        GeneratedOutputGroups.CanMarkInPlace(Connection.Db, loadout.LoadoutId, plain).Should().BeTrue("nothing ranks above it");

        await AddMarkedGroup(loadout.LoadoutId, "Marked above", Patch, withPriority: true);

        GeneratedOutputGroups.CanMarkInPlace(Connection.Db, loadout.LoadoutId, plain).Should().BeTrue("a marked group above it is placed by the output order");
    }

    [Fact]
    public async Task CanMarkInPlace_IsFalseWhenAnUnmarkedGroupRanksAboveAndWhenThereIsNoPriorityRow()
    {
        var loadout = await CreateLoadout();
        var plain = await AddLinkedItem(loadout.LoadoutId, "Plain output");
        await AddPriority(loadout.LoadoutId, plain);
        var withoutRow = await AddLinkedItem(loadout.LoadoutId, "No priority");
        var mod = await AddLinkedItem(loadout.LoadoutId, "Mod above");
        await AddPriority(loadout.LoadoutId, mod);

        GeneratedOutputGroups.CanMarkInPlace(Connection.Db, loadout.LoadoutId, plain).Should().BeFalse();
        GeneratedOutputGroups.CanMarkInPlace(Connection.Db, loadout.LoadoutId, withoutRow).Should().BeFalse();
    }

    private async Task<LoadoutItemGroupId> AddMarkedGroup(LoadoutId loadout, string name, GeneratedOutputId output, bool withPriority)
    {
        var group = await AddLinkedItem(loadout, name);
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(group.Value, LoadoutItemGroup.GeneratedOutputGroup, output.Value);
            await tx.Commit();
        }
        if (withPriority) await AddPriority(loadout, group);
        return group;
    }
}
