using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using R3;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Rules;
using SilverModManager.DataModel.Sorting;
using SilverModManager.DataModel.Tools;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.StandardGameLocators.TestHelpers.StubbedGames;
using Xunit;
using Manager = SilverModManager.DataModel.LoadoutManager;

namespace SilverModManager.DataModel.Synchronizer.Tests;

/// <summary>
/// A tool's output exists to replace files the mods ship, so a mod installed after the tool ran must not outrank it.
/// Every mod here goes through the real install path, and the priority rows are whatever the install wrote.
/// </summary>
public class ToolOutputOrderTests(ITestOutputHelper helper) : AStubbedGameTest<ToolOutputOrderTests>(helper)
{
    private const string OutputName = "DynDOLOD Output";
    private const string ToolBytes = "bytes the tool wrote";
    private static readonly GamePath Data = new(LocationId.Game, "Data");
    private static readonly GamePath Mesh = new(LocationId.Game, "Data/meshes/a.nif");
    private static readonly GeneratedOutputId SomeOutput = new("test-output");

    // Under the test scratch root: a set aside trashes there rather than in the host's XDG_DATA_HOME.
    private readonly string _trashHome = TestScratch.Combine($"ToolOutputOrderTests-trash-{Guid.NewGuid():N}");

    protected override IServiceCollection AddServices(IServiceCollection services) =>
        base.AddServices(services).AddSingleton<ITrash>(new FreedesktopTrash(_trashHome));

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

    private async Task<LibraryArchive.ReadOnly> ArchiveOf(string name, params (string Path, string Content)[] files)
    {
        var contents = files.ToDictionary(f => (RelativePath)f.Path, f => Encoding.UTF8.GetBytes(f.Content));
        // A file of its own keeps two mods with the same files apart in the library.
        contents[(RelativePath)$"Data/mods/{name}.txt"] = Encoding.UTF8.GetBytes(name);
        await using var archiveFile = await CreateTestArchive(contents);
        return await RegisterLocalArchive(archiveFile.Path);
    }

