using DynamicData.Kernel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.DataModel;
using SilverModManager.Games.Generic;
using SilverModManager.Games.Generic.Simple;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Platform.Proton.ToolRunner;
using SilverModManager.Platform.Proton.Tools;
using SilverModManager.Platform.Proton.UserTools;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.StandardGameLocators.TestHelpers;
using Xunit;

namespace SilverModManager.Platform.Proton.Tests.Tools;

/// <summary>
/// A tool row with a catalogue id lists under the games its definition applies to, and only there; a row
/// without one stays the plain program it always was.
/// </summary>
public class CatalogueToolProviderTests(ITestOutputHelper helper)
    : AIsolatedDefinedGameTest<CatalogueToolProviderTests>(helper, Definition.GameId)
{
    private static readonly SimpleGameDefinition Definition = new()
    {
        GameId = GameId.From("Tests.CatalogueTools"),
        DisplayName = "Catalogue Tools Game",
        NexusModsGameId = Optional<Sdk.NexusModsApi.NexusModsGameId>.None,
        Stores = new StoreIdentifiers(GameId.From("Tests.CatalogueTools")),
        Executable = "bin/game.exe",
        ModRoot = new ModLocation(ModLocationRoot.GameFolder, "My Mods"),
        Install = new SimpleInstallRules(),
    };

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddDefinedGame(Definition, (provider, definition) => new SimpleGame(provider, definition))
            .AddUniversalGameLocator(Definition.GameId, locationsFileSystem: IsolatedKnownFolders.Create);
    }

    private GeneratedOutputGraph _outputs = new([]);

    private readonly IToolRunner _runner = Substitute.For<IToolRunner>();
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();
    private readonly List<CliWrap.Command> _commands = [];

    private static ToolDefinition Catalogue(string id, string display, Func<IGame, bool> appliesTo, ToolOutput? output = null) => new()
    {
        Id = new ToolId(id),
        DisplayName = display,
        AppliesTo = appliesTo,
        ExecutableNames = _ => [id + ".exe"],
        Arguments = ArgumentTemplate.Empty,
        Output = output ?? ToolOutput.None,
    };

    private CatalogueToolProvider CatalogueProvider(params ToolDefinition[] definitions)
        => new(Connection, ModdingToolFactory(), definitions);

    private UserToolProvider UserProvider() => new(Connection, ModdingToolFactory());

    private ModdingToolFactory ModdingToolFactory()
    {
        var runner = _runner;
        var prefixResolver = Substitute.For<IPrefixResolver>();
        return new ModdingToolFactory(runner, _processRunner, new ToolArgumentResolver(), prefixResolver,
            ServiceProvider.GetRequiredService<ToolOutputCapture>(), new ToolPrefixSetup(runner, prefixResolver, new FakePrefixInspector()), _outputs);
    }

    private async Task AddRow(Loadout.ReadOnly loadout, string name, string exe, string? toolId = null, string? outputGroupName = null, string arguments = "")
    {
        using var tx = Connection.BeginTransaction();
        var row = new UserTool.New(tx)
        {
            InstallationId = loadout.InstallationId,
            Name = name,
            Exe = exe,
            Arguments = arguments,
            RunVia = ToolRunVia.Auto,
        };
        if (toolId is not null) tx.Add(row.Id, UserTool.ToolId, toolId);
        if (outputGroupName is not null) tx.Add(row.Id, UserTool.OutputGroupName, outputGroupName);
        await tx.Commit();
    }

    [Fact]
    public async Task ARowWithAToolIdListsUnderTheNameItWasSavedUnder()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "saved name", "/tools/dyndolod.exe", toolId: "dyndolod");

        var tools = CatalogueProvider(Catalogue("dyndolod", "DynDOLOD", _ => true)).GetTools(loadout).ToArray();

        var tool = tools.Should().ContainSingle().Which.Should().BeOfType<ModdingTool>().Subject;
        tool.Name.Should().Be("saved name");
        tool.Exe.Should().Be(FileSystem.FromUnsanitizedFullPath("/tools/dyndolod.exe"));
        tool.GameIds.Should().Equal(Definition.GameId);
    }

    [Fact]
    public async Task ARowSavedWithABlankNameListsUnderItsDefinitionsName()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "", "/tools/dyndolod.exe", toolId: "dyndolod");

        CatalogueProvider(Catalogue("dyndolod", "DynDOLOD", _ => true)).GetTools(loadout).Single().Name.Should().Be("DynDOLOD");
    }

    [Fact]
    public async Task ARowListsNothingForAGameItsDefinitionDoesNotApplyTo()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "TexGen", "/tools/texgen.exe", toolId: "texgen");

        var forOtherGame = Catalogue("texgen", "TexGen", game => game.GameId == GameId.From("Tests.Other"));

        CatalogueProvider(forOtherGame).GetTools(loadout).Should().BeEmpty();
    }

    [Fact]
    public async Task ARowWhoseDefinitionIsNotRegisteredIsSkippedNotCrashed()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "Gone", "/tools/gone.exe", toolId: "removed-from-catalogue");

        CatalogueProvider(Catalogue("dyndolod", "DynDOLOD", _ => true)).GetTools(loadout).Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyRowsWithAToolIdGoThroughTheCatalogueAndOnlyRowsWithoutOneThroughTheUserProvider()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "Mine", "/tools/mine.exe");
        await AddRow(loadout, "DynDOLOD", "/tools/dyndolod.exe", toolId: "dyndolod");

        CatalogueProvider(Catalogue("dyndolod", "DynDOLOD", _ => true)).GetTools(loadout).Select(t => t.Name).Should().Equal("DynDOLOD");
        UserProvider().GetTools(loadout).Select(t => t.Name).Should().Equal("Mine");
    }

    [Fact]
    public async Task AnOutputGroupNameOnTheRowRenamesTheGroupTheToolCapturesInto()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "DynDOLOD", "/tools/dyndolod.exe", toolId: "dyndolod", outputGroupName: "Winter LOD");
        await AddRow(loadout, "TexGen", "/tools/texgen.exe", toolId: "texgen");
        var mapsTo = new GamePath(LocationId.Game, "My Mods");

        var tools = CatalogueProvider(
                Catalogue("dyndolod", "DynDOLOD", _ => true, new ToolOutput.DeclaredFolder("DynDOLOD Output", mapsTo)),
                Catalogue("texgen", "TexGen", _ => true, new ToolOutput.DeclaredFolder("TexGen Output", mapsTo)))
            .GetTools(loadout).Cast<IToolWithOutput>().ToDictionary(t => ((ITool)t).Name, t => t.Output);

        tools["DynDOLOD"].Should().Be(new ToolOutput.DeclaredFolder("Winter LOD", mapsTo));
        tools["TexGen"].Should().Be(new ToolOutput.DeclaredFolder("TexGen Output", mapsTo));
    }

    private static GeneratedOutputDefinition OutputOf(string tool, string groupName) => new()
    {
        Id = new GeneratedOutputId(tool),
        DisplayName = tool,
        AppliesTo = _ => true,
        Tool = new ToolId(tool),
        GroupName = groupName,
        Capture = CaptureMode.Replace,
    };

    [Fact]
    public async Task ACatalogueToolReportsTheOutputIdOfItsDefinition()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "DynDOLOD", "/tools/dyndolod.exe", toolId: "dyndolod");
        await AddRow(loadout, "TexGen", "/tools/texgen.exe", toolId: "texgen");
        _outputs = new GeneratedOutputGraph([OutputOf("dyndolod", "DynDOLOD Output")]);

        var tools = CatalogueProvider(Catalogue("dyndolod", "DynDOLOD", _ => true), Catalogue("texgen", "TexGen", _ => true))
            .GetTools(loadout).Cast<IToolWithOutput>().ToDictionary(t => ((ITool)t).Name, t => t.OutputId);

        tools["DynDOLOD"].Should().Be(new GeneratedOutputId("dyndolod"));
        tools["TexGen"].Should().BeNull("the catalogue has no output for it");
    }

    [Fact]
    public async Task AHandAddedProgramReportsNoOutputId()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "Mine", "/tools/mine.exe");
        _outputs = new GeneratedOutputGraph([OutputOf("mine", "Mine Output")]);

        var tool = (IToolWithOutput)UserProvider().GetTools(loadout).Single();

        tool.OutputId.Should().BeNull();
    }

    [Fact]
    public async Task TwoRowsOfOneCatalogueToolWithDifferentGroupNamesCaptureIntoOneGroup()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "DynDOLOD", "/tools/dyndolod.exe", toolId: "dyndolod");
        await AddRow(loadout, "DynDOLOD again", "/tools/dyndolod.exe", toolId: "dyndolod", outputGroupName: "Winter LOD");
        var mapsTo = new GamePath(LocationId.Game, "My Mods");
        _outputs = new GeneratedOutputGraph([OutputOf("dyndolod", "DynDOLOD Output")]);
        var tools = CatalogueProvider(Catalogue("dyndolod", "DynDOLOD", _ => true, new ToolOutput.DeclaredFolder("DynDOLOD Output", mapsTo)))
            .GetTools(loadout).Cast<IToolWithOutput>().ToArray();
        var capture = ServiceProvider.GetRequiredService<ToolOutputCapture>();
        var results = new List<ToolOutputCaptureResult>();

        foreach (var tool in tools)
        {
            var folder = TemporaryFileManager.CreateFolder().Path;
            File.WriteAllText((folder / "a.esp").GetFullPath(), ((ITool)tool).Name);
            var declared = (ToolOutput.DeclaredFolder)tool.Output;
            results.Add(await capture.CaptureFolder(Refresh(loadout), folder, declared.MapsTo, new ToolOutputGroup(declared.GroupName, tool.OutputId), []));
        }

        tools.Select(t => ((ToolOutput.DeclaredFolder)t.Output).GroupName).Should().BeEquivalentTo("DynDOLOD Output", "Winter LOD");
        results[1].Group.Should().Be(results[0].Group);
        LoadoutItem.FindByLoadout(Connection.Db, loadout.LoadoutId).OfTypeLoadoutItemGroup()
            .Count(g => g.AsLoadoutItem().Name is "DynDOLOD Output" or "Winter LOD").Should().Be(1);
    }

    [Fact]
    public async Task AGameFolderToolsGroupIsRenamedToo()
    {
        var loadout = await CreateLoadout();
        await AddRow(loadout, "Pandora", "/tools/pandora.exe", toolId: "pandora", outputGroupName: "My Behaviours");

        var tool = CatalogueProvider(Catalogue("pandora", "Pandora", _ => true, new ToolOutput.GameFolder("Pandora Output")))
            .GetTools(loadout).Should().ContainSingle().Which.Should().BeAssignableTo<IToolWithOutput>().Subject;

        tool.Output.Should().Be(new ToolOutput.GameFolder("My Behaviours"));
    }

    [Fact]
    public async Task ASavedRowWithBlankArgumentsRunsWithTheDefinitionsArguments()
    {
        _runner.RunWindowsTool(default!, default, default!, default, default, default, default)
            .ReturnsForAnyArgs(_ => new ToolRunResult(0));
        _runner.Plan(default!, default, default!, default, default)
            .ReturnsForAnyArgs(_ => ToolRunPlan.Runnable("test", ["run"], FileSystem.FromUnsanitizedFullPath("/tools"), new Dictionary<string, string>()));
        var loadout = await CreateLoadout();
        await AddRow(loadout, "xEdit", "/tools/xedit.exe", toolId: "xedit");
        var definition = Catalogue("xedit", "xEdit", _ => true) with
        {
            Arguments = ArgumentTemplate.Of("-fixed"),
            ExtraArguments = (_, exeName) => [$"--for-{exeName}"],
        };

        var tool = (ModdingTool)CatalogueProvider(definition).GetTools(loadout).Single();
        await tool.Execute(loadout, CancellationToken.None);

        await _runner.Received().RunWindowsTool(Arg.Any<GameInstallation>(), Arg.Any<AbsolutePath>(),
            Arg.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "-fixed", "--for-xedit.exe" })),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<ToolRunVia>());
    }

    [Fact]
    public async Task EachSavedRowOfOneCatalogueToolKeepsTheNameItWasSavedUnder()
    {
        // A list registers the same program several times, once per entry of its own executables list.
        var loadout = await CreateLoadout();
        await AddRow(loadout, "SSEEdit", "/tools/xedit.exe", toolId: "xedit");
        await AddRow(loadout, "SSEEdit QAC", "/tools/xedit.exe", toolId: "xedit", arguments: "-qac");
        await AddRow(loadout, "SSEEdit Find Dirty", "/tools/xedit.exe", toolId: "xedit", arguments: "-dirty");

        var names = CatalogueProvider(Catalogue("xedit", "xEdit", _ => true)).GetTools(loadout).Select(t => t.Name);

        names.Should().BeEquivalentTo("SSEEdit", "SSEEdit QAC", "SSEEdit Find Dirty");
    }

    [Fact]
    public async Task AListToolsOwnArgumentsWinOverTheCatalogues()
    {
        _runner.RunWindowsTool(default!, default, default!, default, default, default, default)
            .ReturnsForAnyArgs(_ => new ToolRunResult(0));
        _runner.Plan(default!, default, default!, default, default)
            .ReturnsForAnyArgs(_ => ToolRunPlan.Runnable("test", ["run"], FileSystem.FromUnsanitizedFullPath("/tools"), new Dictionary<string, string>()));
        var loadout = await CreateLoadout();
        await AddRow(loadout, "SSEEdit", "/tools/xedit.exe", toolId: "xedit", arguments: "-listsown");
        var definition = Catalogue("xedit", "xEdit", _ => true) with
        {
            Arguments = ArgumentTemplate.Of("-fixed"),
            ExtraArguments = (_, exeName) => [$"--for-{exeName}"],
        };

        var tool = (ModdingTool)CatalogueProvider(definition).GetTools(loadout).Single();
        await tool.Execute(loadout, CancellationToken.None);

        await _runner.Received().RunWindowsTool(Arg.Any<GameInstallation>(), Arg.Any<AbsolutePath>(),
            Arg.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "-listsown" })),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<ToolRunVia>());
    }

    [Fact]
    public async Task ASavedRowStoredWithAutoRunsHowTheDefinitionSays()
    {
        _processRunner
            .RunAsync(Arg.Do<CliWrap.Command>(c => _commands.Add(c)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => new CliWrap.CommandResult(0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        var loadout = await CreateLoadout();
        await AddRow(loadout, "Wrye Bash", "/tools/wrye", toolId: "wrye");

        var tool = (ModdingTool)CatalogueProvider(Catalogue("wrye", "Wrye Bash", _ => true) with { RunVia = ToolRunVia.Native })
            .GetTools(loadout).Single();
        await tool.Execute(loadout, CancellationToken.None);

        _commands.Should().ContainSingle();
        await _runner.DidNotReceiveWithAnyArgs().RunWindowsTool(default!, default, default!, default, default, default, default);
    }
}
