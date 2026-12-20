using DynamicData.Kernel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tools;

/// <summary>
/// Marks the tool-output groups of loadouts made before outputs carried a marker, so they are found by id from the
/// first start on instead of waiting for the user to run the tool again or open a page.
/// </summary>
/// <remarks>
/// A group is marked only when nothing but marked groups outranks it, since marking hands its place to the output
/// order. One that fails the check keeps the position the user gave it and stays unmarked; the pass moves nothing.
/// </remarks>
public sealed class GeneratedOutputBackfill(IConnection connection, GeneratedOutputGraph graph, ILogger<GeneratedOutputBackfill> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Run();
        }
        catch (Exception e)
        {
            // Not worth failing startup over: the pass runs again on the next start.
            logger.LogError(e, "Could not mark the existing tool-output groups of the loadouts");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Marks every group it can in one transaction and returns how many it marked.</summary>
    public async Task<int> Run()
    {
        var db = connection.Db;
        using var tx = connection.BeginTransaction();
        var marked = 0;

        foreach (var loadout in Loadout.All(db))
        {
            // By the game id alone: locating the install would throw for a library that is not mounted this start.
            if (!loadout.IsValid() || !loadout.TryGetGame(out var found) || found is not IGame game) continue;
            marked += Mark(tx, db, loadout, game);
        }

        if (marked > 0) await tx.Commit();
        return marked;
    }

    private int Mark(ITransaction tx, IDb db, Loadout.ReadOnly loadout, IGame game)
    {
        var definitions = graph.For(game);
        if (definitions.Count == 0) return 0;

        var toolRows = UserTool.FindByInstallation(db, loadout.InstallationId).ToArray();
        var groups = LoadoutItem.FindByLoadout(db, loadout.LoadoutId).OfTypeLoadoutItemGroup()
            .Where(group => !group.AsLoadoutItem().HasParent() && !group.GeneratedOutputGroup.HasValue && ToolOutputCapture.IsPlainGroup(db, group))
            .OrderBy(group => group.Id.Value)
            .ToArray();
        var priorities = GeneratedOutputGroups.PriorityByGroup(db, loadout.LoadoutId);

        var claimed = new HashSet<LoadoutItemGroupId>();
        var candidates = new List<(GeneratedOutputDefinition Definition, LoadoutItemGroup.ReadOnly Group)>();
        foreach (var definition in definitions)
        {
            if (GeneratedOutputGroups.Find(db, loadout.LoadoutId, definition.Id) is not null) continue;

            var names = CandidateNames(definition, toolRows);
            foreach (var group in groups)
            {
                if (!names.Contains(group.AsLoadoutItem().Name) || !claimed.Add(group.LoadoutItemGroupId)) continue;
                candidates.Add((definition, group));
                break;
            }
        }

        // From the top of the order down, so each group sees the ones above it already marked.
        var markedNow = new HashSet<LoadoutItemGroupId>();
        foreach (var (definition, group) in candidates.OrderByDescending(c => priorities.GetValueOrDefault(c.Group.LoadoutItemGroupId)))
        {
            var name = group.AsLoadoutItem().Name;
            if (!GeneratedOutputGroups.CanMarkInPlace(db, loadout.LoadoutId, group.LoadoutItemGroupId, markedNow))
            {
                logger.LogInformation("Leaving the group '{Group}' of loadout {Loadout} unmarked as the {Output} output: something other than an output ranks above it", name, loadout.Name, definition.Id);
                continue;
            }

            tx.Add(group.Id, LoadoutItemGroup.GeneratedOutputGroup, definition.Id.Value);
            markedNow.Add(group.LoadoutItemGroupId);
            logger.LogInformation("Marked the group '{Group}' of loadout {Loadout} as the {Output} output", name, loadout.Name, definition.Id);
        }

        return markedNow.Count;
    }

    private static HashSet<string> CandidateNames(GeneratedOutputDefinition definition, IEnumerable<UserTool.ReadOnly> toolRows)
    {
        var names = new HashSet<string> { definition.GroupName };
        foreach (var row in toolRows)
        {
            if (row.ToolId.ValueOrDefault() != definition.Tool.Value) continue;
            if (row.OutputGroupName.ValueOrDefault() is { } renamed) names.Add(renamed);
        }

        return names;
    }
}