    private async Task<LoadoutItemGroupId> Install(Loadout.ReadOnly loadout, string name, params (string Path, string Content)[] files)
    {
        var archive = await ArchiveOf(name, files);
        var result = await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout, installer: new StubbedGameInstaller(ServiceProvider));
        return result.LoadoutItemGroup!.Value.LoadoutItemGroupId;
    }

    private async Task<LoadoutItemGroupId> CaptureOutput(Loadout.ReadOnly loadout, GeneratedOutputId? id, string content = ToolBytes, string name = OutputName)
    {
        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(("meshes/a.nif", content)), Data, new ToolOutputGroup(name, id), []);
        return result.Group;
    }

    private List<LoadoutItemGroupPriority.ReadOnly> Rows(Loadout.ReadOnly loadout) =>
        LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).OrderBy(r => r.Priority).ToList();

    private ulong PriorityOf(Loadout.ReadOnly loadout, LoadoutItemGroupId group) => Rows(loadout).Single(r => r.TargetId == group).Priority.Value;

    private LoadoutItemGroupPriority.ReadOnly RowOf(Loadout.ReadOnly loadout, LoadoutItemGroupId group) => Rows(loadout).Single(r => r.TargetId == group);

    private List<LoadoutItemGroupId> Ascending(Loadout.ReadOnly loadout) => Rows(loadout).Select(r => r.TargetId).ToList();

    private string DiskText(Loadout.ReadOnly loadout) => File.ReadAllText(loadout.InstallationInstance.Locations.ToAbsolutePath(Mesh).GetFullPath());

    private void WinnerOfMeshShouldBe(Loadout.ReadOnly loadout, string content)
    {
        var winner = ((ALoadoutSynchronizer)Synchronizer).WinningFilesForTest(Refresh(loadout)).Single(r => r.Path == Mesh);
        winner.ItemType.Should().Be("Loadout");
        FileIdentity.ParseHex(winner.Identity).Should().Be(FileIdentity.XxHash3(Encoding.UTF8.GetBytes(content).xxHash3()));
    }

    [Fact]
    public async Task AModInstalledAfterACaptureRanksBelowTheOutputAndTheToolsFileKeepsWinning()
    {
        var loadout = await CreateLoadout();
        var a = await Install(loadout, "A", ("Data/meshes/a.nif", "mod a bytes"));
        var output = await CaptureOutput(loadout, SomeOutput);
        loadout = await Synchronizer.Synchronize(Refresh(loadout));
        DiskText(loadout).Should().Be(ToolBytes);

        var b = await Install(loadout, "B", ("Data/meshes/a.nif", "mod b bytes"));

        PriorityOf(loadout, b).Should().BeLessThan(PriorityOf(loadout, output));
        PriorityOf(loadout, b).Should().BeGreaterThan(PriorityOf(loadout, a), "it was installed after A and nothing says otherwise");
        WinnerOfMeshShouldBe(loadout, ToolBytes);

        loadout = await Synchronizer.Synchronize(Refresh(loadout));
        DiskText(loadout).Should().Be(ToolBytes, "the next sync must not write the later mod's copy over the tool's");
    }

    [Fact]
    public async Task AModInstalledAfterAGameFolderToolRunRanksBelowItsGroupAndTheDiskKeepsTheToolsFile()
    {
        var loadout = await CreateLoadout();
        await Install(loadout, "A", ("Data/meshes/a.nif", "mod a bytes"));
        loadout = await Synchronizer.Synchronize(Refresh(loadout));

        var tool = new WritingTool(loadout.Game.GameId, new ToolOutput.GameFolder(OutputName), l =>
        {
            var file = l.InstallationInstance.Locations.ToAbsolutePath(Mesh);
            file.Parent.CreateDirectory();
            File.WriteAllText(file.GetFullPath(), ToolBytes);
        }, SomeOutput);
        var manager = new ToolManager(NullLogger<ToolManager>.Instance, [tool], [], SynchronizerService, Capture, ServiceProvider.GetRequiredService<IDeploymentMountScopeFactory>());
        await manager.RunTool(tool, loadout, ServiceProvider.GetRequiredService<IJobMonitor>());

        loadout = Refresh(loadout);
        var output = GeneratedOutputGroups.Find(Connection.Db, loadout.LoadoutId, SomeOutput)!.Value.LoadoutItemGroupId;
        var b = await Install(loadout, "B", ("Data/meshes/a.nif", "mod b bytes"));

        PriorityOf(loadout, b).Should().BeLessThan(PriorityOf(loadout, output));
        loadout = await Synchronizer.Synchronize(Refresh(loadout));
        DiskText(loadout).Should().Be(ToolBytes);
    }

    [Fact]
    public async Task ABatchInstalledAfterACaptureRanksBelowTheOutputInInstallOrder()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var first = await ArchiveOf("First", ("Data/meshes/a.nif", "first"));
        var second = await ArchiveOf("Second", ("Data/meshes/a.nif", "second"));

        var groups = await LoadoutManager.InstallItems([first.AsLibraryFile().AsLibraryItem(), second.AsLibraryFile().AsLibraryItem()], loadout.LoadoutId);

        var (low, high) = (groups[0].LoadoutItemGroupId, groups[1].LoadoutItemGroupId);
        PriorityOf(loadout, high).Should().BeLessThan(PriorityOf(loadout, output));
        PriorityOf(loadout, low).Should().BeLessThan(PriorityOf(loadout, high));
    }

    [Fact]
    public async Task AGroupTheUserMovedAboveTheOutputStaysThereThroughALaterInstall()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var chosen = await Install(loadout, "Chosen", ("Data/meshes/a.nif", "chosen"));
        await LoadoutManager.ResolveFileConflicts([RowOf(loadout, chosen).LoadoutItemGroupPriorityId], RowOf(loadout, output).LoadoutItemGroupPriorityId);
        PriorityOf(loadout, chosen).Should().BeGreaterThan(PriorityOf(loadout, output), "the move put it there");

        var later = await Install(loadout, "Later", ("Data/other.nif", "later"));

        PriorityOf(loadout, chosen).Should().BeGreaterThan(PriorityOf(loadout, output));
        PriorityOf(loadout, later).Should().BeLessThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task AStoredRuleThatPutsAnExistingGroupAfterTheOutputIsHonouredByALaterInstall()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var ruled = await Install(loadout, "Ruled", ("Data/meshes/a.nif", "ruled"));
        await LoadoutManager.AddGroupRule(loadout.LoadoutId, ruled, output, GroupRuleKind.After);

        var later = await Install(loadout, "Later", ("Data/other.nif", "later"));

        PriorityOf(loadout, ruled).Should().BeGreaterThan(PriorityOf(loadout, output));
        PriorityOf(loadout, later).Should().BeLessThan(PriorityOf(loadout, output));
    }

    // The rule row is stored with the group, the way a rule written for a group the same transaction creates is.
    private async Task<LoadoutItemGroupId> CreateRuled(Loadout.ReadOnly loadout, string name, LoadoutItemGroupId other, GroupRuleKind kind)
    {
        using var tx = Connection.BeginTransaction();
        var created = AddEmptyGroup(tx, loadout.LoadoutId, name);
        _ = new LoadoutGroupRule.New(tx) { LoadoutId = loadout.LoadoutId, SourceId = created, OtherId = other, Kind = kind };
        tx.Add(new Manager.ApplyGroupRulesTxFunc(loadout.LoadoutId, new RuleDelta
        {
            NewGroups = [created],
            Candidates = [new GroupRule(created, other, kind)],
        }));
        var result = await tx.Commit();
        return LoadoutItemGroupId.From(result[created.Value]);
    }

    [Fact]
    public async Task AStoredRuleOnAGroupTheTransactionCreatesKeepsItAboveTheOutputThroughALaterInstall()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);

        var ruled = await CreateRuled(loadout, "Ruled on creation", output, GroupRuleKind.After);
        PriorityOf(loadout, ruled).Should().BeGreaterThan(PriorityOf(loadout, output), "the rule that is stored says it loads after the output");

        var later = await Install(loadout, "Later", ("Data/other.nif", "later"));

        PriorityOf(loadout, ruled).Should().BeGreaterThan(PriorityOf(loadout, output), "the next resolve puts it where the rule says, so the first one has to agree");
        PriorityOf(loadout, later).Should().BeLessThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task AGroupThatMustLoadAfterAnotherGroupAboveTheOutputStaysAboveItThroughALaterInstall()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var chosen = await Install(loadout, "Chosen", ("Data/meshes/a.nif", "chosen"));
        await LoadoutManager.ResolveFileConflicts([RowOf(loadout, chosen).LoadoutItemGroupPriorityId], RowOf(loadout, output).LoadoutItemGroupPriorityId);

        var follower = await CreateRuled(loadout, "Follower", chosen, GroupRuleKind.After);
        PriorityOf(loadout, follower).Should().BeGreaterThan(PriorityOf(loadout, chosen));
        PriorityOf(loadout, follower).Should().BeGreaterThan(PriorityOf(loadout, output), "it has to stay above the group it loads after, which is above the output");

        await Install(loadout, "Later", ("Data/other.nif", "later"));

        PriorityOf(loadout, follower).Should().BeGreaterThan(PriorityOf(loadout, chosen));
        PriorityOf(loadout, follower).Should().BeGreaterThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task AGroupWithARuleThatDoesNotReachTheOutputIsStillLoweredBelowIt()
    {
        var loadout = await CreateLoadout();
        var below = await Install(loadout, "Below", ("Data/meshes/b.nif", "below"));
        var output = await CaptureOutput(loadout, SomeOutput);

        var ruled = await CreateRuled(loadout, "Ruled", below, GroupRuleKind.After);

        PriorityOf(loadout, ruled).Should().BeLessThan(PriorityOf(loadout, output));
        PriorityOf(loadout, ruled).Should().BeGreaterThan(PriorityOf(loadout, below));
    }

    [Fact]
    public async Task TwoEmptyGroupsAddedInOneTransactionAfterACaptureAreRefused()
    {
        var loadout = await CreateLoadout();
        await CaptureOutput(loadout, SomeOutput);

        using var tx = Connection.BeginTransaction();
        Manager.AddEmptyGroup(tx, loadout.LoadoutId, "One");
        Manager.AddEmptyGroup(tx, loadout.LoadoutId, "Two");
        var act = async () => await tx.Commit();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*both renumber*");
    }

    [Fact]
    public async Task TwoEmptyGroupsAddedInOneTransactionWithoutAnOutputBothGoOnTop()
    {
        var loadout = await CreateLoadout();

        LoadoutItemGroupId one, two;
        using (var tx = Connection.BeginTransaction())
        {
            one = Manager.AddEmptyGroup(tx, loadout.LoadoutId, "One");
            two = Manager.AddEmptyGroup(tx, loadout.LoadoutId, "Two");
            var result = await tx.Commit();
            (one, two) = (LoadoutItemGroupId.From(result[one.Value]), LoadoutItemGroupId.From(result[two.Value]));
        }

        Ascending(loadout).Should().BeEquivalentTo([one, two], "each group has a row of its own");
    }

    [Fact]
    public async Task AReplacementOfAGroupThatOutrankedTheOutputStaysAboveIt()
    {
        var loadout = await CreateLoadout();
        var old = await Install(loadout, "Old", ("Data/meshes/a.nif", "old"));
        var output = await CaptureOutput(loadout, SomeOutput);
        await LoadoutManager.ResolveFileConflicts([RowOf(loadout, old).LoadoutItemGroupPriorityId], RowOf(loadout, output).LoadoutItemGroupPriorityId);
        PriorityOf(loadout, old).Should().BeGreaterThan(PriorityOf(loadout, output), "the move put it there");
        var before = Ascending(loadout).ToHashSet();
        var replacement = await ArchiveOf("Replacement", ("Data/meshes/a.nif", "replacement"));

        await LoadoutManager.ReplaceItems(loadout.LoadoutId, [old], replacement.AsLibraryFile().AsLibraryItem());

        var added = Ascending(loadout).Where(g => !before.Contains(g)).ToList();
        added.Should().ContainSingle();
        PriorityOf(loadout, added[0]).Should().BeGreaterThan(PriorityOf(loadout, output), "the user chose to have this mod win over the output, and updating it does not change that");
    }

    [Fact]
    public async Task AReplacementInstalledAfterACaptureRanksBelowTheOutput()
    {
        var loadout = await CreateLoadout();
        var old = await Install(loadout, "Old", ("Data/meshes/a.nif", "old"));
        var output = await CaptureOutput(loadout, SomeOutput);
        var before = Ascending(loadout).ToHashSet();
        var replacement = await ArchiveOf("Replacement", ("Data/meshes/a.nif", "replacement"));

        await LoadoutManager.ReplaceItems(loadout.LoadoutId, [old], replacement.AsLibraryFile().AsLibraryItem());

        var added = Ascending(loadout).Where(g => !before.Contains(g)).ToList();
        added.Should().ContainSingle();
        PriorityOf(loadout, added[0]).Should().BeLessThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task ANewGroupWhoseOnlyOutputIsOldAndUnmarkedStillLandsOnTop()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, id: null);
        var above = await Install(loadout, "Above", ("Data/meshes/a.nif", "above"));

        var latest = await Install(loadout, "Latest", ("Data/other.nif", "latest"));

        Ascending(loadout).Should().Equal(output, above, latest);
    }

    [Fact]
    public async Task AGroupMadeByTheOverridesMoverAfterACaptureRanksBelowTheOutput()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);

        var created = await ServiceProvider.GetRequiredService<IOverridesMover>().CreateEmptyGroup(loadout.LoadoutId, "Kept edits");

        PriorityOf(loadout, created).Should().BeLessThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task TheSetAsideGroupMadeAfterACaptureRanksBelowTheOutput()
    {
        var loadout = await CreateLoadout();
        var path = new GamePath(LocationId.Game, "Data/loose.txt");
        var disk = loadout.InstallationInstance.Locations.ToAbsolutePath(path);
        disk.Parent.CreateDirectory();
        await disk.WriteAllTextAsync("a file the player dropped in");
        loadout = Refresh(await Synchronizer.Synchronize(loadout));
        var output = await CaptureOutput(loadout, SomeOutput);

        var result = await ServiceProvider.GetRequiredService<ISetAsideFiles>().SetAside(Refresh(loadout), [path], CancellationToken.None);

        PriorityOf(loadout, result.Group).Should().BeLessThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task AListedBlockCannotPutAJustInstalledGroupAboveTheOutput()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var installed = await Install(loadout, "Installed", ("Data/meshes/a.nif", "installed"));

        using (var tx = Connection.BeginTransaction())
        {
            LoadoutManager.SetGroupOrder(loadout.LoadoutId, [installed, output], tx, newGroups: new HashSet<LoadoutItemGroupId> { installed });
            await tx.Commit();
        }

        PriorityOf(loadout, installed).Should().BeLessThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task AListedBlockKeepsAGroupThatAlreadyOutrankedTheOutputAbove()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var chosen = await Install(loadout, "Chosen", ("Data/meshes/a.nif", "chosen"));
        await LoadoutManager.ResolveFileConflicts([RowOf(loadout, chosen).LoadoutItemGroupPriorityId], RowOf(loadout, output).LoadoutItemGroupPriorityId);

        using (var tx = Connection.BeginTransaction())
        {
            LoadoutManager.SetGroupOrder(loadout.LoadoutId, [chosen, output], tx, newGroups: new HashSet<LoadoutItemGroupId> { chosen });
            await tx.Commit();
        }

        PriorityOf(loadout, chosen).Should().BeGreaterThan(PriorityOf(loadout, output));
    }

    [Fact]
    public async Task AListedBlockGroupWithNoPriorityRowEndsBelowTheOutput()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);

        LoadoutItemGroupId rowless;
        using (var tx = Connection.BeginTransaction())
        {
            rowless = AddEmptyGroup(tx, loadout.LoadoutId, "Made by a modlist");
            LoadoutManager.SetGroupOrder(loadout.LoadoutId, [rowless, output], tx);
            var result = await tx.Commit();
            rowless = LoadoutItemGroupId.From(result[rowless.Value]);
        }

        PriorityOf(loadout, rowless).Should().BeLessThan(PriorityOf(loadout, output));
    }

    private sealed class WritingTool(GameId game, ToolOutput output, Action<Loadout.ReadOnly> body, GeneratedOutputId? outputId) : ITool, IToolWithOutput
    {
        public IEnumerable<GameId> GameIds => [game];
        public string Name => "Writing tool";
        public ToolOutput Output => output;
        public bool DisableOwnOutputDuringRun => false;
        public GeneratedOutputId? OutputId => outputId;
        public IReadOnlyList<string> IgnoredOutput => [];

        public IJobTask<ITool, Unit> StartJob(Loadout.ReadOnly loadout, IJobMonitor monitor, CancellationToken cancellationToken)
            => monitor.Begin<ITool, Unit>(this, _ =>
            {
                body(loadout);
                return ValueTask.FromResult(Unit.Default);
            });
    }
}

