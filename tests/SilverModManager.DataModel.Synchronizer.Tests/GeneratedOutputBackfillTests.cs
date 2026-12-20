using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Tools;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using Xunit;

namespace SilverModManager.DataModel.Synchronizer.Tests;

/// <summary>
/// A loadout made before generated outputs were marked gets the marker on the tool-output groups that nothing
/// outranks, at startup, without moving any group.
/// </summary>
public class GeneratedOutputBackfillTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<GeneratedOutputBackfillTests>(helper)
{
    private const string LodName = "DynDOLOD Output";
    private const string PatchName = "Bashed Patch Output";
    private static readonly GeneratedOutputId Lod = new("dyndolod");
    private static readonly GeneratedOutputId Patch = new("bashed-patch");
    private static readonly GeneratedOutputId Elsewhere = new("never-applies");
    private static readonly GamePath Data = new(LocationId.Game, "Data");

    private static GeneratedOutputDefinition Definition(GeneratedOutputId id, string tool, string group, bool applies = true) => new()
    {
        Id = id,
        DisplayName = group,
        AppliesTo = _ => applies,
        Tool = new ToolId(tool),
        GroupName = group,
        Capture = CaptureMode.Replace,
    };

    private GeneratedOutputBackfill PassFor(params GeneratedOutputDefinition[] definitions)
        => new(Connection, new GeneratedOutputGraph(definitions), NullLogger<GeneratedOutputBackfill>.Instance);

    private GeneratedOutputBackfill Pass() => PassFor(Definition(Lod, "dyndolod", LodName), Definition(Patch, "bashed-patch", PatchName));

    private AbsolutePath OutputFolder(string path, string content)
    {
        var folder = TemporaryFileManager.CreateFolder().Path;
        var file = folder / RelativePath.FromUnsanitizedInput(path);
        file.Parent.CreateDirectory();
        File.WriteAllText(file.GetFullPath(), content);
        return folder;
    }

    /// <summary>A plain group on top of the order with one file, the way a capture before the marker existed left it.</summary>
    private async Task<LoadoutItemGroupId> UnmarkedOutput(Loadout.ReadOnly loadout, string name, string file = "a.esp")
    {
        var capture = ServiceProvider.GetRequiredService<ToolOutputCapture>();
        var result = await capture.CaptureFolder(Refresh(loadout), OutputFolder(file, name), Data, new ToolOutputGroup(name, null), []);
        return result.Group;
    }

    private async Task<LoadoutItemGroupId> ModAbove(Loadout.ReadOnly loadout, string name = "Some mod")
    {
        using var tx = Connection.BeginTransaction();
        await AddModAsync(tx, [(RelativePath)"Data/mod.esp"], loadout.LoadoutId, name);
        await tx.Commit();
        var group = LoadoutItemGroupId.From(LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).OfTypeLoadoutItemGroup()
            .Where(g => g.AsLoadoutItem().Name == name && !g.AsLoadoutItem().HasParent())
            .OrderBy(g => g.Id.Value).Last().Id);

