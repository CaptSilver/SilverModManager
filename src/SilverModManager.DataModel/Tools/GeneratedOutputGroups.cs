using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tools;

/// <summary>
/// Finds the groups that hold a generated output. The id is stored on the group, so renaming the group never loses it.
/// </summary>
public static class GeneratedOutputGroups
{
    /// <summary>
    /// The output id of every marked group of the loadout that has a priority row. Ids the output graph does not know
    /// come back too, so callers can tell a leftover from a missing group.
    /// </summary>
    public static IReadOnlyDictionary<LoadoutItemGroupId, GeneratedOutputId> In(IDb db, LoadoutId loadoutId)
    {
        var found = new Dictionary<LoadoutItemGroupId, GeneratedOutputId>();
        foreach (var row in LoadoutItemGroupPriority.FindByLoadout(db, loadoutId))
        {
            if (!row.Target.IsValid()) continue;
            var target = row.Target;
            var id = target.GeneratedOutputGroup;
            if (!id.HasValue) continue;
            found[target.LoadoutItemGroupId] = new GeneratedOutputId(id.Value);
        }
        return found;
    }

    /// <summary>The group holding the output, the one with the lowest entity id if several do, or null if none does.</summary>
    public static LoadoutItemGroup.ReadOnly? Find(IDb db, LoadoutId loadoutId, GeneratedOutputId id)
    {
        var matches = LoadoutItemGroup.FindByGeneratedOutputGroup(db, id.Value)
            .Where(group => group.AsLoadoutItem().LoadoutId == loadoutId)
            .OrderBy(group => group.Id.Value)
            .ToArray();
        return matches.Length == 0 ? null : matches[0];
    }

    /// <summary>The highest priority row of every group of the loadout that has a row whose group still exists.</summary>
    public static Dictionary<LoadoutItemGroupId, ulong> PriorityByGroup(IDb db, LoadoutId loadoutId)
    {
        var priorities = new Dictionary<LoadoutItemGroupId, ulong>();
        foreach (var row in LoadoutItemGroupPriority.FindByLoadout(db, loadoutId))
        {
            if (!row.Target.IsValid()) continue;
            var group = row.Target.LoadoutItemGroupId;
            priorities[group] = Math.Max(priorities.GetValueOrDefault(group), row.Priority.Value);
        }
        return priorities;
    }

    /// <summary>
    /// Whether an unmarked group can take a marker without changing which of two conflicting files wins: it has a
    /// priority row and every group above it is a marked one, which the output order places itself, or the set-aside
    /// group, which is always off and wins no path. A group with an ordinary mod above it keeps the position the user
    /// gave it, even if that mod is off today: the player can switch it back on.
    /// </summary>
    /// <param name="alsoMarked">Groups that count as marked although the database does not hold their marker yet.</param>
    public static bool CanMarkInPlace(IDb db, LoadoutId loadoutId, LoadoutItemGroupId group, IReadOnlySet<LoadoutItemGroupId>? alsoMarked = null)
    {
        var priorities = PriorityByGroup(db, loadoutId);
        if (!priorities.TryGetValue(group, out var ownPriority)) return false;

        var marked = In(db, loadoutId);
        return priorities.Where(above => above.Value > ownPriority)
            .All(above => marked.ContainsKey(above.Key)
                          || alsoMarked?.Contains(above.Key) == true
                          || LoadoutItemGroup.Load(db, above.Key).IsSetAsideGroup);
    }
}
