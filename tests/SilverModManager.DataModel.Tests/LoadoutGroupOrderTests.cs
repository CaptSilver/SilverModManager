using FluentAssertions;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tests;

public class LoadoutGroupOrderTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<LoadoutGroupOrderTests>(helper)
{
    [Fact]
    public async Task SetGroupOrder_WithDuplicatePriorityRowsForAGroup_ResolvedMatchesCommittedOrder()
    {
        var loadout = await CreateLoadout();
        LoadoutItemGroupId a, o, b;
        using (var tx = Connection.BeginTransaction())
        {
            var aTemp = AddEmptyGroup(tx, loadout.LoadoutId, "a");
            var oTemp = AddEmptyGroup(tx, loadout.LoadoutId, "o");
            var bTemp = AddEmptyGroup(tx, loadout.LoadoutId, "b");
            tx.Add(oTemp, LoadoutItemGroup.GeneratedOutputGroup, "dyndolod");

            // Duplicate priority rows for 'a': one below 'o' and one above 'b'.
            // ReadLiveRows keeps the highest priority row for 'a', so 'a' already outranks 'o'.
            _ = new LoadoutItemGroupPriority.New(tx) { LoadoutId = loadout.LoadoutId, TargetId = aTemp, Priority = ConflictPriority.From(1) };
            _ = new LoadoutItemGroupPriority.New(tx) { LoadoutId = loadout.LoadoutId, TargetId = oTemp, Priority = ConflictPriority.From(5) };
            _ = new LoadoutItemGroupPriority.New(tx) { LoadoutId = loadout.LoadoutId, TargetId = bTemp, Priority = ConflictPriority.From(8) };
            _ = new LoadoutItemGroupPriority.New(tx) { LoadoutId = loadout.LoadoutId, TargetId = aTemp, Priority = ConflictPriority.From(10) };

            var committed = await tx.Commit();
            a = LoadoutItemGroupId.From(committed[aTemp].Value);
            o = LoadoutItemGroupId.From(committed[oTemp].Value);
            b = LoadoutItemGroupId.From(committed[bTemp].Value);
        }

        GroupOrderResult result;
        using (var tx = Connection.BeginTransaction())
        {
            result = LoadoutManager.SetGroupOrder(
                loadout.LoadoutId,
                [a, o, b],
                tx,
                newGroups: new HashSet<LoadoutItemGroupId> { a });
            await tx.Commit();
        }

        var committedWinnerToLoser = LoadoutItemGroupPriority
            .FindByLoadout(Connection.Db, loadout.LoadoutId)
            .GroupBy(row => row.TargetId)
            .Select(group => (Group: group.Key, Priority: group.Max(row => row.Priority.Value)))
            .OrderByDescending(entry => entry.Priority)
            .Select(entry => entry.Group)
            .ToArray();

        result.Resolved.Should().Equal(committedWinnerToLoser);
        result.LoweredBelowOutputs.Should().BeEmpty();
    }
}
