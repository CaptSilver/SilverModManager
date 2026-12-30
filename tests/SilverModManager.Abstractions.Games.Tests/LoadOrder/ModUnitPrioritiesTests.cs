using FluentAssertions;
using NexusMods.Paths;
using SilverModManager.Abstractions.Games.LoadOrder;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Games.Tests.LoadOrder;

public class ModUnitPrioritiesTests(ITestOutputHelper helper) : AStubbedGameIsolatedTest<ModUnitPrioritiesTests>(helper)
{
    private static string? UnitFromModsFolder(GamePath path)
    {
        var text = path.Path.ToString();
        const string prefix = "mods/";
        if (!text.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = text[prefix.Length..];
        var slash = rest.IndexOf('/');
        return slash > 0 ? rest[..slash] : null;
    }

    [Fact]
    public async Task Read_WithDuplicatePriorityRowsForOneGroup_AlwaysUsesMaximum()
    {
        var loadout = await CreateLoadout();

        LoadoutItemGroupId highFirstGroup;
        LoadoutItemGroupId lowFirstGroup;
        using (var tx = Connection.BeginTransaction())
        {
            var g1 = AddEmptyGroup(tx, loadout.LoadoutId, "HighThenLow");
            var g2 = AddEmptyGroup(tx, loadout.LoadoutId, "LowThenHigh");
            AddFile(tx, loadout.LoadoutId, g1, new GamePath(LocationId.Game, "mods/HighFirst/a.txt"));
            AddFile(tx, loadout.LoadoutId, g2, new GamePath(LocationId.Game, "mods/LowFirst/b.txt"));
            var committed = await tx.Commit();
            highFirstGroup = committed[g1];
            lowFirstGroup = committed[g2];
        }

        // First priority rows: high for HighFirst (100), low for LowFirst (10).
        using (var tx = Connection.BeginTransaction())
        {
            _ = new LoadoutItemGroupPriority.New(tx)
            {
                LoadoutId = loadout.LoadoutId,
                TargetId = highFirstGroup,
                Priority = ConflictPriority.From(100),
            };
            _ = new LoadoutItemGroupPriority.New(tx)
            {
                LoadoutId = loadout.LoadoutId,
                TargetId = lowFirstGroup,
                Priority = ConflictPriority.From(10),
            };
            await tx.Commit();
        }

        // Duplicate priority rows added later: lower for HighFirst (20), higher for LowFirst (80).
        using (var tx = Connection.BeginTransaction())
        {
            _ = new LoadoutItemGroupPriority.New(tx)
            {
                LoadoutId = loadout.LoadoutId,
                TargetId = highFirstGroup,
                Priority = ConflictPriority.From(20),
            };
            _ = new LoadoutItemGroupPriority.New(tx)
            {
                LoadoutId = loadout.LoadoutId,
                TargetId = lowFirstGroup,
                Priority = ConflictPriority.From(80),
            };
            await tx.Commit();
        }

        var latestLoadout = Loadout.Load(Connection.Db, loadout.LoadoutId);
        var priorities = ModUnitPriorities.Read(latestLoadout, UnitFromModsFolder);

        priorities.Should().ContainKey("HighFirst").WhoseValue.Should().Be(100UL);
        priorities.Should().ContainKey("LowFirst").WhoseValue.Should().Be(80UL);
    }
}
