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
        Loadout.ReadOnly loadout,
        string groupNameOrId)
    {
        var group = LoadoutGroupLookup.Find(loadout, groupNameOrId);
        var name = group.AsLoadoutItem().Name;

        if (group.TryGetAsLoadoutOverridesGroup(out _))
            throw new LoadoutVerbRefusedException($"Cannot remove system group '{name}' (Overrides).");

        if (group.TryGetAsLoadoutGameFilesGroup(out _))
            throw new LoadoutVerbRefusedException($"Cannot remove system group '{name}' (game files).");

        if (group.TryGetAsCollectionGroup(out _))
            throw new LoadoutVerbRefusedException($"Cannot remove collection group '{name}' with 'loadout group remove'.");

        await loadoutManager.RemoveItems([group.LoadoutItemGroupId]);
        return new RemovedGroupResult(group.Id.ToString(), name);
    }
}
