using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.CommandLine.Verbs;

internal sealed record RemovedGroupResult(string Id, string Name);

internal static class LoadoutGroupRemoval
{
    public static async Task<RemovedGroupResult> RemoveAsync(
        ILoadoutManager loadoutManager,
        ICollectionOwnership ownership,
        Loadout.ReadOnly loadout,
        string groupNameOrId)
    {
        var group = LoadoutGroupLookup.Find(loadout, groupNameOrId);
        var name = group.AsLoadoutItem().Name;

        if (group.TryGetAsLoadoutOverridesGroup(out _))
            throw new LoadoutVerbRefusedException($"Cannot remove system group '{name}' (Overrides).");

        if (group.TryGetAsLoadoutGameFilesGroup(out _))
            throw new LoadoutVerbRefusedException($"Cannot remove system group '{name}' (game files).");

        if (GameInstalledGroup.InstalledFor.Contains(group))
            throw new LoadoutVerbRefusedException($"Cannot remove system group '{name}' (installed by the game).");

        if (GameInstalledGroup.IsInstalledContent(group))
            throw new LoadoutVerbRefusedException($"Cannot remove '{name}' because it was installed by the game.");

        if (group.TryGetAsCollectionGroup(out _))
            throw new LoadoutVerbRefusedException($"Cannot remove collection group '{name}' with 'loadout group remove'.");

        if (LoadoutItemToggle.IsToggleLocked(group))
            throw new LoadoutVerbRefusedException($"Cannot remove '{name}' because it is a required item of a collection.");

        if (CollectionOwnership.TryNearestCollection(loadout.Db, group.AsLoadoutItem(), out var collection))
        {
            if (ownership.WhyLocked(collection) is { } reason)
                throw new LoadoutVerbRefusedException($"Cannot remove '{name}': {reason}.");

            if (collection.IsReadOnly)
                throw new LoadoutVerbRefusedException($"Cannot remove '{name}': collection '{collection.AsLoadoutItemGroup().AsLoadoutItem().Name}' is read-only.");
        }

        await LoadoutSnapshot.WriteRestorePoint(loadout.Db.Connection, loadout.LoadoutId);
        await loadoutManager.RemoveItems([group.LoadoutItemGroupId]);
        return new RemovedGroupResult(group.Id.ToString(), name);
    }
}
