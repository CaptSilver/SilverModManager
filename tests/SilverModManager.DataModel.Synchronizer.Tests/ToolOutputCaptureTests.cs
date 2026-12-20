using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Tools;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.Errors;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Loadouts;
using Xunit;

namespace SilverModManager.DataModel.Synchronizer.Tests;

/// <summary>
/// A folder a tool wrote becomes a group of the loadout. It has to beat the mods already installed, because tool
/// output exists to replace what they ship, and a second run replaces the first run's files.
/// </summary>
public class ToolOutputCaptureTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<ToolOutputCaptureTests>(helper)
{
    private const string GroupName = "DynDOLOD Output";
    private static readonly GamePath Data = new(LocationId.Game, "Data");
    private static readonly GamePath Mesh = new(LocationId.Game, "Data/meshes/a.nif");

    private ToolOutputCapture Capture => ServiceProvider.GetRequiredService<ToolOutputCapture>();

    private AbsolutePath OutputFolder(params (string Path, string Content)[] files)
    {
        var folder = TemporaryFileManager.CreateFolder().Path;
        foreach (var (path, content) in files)
        {
            var file = folder / RelativePath.FromUnsanitizedInput(path);
            file.Parent.CreateDirectory();
            File.WriteAllText(file.GetFullPath(), content);
        }
        return folder;
    }

    private static readonly string[] IgnoreLogs = ["*.log"];

