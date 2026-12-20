using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Games.CreationEngine.Tools;
using SilverModManager.Sdk.Games;
using Xunit;

namespace SilverModManager.Games.CreationEngine.Tests.Tools;

/// <summary>
/// The generated outputs the Creation Engine project registers, and the guard that keeps them in step with the tool
/// catalogue.
/// </summary>
public class CreationEngineGeneratedOutputsTests(IServiceProvider provider)
{
    private IEnumerable<IGame> Games => provider.GetServices<IGame>();

    private GeneratedOutputDefinition Definition(string id) =>
        provider.GetServices<GeneratedOutputDefinition>().Single(d => d.Id == new GeneratedOutputId(id));

    [Fact]
    public void TheShippedCatalogueAndEveryGameAgree()
    {
        var act = () => CreationEngineGeneratedOutputs.CheckHookups(CreationEngineToolCatalogue.All, Games);

        act.Should().NotThrow();
    }

    [Fact]
    public void ACatalogueToolWithKeptOutputAndNoDefinitionIsReported()
    {
        var extra = CreationEngineToolCatalogue.All[0] with
        {
            Id = new ToolId("brand-new-tool"),
            Output = new ToolOutput.GameFolder("Brand New Output"),
        };

        var act = () => CreationEngineGeneratedOutputs.CheckHookups([.. CreationEngineToolCatalogue.All, extra], Games);

        act.Should().Throw<InvalidOperationException>().WithMessage("*brand-new-tool*no generated output definition*");
    }

    [Fact]
    public void AToolWithoutKeptOutputNeedsNoDefinition()
    {
        var extra = CreationEngineToolCatalogue.All[0] with { Id = new ToolId("viewer"), Output = ToolOutput.None };

        var act = () => CreationEngineGeneratedOutputs.CheckHookups([.. CreationEngineToolCatalogue.All, extra], Games);

        act.Should().NotThrow();
    }

    [Fact]
    public void AGroupNameThatDiffersFromTheToolsIsReported()
    {
        var renamed = CreationEngineToolCatalogue.All
            .Select(t => t.Id == new ToolId("xedit") ? t with { Output = new ToolOutput.GameFolder("Renamed Output") } : t)
            .ToList();

        var act = () => CreationEngineGeneratedOutputs.CheckHookups(renamed, Games);

        act.Should().Throw<InvalidOperationException>().WithMessage("*xedit*Renamed Output*");
    }

    [Fact]
    public void ACaptureThatDoesNotMatchTheToolsOutputKindIsReported()
    {
        // xEdit writes into the game folder, so a tool that now declares a folder would need Replace, not Merge.
        var declared = CreationEngineToolCatalogue.All
            .Select(t => t.Id == new ToolId("xedit") ? t with { Output = new ToolOutput.DeclaredFolder("xEdit Output", new GamePath(LocationId.Game, "Data")) } : t)
            .ToList();

        var act = () => CreationEngineGeneratedOutputs.CheckHookups(declared, Games);

        act.Should().Throw<InvalidOperationException>().WithMessage("*xedit*Merge*Replace*");
    }

    [Fact]
    public void ADefinitionWhoseToolKeepsNoOutputIsReported()
    {
        var silenced = CreationEngineToolCatalogue.All
            .Select(t => t.Id == new ToolId("nemesis") ? t with { Output = ToolOutput.None } : t)
            .ToList();

        var act = () => CreationEngineGeneratedOutputs.CheckHookups(silenced, Games);

        act.Should().Throw<InvalidOperationException>().WithMessage("*behaviour-nemesis*keeps no output*");
    }

    [Fact]
    public void ADefinitionWhoseToolIsMissingIsReported()
    {
        var withoutPandora = CreationEngineToolCatalogue.All.Where(t => t.Id != new ToolId("pandora")).ToList();

        var act = () => CreationEngineGeneratedOutputs.CheckHookups(withoutPandora, Games);

        act.Should().Throw<InvalidOperationException>().WithMessage("*behaviour-pandora*pandora*not in the catalogue*");
    }

    [Fact]
    public void EveryProblemIsListedInOneMessage()
    {
        var broken = CreationEngineToolCatalogue.All
            .Where(t => t.Id != new ToolId("pandora"))
            .Select(t => t.Id == new ToolId("xedit") ? t with { Output = new ToolOutput.GameFolder("Renamed Output") } : t)
            .ToList();

        var act = () => CreationEngineGeneratedOutputs.CheckHookups(broken, Games);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Renamed Output*not in the catalogue*");
    }