/// <summary>
/// Where a new output group goes among the outputs the game already has, by the dependency order of its outputs:
/// directly under one that builds after it, directly over one that builds before it, otherwise on top.
/// </summary>
public class ToolOutputGraphOrderTests(ITestOutputHelper helper) : AStubbedGameTest<ToolOutputGraphOrderTests>(helper)
{
    private static readonly GeneratedOutputId Early = new("early");
    private static readonly GeneratedOutputId Middle = new("middle");
    private static readonly GeneratedOutputId Late = new("late");
    private static readonly GeneratedOutputId Independent = new("independent");
    private static readonly GamePath Data = new(LocationId.Game, "Data");

    private static GeneratedOutputDefinition Definition(GeneratedOutputId id, params GeneratedOutputId[] dependsOn) => new()
    {
        Id = id,
        DisplayName = id.Value,
        AppliesTo = _ => true,
        Tool = new ToolId($"{id.Value}-tool"),
        GroupName = $"{id.Value} output",
        Capture = CaptureMode.Replace,
        DependsOn = dependsOn,
    };

    // Registered first, so graph order puts it before every other output although none of them depends on it.
    protected override IServiceCollection AddServices(IServiceCollection services) => base.AddServices(services)
        .AddSingleton(Definition(Independent))
        .AddSingleton(Definition(Early))
        .AddSingleton(Definition(Middle, Early))
        .AddSingleton(Definition(Late, Middle));

