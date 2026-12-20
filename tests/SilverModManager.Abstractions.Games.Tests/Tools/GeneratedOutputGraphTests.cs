using FluentAssertions;
using NSubstitute;
using SilverModManager.Abstractions.Games.Tools;
using Xunit;

namespace SilverModManager.Abstractions.Games.Tests.Tools;

public class GeneratedOutputGraphTests
{
    private static readonly IGame Game = Substitute.For<IGame>();

    private static GeneratedOutputDefinition Output(
        string id,
        Func<IGame, bool>? appliesTo = null,
        string? tool = null,
        params string[] dependsOn) => new()
    {
        Id = new GeneratedOutputId(id),
        DisplayName = id,
        AppliesTo = appliesTo ?? (_ => true),
        Tool = new ToolId(tool ?? id + "-tool"),
        GroupName = id + " output",
        Capture = CaptureMode.Replace,
        DependsOn = dependsOn.Select(d => new GeneratedOutputId(d)).ToArray(),
    };

    private static string[] Ids(IEnumerable<GeneratedOutputId> ids) => ids.Select(i => i.Value).ToArray();

    [Fact]
    public void DependsOnFollowsDependenciesThroughTheOutputsBetween()
    {
        var graph = new GeneratedOutputGraph([Output("a"), Output("b", dependsOn: "a"), Output("c", dependsOn: "b"), Output("d")]);

        graph.DependsOn(new GeneratedOutputId("c"), new GeneratedOutputId("a")).Should().BeTrue("c builds on b, which builds on a");
        graph.DependsOn(new GeneratedOutputId("a"), new GeneratedOutputId("c")).Should().BeFalse();
    }

    [Fact]
    public void OutputsWithNoPathBetweenThemDoNotDependOnEachOtherWhateverTheirRegistrationOrder()
    {
        var graph = new GeneratedOutputGraph([Output("pandora"), Output("nemesis")]);

        graph.DependsOn(new GeneratedOutputId("nemesis"), new GeneratedOutputId("pandora")).Should().BeFalse();
        graph.DependsOn(new GeneratedOutputId("pandora"), new GeneratedOutputId("nemesis")).Should().BeFalse();
    }

    [Fact]
    public void AnOutputDoesNotDependOnItselfOrOnAnIdNobodyRegistered()
    {
        var graph = new GeneratedOutputGraph([Output("a"), Output("b", dependsOn: "a")]);

        graph.DependsOn(new GeneratedOutputId("b"), new GeneratedOutputId("b")).Should().BeFalse();
        graph.DependsOn(new GeneratedOutputId("unknown"), new GeneratedOutputId("a")).Should().BeFalse();
    }

    [Fact]
    public void DependenciesComeBeforeDependents()
    {
        var graph = new GeneratedOutputGraph([
            Output("c", dependsOn: "b"),
            Output("b", dependsOn: "a"),
            Output("a"),
        ]);

        Ids(graph.Order(Game)).Should().Equal("a", "b", "c");
        graph.For(Game).Select(d => d.Id.Value).Should().Equal("a", "b", "c");
    }

    [Fact]
    public void IndependentOutputsKeepRegistrationOrder()
    {
        var graph = new GeneratedOutputGraph([Output("z"), Output("m"), Output("a")]);

        Ids(graph.Order(Game)).Should().Equal("z", "m", "a");
    }

    [Fact]
    public void RegistrationOrderBreaksTiesAmongReadyOutputs()
    {
        var graph = new GeneratedOutputGraph([
            Output("late", dependsOn: "base"),
            Output("other"),
            Output("base"),
        ]);

        Ids(graph.Order(Game)).Should().Equal("other", "base", "late");
    }

    [Fact]
    public void OnlyDefinitionsThatApplyToTheGameAreReturned()
    {
        var graph = new GeneratedOutputGraph([
            Output("yes"),
            Output("no", appliesTo: _ => false),
        ]);

        Ids(graph.Order(Game)).Should().Equal("yes");
        graph.For(Game).Should().ContainSingle().Which.Id.Value.Should().Be("yes");
    }

    [Fact]
    public void ForToolFindsTheDefinitionForTheGame()
    {
        var graph = new GeneratedOutputGraph([
            Output("a", tool: "xedit"),
            Output("b", tool: "dyndolod"),
        ]);

        graph.ForTool(Game, new ToolId("dyndolod"))!.Id.Value.Should().Be("b");
    }

    [Fact]
    public void ForToolReturnsNullForAnUnknownToolOrOneThatDoesNotApply()
    {
        var graph = new GeneratedOutputGraph([
            Output("a", tool: "xedit"),
            Output("b", appliesTo: _ => false, tool: "hidden"),
        ]);

        graph.ForTool(Game, new ToolId("nope")).Should().BeNull();
        graph.ForTool(Game, new ToolId("hidden")).Should().BeNull();
    }

    [Fact]
    public void ACycleThrowsAndNamesBothIds()
    {
        var act = () => new GeneratedOutputGraph([
            Output("first", dependsOn: "second"),
            Output("second", dependsOn: "first"),
        ]);

        act.Should().Throw<InvalidOperationException>().Where(e => e.Message.Contains("first") && e.Message.Contains("second"));
    }

    [Fact]
    public void ADuplicateIdThrows()
    {
        var act = () => new GeneratedOutputGraph([Output("dup"), Output("dup")]);

        act.Should().Throw<InvalidOperationException>().Where(e => e.Message.Contains("dup"));
    }

    [Fact]
    public void ADependencyOnAMissingIdThrows()
    {
        var act = () => new GeneratedOutputGraph([Output("a", dependsOn: "ghost")]);

        act.Should().Throw<InvalidOperationException>().Where(e => e.Message.Contains("ghost") && e.Message.Contains("a"));
    }

    [Fact]
    public void ADependencyOnAnOutputThatDoesNotApplyIsIgnored()
    {
        var graph = new GeneratedOutputGraph([
            Output("base", appliesTo: _ => false),
            Output("dependent", dependsOn: "base"),
        ]);

        Ids(graph.Order(Game)).Should().Equal("dependent");
    }

    [Fact]
    public void DefinitionDefaultsToNoDependenciesAndNoPlugins()
    {
        var definition = Output("a") with { DependsOn = [] };

        definition.Plugins.Should().BeEmpty();
        new GeneratedPluginRule("A.esp").IsMaster.Should().BeFalse();
    }
}