    [Fact]
    public void DuplicateIdsGroupsAndPluginsAreReported()
    {
        var xedit = CreationEngineGeneratedOutputs.All.First();
        var duplicated = new[]
        {
            xedit with { Plugins = [new("Same.esp"), new("same.ESP")] },
            xedit,
        };

        var act = () => CreationEngineGeneratedOutputs.CheckHookups(duplicated, CreationEngineToolCatalogue.All, Games);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Output id \"xedit\"*Group name*Plugin file name \"Same.esp\"*");
    }

    [Fact]
    public void SkyrimVrBuildsTheOutputsInTheirRegisteredOrder()
    {
        var skyrimVr = Games.Single(g => g.GameId == global::SilverModManager.Games.CreationEngine.SkyrimVR.SkyrimVR.GameId);

        var graph = provider.GetRequiredService<GeneratedOutputGraph>();

        graph.Order(skyrimVr).Select(id => id.Value).Should().Equal(
            "xedit", "bodyslide", "outfit-studio", "oc-unleashed-configurator", "behaviour-pandora", "behaviour-nemesis", "terrain-lod", "texgen", "dyndolod");
    }

    [Fact]
    public void PandoraAndNemesisAreAlternativesWithNoOrderBetweenThem()
    {
        var graph = provider.GetRequiredService<GeneratedOutputGraph>();
        var (pandora, nemesis) = (new GeneratedOutputId("behaviour-pandora"), new GeneratedOutputId("behaviour-nemesis"));

        graph.DependsOn(pandora, nemesis).Should().BeFalse();
        graph.DependsOn(nemesis, pandora).Should().BeFalse("registration order puts Pandora first, but the newer run of either must win the shared behaviour files");
    }

    [Fact]
    public void DynDolodBuildsOnTerrainLodThroughTexGenAndOnNoBehaviourTool()
    {
        var graph = provider.GetRequiredService<GeneratedOutputGraph>();
        var dyndolod = new GeneratedOutputId("dyndolod");

        graph.DependsOn(dyndolod, new GeneratedOutputId("terrain-lod")).Should().BeTrue();
        graph.DependsOn(dyndolod, new GeneratedOutputId("behaviour-pandora")).Should().BeFalse();
    }

    [Fact]
    public void TexGenAndDynDolodWaitForTerrainLod()
    {
        Definition("texgen").DependsOn.Should().Equal(new GeneratedOutputId("terrain-lod"));
        Definition("dyndolod").DependsOn.Should().Equal(new GeneratedOutputId("terrain-lod"), new GeneratedOutputId("texgen"));
    }

    [Fact]
    public void DynDolodListsItsMasterBeforeItsPlugins()
    {
        Definition("dyndolod").Plugins.Should().Equal(
            new GeneratedPluginRule("DynDOLOD.esm", IsMaster: true),
            new GeneratedPluginRule("DynDOLOD.esp"),
            new GeneratedPluginRule("Occlusion.esp"));
    }

    [Fact]
    public void CapturesFollowTheToolsOutputKind()
    {
        Definition("terrain-lod").Capture.Should().Be(CaptureMode.Replace);
        Definition("texgen").Capture.Should().Be(CaptureMode.Replace);
        Definition("dyndolod").Capture.Should().Be(CaptureMode.Replace);
        Definition("xedit").Capture.Should().Be(CaptureMode.Merge);
        Definition("behaviour-pandora").Capture.Should().Be(CaptureMode.Merge);
    }

    [Fact]
    public void EveryOutputTakesItsNameGroupAndGamesFromItsTool()
    {
        var tools = provider.GetServices<ToolDefinition>();
        foreach (var definition in provider.GetServices<GeneratedOutputDefinition>())
        {
            var tool = tools.Single(t => t.Id == definition.Tool);
            definition.DisplayName.Should().Be(tool.DisplayName);
            definition.AppliesTo.Should().BeSameAs(tool.AppliesTo);
        }
    }

    [Fact]
    public void TheServiceCollectionResolvesADefinitionForEveryOutputId()
    {
        provider.GetServices<GeneratedOutputDefinition>().Select(d => d.Id.Value).Should().Equal(
            "xedit", "bodyslide", "outfit-studio", "oc-unleashed-configurator", "behaviour-pandora", "behaviour-nemesis", "terrain-lod", "texgen", "dyndolod");
    }
}