    private async Task<LoadoutItemGroupId> Install(Loadout.ReadOnly loadout, string name)
    {
        await using var archiveFile = await CreateTestArchive(new Dictionary<RelativePath, byte[]> { { (RelativePath)$"Data/mods/{name}.txt", Encoding.UTF8.GetBytes(name) } });
        var archive = await RegisterLocalArchive(archiveFile.Path);
        var result = await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout, installer: new StubbedGameInstaller(ServiceProvider));
        return result.LoadoutItemGroup!.Value.LoadoutItemGroupId;
    }

    private async Task<LoadoutItemGroupId> Output(Loadout.ReadOnly loadout, GeneratedOutputId id)
    {
        var folder = TemporaryFileManager.CreateFolder().Path;
        var file = folder / "meshes" / $"{id.Value}.nif";
        file.Parent.CreateDirectory();
        File.WriteAllText(file.GetFullPath(), id.Value);
        var result = await ServiceProvider.GetRequiredService<ToolOutputCapture>()
            .CaptureFolder(Refresh(loadout), folder, Data, new ToolOutputGroup($"{id.Value} output", id), []);
        return result.Group;
    }

    private List<LoadoutItemGroupId> Ascending(Loadout.ReadOnly loadout) =>
        LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).OrderBy(r => r.Priority).Select(r => r.TargetId).ToList();

    [Fact]
    public async Task ANewOutputLandsDirectlyBelowTheOutputThatBuildsAfterIt()
    {
        var loadout = await CreateLoadout();
        var a = await Install(loadout, "A");
        var late = await Output(loadout, Late);
        var c = await Install(loadout, "C");

        var middle = await Output(loadout, Middle);

        Ascending(loadout).Should().Equal(a, c, middle, late);
    }

    [Fact]
    public async Task ANewOutputWithOnlyAnEarlierOneLandsDirectlyAboveIt()
    {
        var loadout = await CreateLoadout();
        var a = await Install(loadout, "A");
        var early = await Output(loadout, Early);
        var c = await Install(loadout, "C");

        var late = await Output(loadout, Late);

        Ascending(loadout).Should().Equal(a, c, early, late);
    }

    [Fact]
    public async Task TheFirstOutputLandsAboveEveryExistingGroup()
    {
        var loadout = await CreateLoadout();
        var a = await Install(loadout, "A");
        var b = await Install(loadout, "B");

        var middle = await Output(loadout, Middle);

        Ascending(loadout).Should().Equal(a, b, middle);
    }

    [Fact]
    public async Task ANewOutputThatNoExistingOutputDependsOnOrBuildsOnLandsOnTop()
    {
        var loadout = await CreateLoadout();
        var a = await Install(loadout, "A");
        var late = await Output(loadout, Late);
        var c = await Install(loadout, "C");

        var independent = await Output(loadout, Independent);

        Ascending(loadout).Should().Equal(a, c, late, independent);
    }
}
