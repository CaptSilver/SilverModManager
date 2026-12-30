using System.Diagnostics.CodeAnalysis;
using DynamicData.Kernel;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Diagnostics.Values;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Extensions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Sdk.Resources;
using SilverModManager.Games.StardewValley.Models;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;
using StardewModdingAPI;
using StardewModdingAPI.Toolkit;
using StardewModdingAPI.Toolkit.Serialization.Models;

namespace SilverModManager.Games.StardewValley.Emitters;

internal static class Helpers
{
    public static NamedLink GetNexusModsLink(IGameDomainToGameIdMappingCache mapping) => new("Nexus Mods", NexusModsUrlBuilder.GetGameUri(mapping[StardewValley.NexusModsGameId.Value]));
    public static NamedLink GetSMAPILink(IGameDomainToGameIdMappingCache mapping) => new("Nexus Mods", NexusModsUrlBuilder.GetModUri(mapping[StardewValley.NexusModsGameId.Value], ModId.From(2400)));

    public static ISemanticVersion GetGameVersion(Loadout.ReadOnly loadout)
    {
        var game = loadout.Game;

        // NOTE(erri120): `Major.Minor.Patch` is the only thing the SMAPI API supports
        // in regard to SemanticVersion. Passing a `System.Version` into the constructor
        // will create a `SemanticVersion` with only `Major`, `Minor`, and `Patch` fields.
        // The string parser of `SemanticVersion` accepts more if `allowNonStandard` is enabled,
        // however the SMAPI API will not return any data if a "non-standard" version is passed
        // to it for some reason.
        // See https://github.com/Nexus-Mods/NexusMods.App/pull/2713 for details.
        var localVersion = game
            .GetLocalVersion(loadout.InstallationInstance)
            .Convert(static version => new SemanticVersion(version));

        if (localVersion.HasValue) return localVersion.Value;

        // NOTE(erri120): should only be hit during tests
        var vanityVersion = loadout.GameVersion;
        var rawVersion = vanityVersion.Value;

#if DEBUG
        // NOTE(erri120): dumb hack for tests
        var index = rawVersion.IndexOf(".stubbed", StringComparison.OrdinalIgnoreCase);
        if (index != -1)
        {
            rawVersion = rawVersion.AsSpan()[..index].ToString();
        }
#endif

        var gameVersion = new SemanticVersion(rawVersion, allowNonStandard: true);
        return gameVersion;
    }

    public static bool TryGetSMAPI(Loadout.ReadOnly loadout, out SMAPILoadoutItem.ReadOnly smapi)
    {
        var foundSMAPI = LoadoutItem.FindByLoadout(loadout.Db, loadout)
            .OfTypeLoadoutItemGroup()
            .OfTypeSMAPILoadoutItem()
            .TryGetFirst(x => x.AsLoadoutItemGroup().AsLoadoutItem().IsEnabled(), out smapi);

        return foundSMAPI;
    }

    public static bool TryGetSMAPIVersion(
        SMAPILoadoutItem.ReadOnly smapi,
        ILogger logger,
        [NotNullWhen(true)] out ISemanticVersion? smapiVersion)
    {
        if (!SMAPILoadoutItem.Version.TryGetValue(smapi, out var smapiVersionString))
        {
            logger.LogError("Unable to get the version of the SMAPI mod");
            smapiVersion = null;
            return false;
        }

        if (!SemanticVersion.TryParse(smapiVersionString, out smapiVersion))
        {
            logger.LogError("Unable to parse `{Version}` as a semantic version", smapiVersionString);
            return false;
        }

        return true;
    }

    public static bool TryGetSMAPIVersion(
        Loadout.ReadOnly loadout,
        ILogger logger,
        [NotNullWhen(true)] out ISemanticVersion? smapiVersion)
        => TryGetSMAPIVersion(loadout, logger, out _, out smapiVersion);

    public static bool TryGetSMAPIVersion(
        Loadout.ReadOnly loadout,
        ILogger logger,
        out SMAPILoadoutItem.ReadOnly smapi,
        [NotNullWhen(true)] out ISemanticVersion? smapiVersion)
    {
        if (!TryGetSMAPI(loadout, out smapi))
        {
            smapiVersion = null;
            return false;
        }

        return TryGetSMAPIVersion(smapi, logger, out smapiVersion);
    }

    public static async ValueTask<IReadOnlyList<ValueTuple<SMAPIManifestLoadoutFile.ReadOnly, Manifest>>> GetAllManifestsAsync(
        ILogger logger,
        IDb db,
        LoadoutId loadoutId,
        bool onlyEnabled,
        IResourceLoader<SMAPIManifestLoadoutFile.ReadOnly, Manifest> pipeline,
        CancellationToken cancellationToken = default)
    {
        var result = new List<ValueTuple<SMAPIManifestLoadoutFile.ReadOnly, Manifest>>();
        var manifestLoadoutItems = SMAPIManifestLoadoutFile.GetAllInLoadout(db, loadoutId, onlyEnabled: onlyEnabled);
        foreach (var manifestLoadoutItem in manifestLoadoutItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var manifest = await pipeline.LoadResourceAsync(manifestLoadoutItem, cancellationToken);
                result.Add((manifestLoadoutItem, manifest.Data));
            }
            catch (Exception e)
            {
                logger.LogError(e, "Exception while loading manifest for `{GroupName}`", manifestLoadoutItem.AsLoadoutFile().AsLoadoutItemWithTargetPath().AsLoadoutItem().Parent.AsLoadoutItem().Name);
            }
        }

        return result;
    }
}