    private LoadoutItemGroup.ReadOnly GroupsNamed(Loadout.ReadOnly loadout, string name) =>
        LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).OfTypeLoadoutItemGroup()
            .Single(g => g.AsLoadoutItem().Name == name);

    private List<(GamePath Path, Hash Hash)> FilesOf(LoadoutItemGroup.ReadOnly group) =>
        Refresh(group).Children.OfTypeLoadoutItemWithTargetPath().OfTypeLoadoutFile()
            .Select(c => (Path: (GamePath)c.AsLoadoutItemWithTargetPath().TargetPath, Hash: c.Hash))
            .OrderBy(f => f.Path.Path.ToString(), StringComparer.Ordinal).ToList();

    private IEnumerable<ConflictPriority> PriorityRows(Loadout.ReadOnly loadout, LoadoutItemGroupId group) =>
        LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).Where(r => r.TargetId.Value == group.Value).Select(r => r.Priority);

    private async Task<LoadoutItemGroupId> ModWithPriority(Loadout.ReadOnly loadout, string name, ulong priority, params string[] paths)
    {
        LoadoutItemGroupId group;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, paths.Select(p => (RelativePath)p), loadout.LoadoutId, name);
            await tx.Commit();
        }
        group = LoadoutItemGroupId.From(GroupsNamed(loadout, name).Id);
        using (var tx = Connection.BeginTransaction())
        {
            _ = new LoadoutItemGroupPriority.New(tx) { LoadoutId = loadout.LoadoutId, TargetId = group, Priority = ConflictPriority.From(priority) };
            await tx.Commit();
        }
        return group;
    }

    [Fact]
    public async Task AFolderBecomesANamedGroupOfFilesUnderTheTargetWithoutTheIgnoredOnes()
    {
        var loadout = await CreateLoadout();
        var folder = OutputFolder(("meshes/a.nif", "mesh"), ("X.esp", "plugin"), ("X.log", "noise"));

        var result = await Capture.CaptureFolder(loadout, folder, Data, new ToolOutputGroup(GroupName, null), IgnoreLogs);

        result.FileCount.Should().Be(2);
        var group = GroupsNamed(Refresh(loadout), GroupName);
        group.Id.Should().Be(result.Group.Value);
        FilesOf(group).Select(f => f.Path).Should().Equal(
            new GamePath(LocationId.Game, "Data/X.esp"),
            new GamePath(LocationId.Game, "Data/meshes/a.nif"));
        FilesOf(group).Select(f => f.Hash).Should().BeEquivalentTo(new[] { Encoding.UTF8.GetBytes("mesh").xxHash3(), Encoding.UTF8.GetBytes("plugin").xxHash3() });
    }

    [Fact]
    public async Task CapturedFilesAreBackedUpInTheFileStore()
    {
        var loadout = await CreateLoadout();
        var folder = OutputFolder(("meshes/a.nif", "backed up bytes"));

        await Capture.CaptureFolder(loadout, folder, Data, new ToolOutputGroup(GroupName, null), []);

        var identity = FileIdentity.XxHash3(Encoding.UTF8.GetBytes("backed up bytes").xxHash3());
        (await FileStore.HaveFile(identity)).Should().BeTrue();
        (await FileStore.Load(identity)).Should().Equal(Encoding.UTF8.GetBytes("backed up bytes"));
    }

    [Fact]
    public async Task ANewGroupGetsAPriorityRowAboveEveryExistingGroup()
    {
        var loadout = await CreateLoadout();
        var mod = await ModWithPriority(loadout, "Mod", 7, "Data/other.nif");
        var folder = OutputFolder(("meshes/a.nif", "mesh"));

        var result = await Capture.CaptureFolder(loadout, folder, Data, new ToolOutputGroup(GroupName, null), []);

        var rows = PriorityRows(Refresh(loadout), result.Group).ToList();
        rows.Should().ContainSingle();
        rows[0].Value.Should().BeGreaterThan(PriorityRows(Refresh(loadout), mod).Single().Value);
    }

    [Fact]
    public async Task ACapturedFileBeatsAModsFileAtTheSamePathAcrossSyncs()
    {
        var loadout = await CreateLoadout();
        await ModWithPriority(loadout, "LOD mod", 5, "Data/meshes/a.nif");
        var folder = OutputFolder(("meshes/a.nif", "captured bytes"));

        await Capture.CaptureFolder(loadout, folder, Data, new ToolOutputGroup(GroupName, null), []);
        loadout = await Synchronizer.Synchronize(Refresh(loadout));

        var disk = loadout.InstallationInstance.Locations.ToAbsolutePath(Mesh);
        (await disk.ReadAllTextAsync()).Should().Be("captured bytes");

        loadout = await Synchronizer.Synchronize(Refresh(loadout));
        (await disk.ReadAllTextAsync()).Should().Be("captured bytes", "a second sync must not extract the mod's file back over it");
    }

    [Fact]
    public async Task ASecondCaptureReplacesTheItemsAndKeepsTheGroupAndItsPriorityRow()
    {
        var loadout = await CreateLoadout();
        var first = await Capture.CaptureFolder(loadout, OutputFolder(("meshes/a.nif", "one"), ("old.esp", "gone soon")), Data, new ToolOutputGroup(GroupName, null), []);
        loadout = await Synchronizer.Synchronize(Refresh(loadout));
        var priorityBefore = PriorityRows(loadout, first.Group).Single();

        var second = await Capture.CaptureFolder(loadout, OutputFolder(("meshes/a.nif", "two")), Data, new ToolOutputGroup(GroupName, null), []);

        second.Group.Should().Be(first.Group);
        FilesOf(GroupsNamed(Refresh(loadout), GroupName)).Select(f => f.Path).Should().Equal(Mesh);
        PriorityRows(Refresh(loadout), second.Group).Should().ContainSingle().Which.Should().Be(priorityBefore);

        loadout = await Synchronizer.Synchronize(Refresh(loadout));
        var locations = loadout.InstallationInstance.Locations;
        (await locations.ToAbsolutePath(Mesh).ReadAllTextAsync()).Should().Be("two");
        locations.ToAbsolutePath(new GamePath(LocationId.Game, "Data/old.esp")).FileExists.Should().BeFalse("the second run did not write it");
    }

    [Fact]
    public async Task ACaptureWithNothingToKeepRefusesInsteadOfEmptyingTheGroup()
    {
        var loadout = await CreateLoadout();
        await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "kept")), Data, new ToolOutputGroup(GroupName, null), []);

        var act = () => Capture.CaptureFolder(Refresh(loadout), OutputFolder(("only.log", "noise")), Data, new ToolOutputGroup(GroupName, null), IgnoreLogs);

        var refusal = (await act.Should().ThrowAsync<EmptyToolOutputException>().WithMessage($"*{GroupName}*")).Which;
        refusal.Should().BeAssignableTo<UserFacingException>();
        refusal.GroupName.Should().Be(GroupName);
        FilesOf(GroupsNamed(Refresh(loadout), GroupName)).Should().ContainSingle();
    }

    private async Task<(CollectionGroup.ReadOnly Collection, LoadoutItemGroupId Mod)> CollectionNamedLikeTheOutput(Loadout.ReadOnly loadout)
    {
        var collection = await CreateCollection(loadout.LoadoutId, GroupName);
        using var tx = Connection.BeginTransaction();
        var mod = SilverModManager.DataModel.LoadoutManager.AddEmptyGroup(tx, loadout.LoadoutId, "Mod in the collection", LoadoutItemGroupId.From(collection.Id));
        var result = await tx.Commit();
        return (collection, result[mod]);
    }

    [Fact]
    public async Task ACollectionWithTheSameNameIsNeitherEmptiedNorReused()
    {
        var loadout = await CreateLoadout();
        var (collection, mod) = await CollectionNamedLikeTheOutput(loadout);

        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("meshes/a.nif", "mesh")), Data, new ToolOutputGroup(GroupName, null), []);

        result.Group.Value.Should().NotBe(collection.Id);
        Refresh(collection).AsLoadoutItemGroup().Children.Select(c => c.Id).Should().Equal(mod.Value);
        LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).Count(i => i.Name == GroupName).Should().Be(2);
    }

    [Fact]
    public async Task ACollectionWithTheSameNameStaysOnWhenTheOutputIsSwitchedOff()
    {
        var loadout = await CreateLoadout();
        var (collection, _) = await CollectionNamedLikeTheOutput(loadout);
        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("a.esp", "x")), Data, new ToolOutputGroup(GroupName, null), []);

        (await Capture.SetEnabled(loadout.LoadoutId, new ToolOutputGroup(GroupName, null), enabled: false)).Should().BeTrue();

        Refresh(collection).AsLoadoutItemGroup().AsLoadoutItem().IsDisabled.Should().BeFalse();
        LoadoutItem.Load(Connection.Db, result.Group.Value).IsDisabled.Should().BeTrue();
    }

    [Fact]
    public async Task ACaptureAfterACollectionOfThatNameReusesItsOwnGroup()
    {
        var loadout = await CreateLoadout();
        await CollectionNamedLikeTheOutput(loadout);
        var first = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("a.esp", "one")), Data, new ToolOutputGroup(GroupName, null), []);

        var second = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("b.esp", "two")), Data, new ToolOutputGroup(GroupName, null), []);

        second.Group.Should().Be(first.Group);
    }
    private static readonly GeneratedOutputId Lod = new("dyndolod");
    private static readonly GeneratedOutputId Other = new("bashed-patch");

    private ToolOutputGroup Marked(GeneratedOutputId id, string name = GroupName) => new(name, id);

    private static ToolOutputGroup Plain(string name = GroupName) => new(name, null);

    private GeneratedOutputId? MarkerOf(LoadoutId loadout, LoadoutItemGroupId group)
        => GeneratedOutputGroups.In(Connection.Db, loadout).TryGetValue(group, out var id) ? id : null;

    private async Task Rename(LoadoutItemGroupId group, string name)
    {
        using var tx = Connection.BeginTransaction();
        tx.Add(group.Value, LoadoutItem.Name, name);
        await tx.Commit();
    }

    private int TopLevelGroups(Loadout.ReadOnly loadout, params string[] names)
        => LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).OfTypeLoadoutItemGroup()
            .Count(g => names.Contains(g.AsLoadoutItem().Name));

    [Fact]
    public async Task ACaptureWithAnOutputIdCreatesAGroupCarryingThatId()
    {
        var loadout = await CreateLoadout();

        var result = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "x")), Data, Marked(Lod), []);

        MarkerOf(loadout.LoadoutId, result.Group).Should().Be(Lod);
        PriorityRows(Refresh(loadout), result.Group).Should().ContainSingle();
    }

    [Fact]
    public async Task ASecondCaptureReusesTheMarkedGroupAfterItWasRenamedAndMakesNoSecondGroup()
    {
        var loadout = await CreateLoadout();
        var first = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "one")), Data, Marked(Lod), []);
        await Rename(first.Group, "My own name for the LOD");

        var second = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("b.esp", "two")), Data, Marked(Lod), []);

        second.Group.Should().Be(first.Group);
        TopLevelGroups(Refresh(loadout), GroupName, "My own name for the LOD").Should().Be(1);
        FilesOf(GroupsNamed(Refresh(loadout), "My own name for the LOD")).Select(f => f.Path).Should().Equal(new GamePath(LocationId.Game, "Data/b.esp"));
    }

    [Fact]
    public async Task APlainGroupWithTheExpectedNameAndNothingAboveItIsReusedAndMarkedKeepingItsPriorityRow()
    {
        var loadout = await CreateLoadout();
        var plain = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "old")), Data, Plain(), []);
        var priorityBefore = PriorityRows(Refresh(loadout), plain.Group).Single();

        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("b.esp", "new")), Data, Marked(Lod), []);

        result.Group.Should().Be(plain.Group);
        MarkerOf(loadout.LoadoutId, result.Group).Should().Be(Lod);
        PriorityRows(Refresh(loadout), result.Group).Should().ContainSingle().Which.Should().Be(priorityBefore);
        TopLevelGroups(Refresh(loadout), GroupName).Should().Be(1);
    }

    [Fact]
    public async Task APlainGroupWithAModAboveItIsReusedButStaysUnmarked()
    {
        var loadout = await CreateLoadout();
        var plain = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "old")), Data, Plain(), []);
        await ModWithPriority(Refresh(loadout), "Mod above", 10_000, "Data/other.nif");

        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("b.esp", "new")), Data, Marked(Lod), []);

        result.Group.Should().Be(plain.Group);
        MarkerOf(loadout.LoadoutId, result.Group).Should().BeNull("marking it would put its position under the output order's control and could change a winner");
        TopLevelGroups(Refresh(loadout), GroupName).Should().Be(1);
    }

    [Fact]
    public async Task ACollectionWithTheSameNameIsNeitherEmptiedNorReusedForATargetWithAnId()
    {
        var loadout = await CreateLoadout();
        var (collection, mod) = await CollectionNamedLikeTheOutput(loadout);

        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("meshes/a.nif", "mesh")), Data, Marked(Lod), []);

        result.Group.Value.Should().NotBe(collection.Id);
        Refresh(collection).AsLoadoutItemGroup().Children.Select(c => c.Id).Should().Equal(mod.Value);
        MarkerOf(loadout.LoadoutId, result.Group).Should().Be(Lod);
        LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).Count(i => i.Name == GroupName).Should().Be(2);
    }

    [Fact]
    public async Task ATargetWithoutAnIdReusesAGroupThatIsMarkedAndMakesNoDuplicate()
    {
        var loadout = await CreateLoadout();
        var marked = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "one")), Data, Marked(Lod), []);

        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("b.esp", "two")), Data, Plain(), []);

        result.Group.Should().Be(marked.Group);
        MarkerOf(loadout.LoadoutId, result.Group).Should().Be(Lod, "reusing the group by name leaves its marker alone");
        TopLevelGroups(Refresh(loadout), GroupName).Should().Be(1);
    }

    [Fact]
    public async Task ATargetWithAnotherIdLeavesAGroupMarkedForAnotherOutputAlone()
    {
        var loadout = await CreateLoadout();
        var theirs = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "theirs")), Data, Marked(Other), []);

        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("b.esp", "mine")), Data, Marked(Lod), []);

        result.Group.Should().NotBe(theirs.Group);
        MarkerOf(loadout.LoadoutId, result.Group).Should().Be(Lod);
        MarkerOf(loadout.LoadoutId, theirs.Group).Should().Be(Other);
        FilesOf(LoadoutItemGroup.Load(Connection.Db, theirs.Group.Value)).Select(f => f.Path).Should().Equal(new GamePath(LocationId.Game, "Data/a.esp"));
    }

    [Fact]
    public async Task SetEnabledSwitchesTheMarkedGroupAfterARename()
    {
        var loadout = await CreateLoadout();
        var result = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "x")), Data, Marked(Lod), []);
        await Rename(result.Group, "Renamed");

        (await Capture.SetEnabled(loadout.LoadoutId, Marked(Lod), enabled: false)).Should().BeTrue();

        LoadoutItem.Load(Connection.Db, result.Group.Value).IsDisabled.Should().BeTrue();
    }

    [Fact]
    public async Task GroupNameOfIsTheCurrentNameOfTheMarkedGroupAndTheTargetsNameWhenThereIsNone()
    {
        var loadout = await CreateLoadout();
        Capture.GroupNameOf(loadout.LoadoutId, Marked(Lod)).Should().Be(GroupName);
        var result = await Capture.CaptureFolder(loadout, OutputFolder(("a.esp", "x")), Data, Marked(Lod), []);
        await Rename(result.Group, "Renamed");

        Capture.GroupNameOf(loadout.LoadoutId, Marked(Lod)).Should().Be("Renamed");
    }
}