        // The test fixture's group helper gives no priority row, so the mod gets the next one the way an install would.
        var next = LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).Select(r => r.Priority.Value).DefaultIfEmpty(0UL).Max() + 1;
        using var priorityTx = Connection.BeginTransaction();
        _ = new LoadoutItemGroupPriority.New(priorityTx) { LoadoutId = loadout.LoadoutId, TargetId = group, Priority = ConflictPriority.From(next) };
        await priorityTx.Commit();
        return group;
    }

    /// <summary>A group installed from a library archive, which is a mod even when a tool's group has its name.</summary>
    private async Task<LoadoutItemGroupId> LibraryMod(Loadout.ReadOnly loadout, string name)
    {
        var archive = await CreateLibraryArchive(Connection, $"{name}.zip");
        using var tx = Connection.BeginTransaction();
        var group = SilverModManager.DataModel.LoadoutManager.AddEmptyGroup(tx, loadout.LoadoutId, name);
        tx.Add(group.Value, LibraryLinkedLoadoutItem.LibraryItem, archive.Id);
        var result = await tx.Commit();
        return result[group];
    }

    private async Task AddToolRow(Loadout.ReadOnly loadout, string toolId, string outputGroupName)
    {
        using var tx = Connection.BeginTransaction();
        var row = new UserTool.New(tx)
        {
            InstallationId = loadout.InstallationId,
            Name = toolId,
            Exe = "/tools/" + toolId + ".exe",
            Arguments = "",
            RunVia = ToolRunVia.Auto,
        };
        tx.Add(row.Id, UserTool.ToolId, toolId);
        tx.Add(row.Id, UserTool.OutputGroupName, outputGroupName);
        await tx.Commit();
    }

    private GeneratedOutputId? MarkerOf(LoadoutId loadout, LoadoutItemGroupId group)
        => GeneratedOutputGroups.In(Connection.Db, loadout).TryGetValue(group, out var id) ? id : null;

    private ulong PriorityOf(LoadoutId loadout, LoadoutItemGroupId group)
        => LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout).Single(r => r.TargetId.Value == group.Value).Priority.Value;

    private async Task SetMarker(LoadoutItemGroupId group, GeneratedOutputId id)
    {
        using var tx = Connection.BeginTransaction();
        tx.Add(group.Value, LoadoutItemGroup.GeneratedOutputGroup, id.Value);
        await tx.Commit();
    }

    [Fact]
    public async Task APlainGroupNamedLikeTheDefinitionWithNothingAboveItGetsTheIdAndStaysPut()
    {
        var loadout = await CreateLoadout();
        await ModAbove(loadout, "Older mod");
        var group = await UnmarkedOutput(loadout, LodName);
        var priority = PriorityOf(loadout.LoadoutId, group);
        var files = LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).Where(i => i.HasParent() && i.ParentId.Value == group.Value).Select(i => i.Id).ToArray();

        (await Pass().Run()).Should().Be(1);

        MarkerOf(loadout.LoadoutId, group).Should().Be(Lod);
        PriorityOf(loadout.LoadoutId, group).Should().Be(priority);
        LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).Where(i => i.HasParent() && i.ParentId.Value == group.Value).Select(i => i.Id).Should().BeEquivalentTo(files);
        files.Should().NotBeEmpty();
    }

    [Fact]
    public async Task TheSameGroupWithAModAboveItStaysUnmarked()
    {
        var loadout = await CreateLoadout();
        var group = await UnmarkedOutput(loadout, LodName);
        await ModAbove(loadout);

        (await Pass().Run()).Should().Be(0);

        MarkerOf(loadout.LoadoutId, group).Should().BeNull();
    }

    [Fact]
    public async Task ADisabledSetAsideGroupAboveTheOutputDoesNotKeepItUnmarked()
    {
        var loadout = await CreateLoadout();
        var group = await UnmarkedOutput(loadout, LodName);
        var setAside = await ModAbove(loadout, "Set aside files");
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(setAside.Value, LoadoutItemGroup.SetAsideGroup, Null.Instance);
            tx.Add(setAside.Value, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        (await Pass().Run()).Should().Be(1, "the set-aside group wins no paths, so the output can be marked where it is");

        MarkerOf(loadout.LoadoutId, group).Should().Be(Lod);
    }

    [Fact]
    public async Task ADisabledOrdinaryModAboveTheOutputStillKeepsItUnmarked()
    {
        var loadout = await CreateLoadout();
        var group = await UnmarkedOutput(loadout, LodName);
        var mod = await ModAbove(loadout, "Switched off for now");
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(mod.Value, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        (await Pass().Run()).Should().Be(0, "the player can switch it back on, and it would then outrank the output");

        MarkerOf(loadout.LoadoutId, group).Should().BeNull();
    }

    [Fact]
    public async Task TwoOutputGroupsOnTopOfTheOrderAreBothMarked()
    {
        var loadout = await CreateLoadout();
        await ModAbove(loadout, "Older mod");
        var lod = await UnmarkedOutput(loadout, LodName, "lod.esp");
        var patch = await UnmarkedOutput(loadout, PatchName, "patch.esp");

        (await Pass().Run()).Should().Be(2);

        MarkerOf(loadout.LoadoutId, lod).Should().Be(Lod);
        MarkerOf(loadout.LoadoutId, patch).Should().Be(Patch);
    }

    [Fact]
    public async Task TwoOutputGroupsOnTopAreBothMarkedWhicheverIsHigher()
    {
        var loadout = await CreateLoadout();
        var patch = await UnmarkedOutput(loadout, PatchName, "patch.esp");
        var lod = await UnmarkedOutput(loadout, LodName, "lod.esp");

        (await Pass().Run()).Should().Be(2);

        MarkerOf(loadout.LoadoutId, lod).Should().Be(Lod);
        MarkerOf(loadout.LoadoutId, patch).Should().Be(Patch);
    }

    [Fact]
    public async Task AGroupNamedByAToolRowsOutputGroupNameGetsTheId()
    {
        var loadout = await CreateLoadout();
        await AddToolRow(loadout, "dyndolod", "My LOD");
        var group = await UnmarkedOutput(loadout, "My LOD");

        (await Pass().Run()).Should().Be(1);

        MarkerOf(loadout.LoadoutId, group).Should().Be(Lod);
    }

    [Fact]
    public async Task AToolRowNamesTheGroupOfItsOwnToolsOutputOnly()
    {
        var loadout = await CreateLoadout();
        await AddToolRow(loadout, "bashed-patch", "My patch");
        var lookalike = await UnmarkedOutput(loadout, "Another group", "other.esp");
        var patch = await UnmarkedOutput(loadout, "My patch", "patch.esp");

        (await Pass().Run()).Should().Be(1);

        MarkerOf(loadout.LoadoutId, patch).Should().Be(Patch);
        MarkerOf(loadout.LoadoutId, lookalike).Should().BeNull();
    }

    [Fact]
    public async Task ACollectionALibraryModAndANestedGroupOfThatNameAreLeftAlone()
    {
        var loadout = await CreateLoadout();
        var collection = await CreateCollection(loadout.LoadoutId, LodName);
        using (var tx = Connection.BeginTransaction())
        {
            SilverModManager.DataModel.LoadoutManager.AddEmptyGroup(tx, loadout.LoadoutId, LodName, LoadoutItemGroupId.From(collection.Id));
            await tx.Commit();
        }
        var mod = await LibraryMod(loadout, LodName);

        (await Pass().Run()).Should().Be(0);

        GeneratedOutputGroups.In(Connection.Db, loadout.LoadoutId).Should().BeEmpty();
        LoadoutItemGroup.FindByGeneratedOutputGroup(Connection.Db, Lod.Value).Should().BeEmpty();
        MarkerOf(loadout.LoadoutId, mod).Should().BeNull();
    }

    [Fact]
    public async Task ALoadoutThatAlreadyHoldsTheIdGetsNoSecondGroupMarked()
    {
        var loadout = await CreateLoadout();
        var held = await UnmarkedOutput(loadout, "Renamed LOD", "held.esp");
        await SetMarker(held, Lod);
        var lookalike = await UnmarkedOutput(loadout, LodName, "other.esp");

        (await Pass().Run()).Should().Be(0);

        MarkerOf(loadout.LoadoutId, lookalike).Should().BeNull();
        LoadoutItemGroup.FindByGeneratedOutputGroup(Connection.Db, Lod.Value).Should().ContainSingle();
    }

    [Fact]
    public async Task AGroupNamedLikeTheDefinitionButMarkedForAnotherOutputIsNotRemarked()
    {
        var loadout = await CreateLoadout();
        var group = await UnmarkedOutput(loadout, LodName);
        await SetMarker(group, Patch);

        (await Pass().Run()).Should().Be(0);

        MarkerOf(loadout.LoadoutId, group).Should().Be(Patch);
    }

    [Fact]
    public async Task ASecondRunReturnsZeroAndWritesNothing()
    {
        var loadout = await CreateLoadout();
        await UnmarkedOutput(loadout, LodName);
        var pass = Pass();
        (await pass.Run()).Should().Be(1);
        var before = Connection.Db.BasisTxId;

        (await pass.Run()).Should().Be(0);

        Connection.Db.BasisTxId.Should().Be(before);
    }

    [Fact]
    public async Task AnOutputThatDoesNotApplyToTheGamesGameMarksNothing()
    {
        var loadout = await CreateLoadout();
        var group = await UnmarkedOutput(loadout, LodName);
        var pass = PassFor(Definition(Elsewhere, "dyndolod", LodName, applies: false));

        (await pass.Run()).Should().Be(0);

        MarkerOf(loadout.LoadoutId, group).Should().BeNull();
    }
}
