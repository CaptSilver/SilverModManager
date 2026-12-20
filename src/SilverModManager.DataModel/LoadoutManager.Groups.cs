using DynamicData.Kernel;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.DataModel.Sorting;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel;

internal partial class LoadoutManager
{
    /// <summary>
    /// Adds an empty group to the loadout in <paramref name="tx"/>. A top-level group also gets a priority row
    /// above the existing ones, the way an installed mod does; a group with a <paramref name="parent"/> is
    /// ordered by the parent and gets none. <paramref name="output"/> marks the group as the holder of a generated
    /// output, so it is found by that id whatever it is later called, and places it among the loadout's other
    /// output groups.
    /// </summary>
    /// <remarks>
    /// The priority row comes from <see cref="AddPriorityTxFunc"/> because an empty group has no rules to honour.
    /// Installs, removals and rule changes resolve the loadout's rules instead, and the two must not share a
    /// transaction for one loadout: the transaction fails when they do, rather than writing a second row for a group.
    /// A loadout with an output group needs its rows renumbered to keep the new group below it, so a transaction
    /// adds one top-level empty group per loadout.
    /// </remarks>
    public static LoadoutItemGroupId AddEmptyGroup(ITransaction tx, LoadoutId loadoutId, string name, Optional<LoadoutItemGroupId> parent = default, OutputPlacement? output = null)
    {
        var group = new LoadoutItemGroup.New(tx, out var id)
        {
            IsGroup = true,
            LoadoutItem = NewGroupItem(tx, id, loadoutId, name, parent),
        };

        if (output is { } placement)
            tx.Add(id, LoadoutItemGroup.GeneratedOutputGroup, placement.Id.Value);

        if (!parent.HasValue)
            tx.Add(new AddPriorityTxFunc(loadoutId, group.Id, output));

        return group.Id;
    }

    private static LoadoutItem.New NewGroupItem(ITransaction tx, EntityId id, LoadoutId loadoutId, string name, Optional<LoadoutItemGroupId> parent)
    {
        var item = new LoadoutItem.New(tx, id)
        {
            LoadoutId = loadoutId,
            Name = name,
        };
        // Parent is an optional attribute, so it is only written when there is one.
        if (parent.HasValue) item.ParentId = parent.Value;
        return item;
    }
}
