using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Sdk.Games;

namespace SilverModManager.Games.CreationEngine.Tools;

/// <summary>
/// The Creation Engine tools whose output the loadout keeps, as generated outputs. Name, game filter and group name
/// come from the tool's own catalogue row, so a rename there cannot leave the two disagreeing;
/// <see cref="CheckHookups(IEnumerable{ToolDefinition}, IEnumerable{IGame})"/> catches whatever else drifts.
/// </summary>
public static class CreationEngineGeneratedOutputs
{
    // xLODGen produces terrain LOD; the output id names what it makes, the tool id names the program.
    private static readonly ToolId TerrainLodTool = new("xlodgen");

    private static readonly GeneratedOutputId TerrainLod = new("terrain-lod");
    private static readonly GeneratedOutputId TexGen = new("texgen");

    public static IReadOnlyList<GeneratedOutputDefinition> All { get; } = Build();

    public static IServiceCollection AddCreationEngineGeneratedOutputs(this IServiceCollection services)
    {
        foreach (var definition in All) services.AddGeneratedOutput(definition);
        return services;
    }

    /// <summary>
    /// Fails with every disagreement between the registered outputs and <paramref name="tools"/> in one message,
    /// so a catalogue edit that forgets its output shows the whole list at once.
    /// </summary>
    public static void CheckHookups(IEnumerable<ToolDefinition> tools, IEnumerable<IGame> games)
        => CheckHookups(All, tools, games);

    public static void CheckHookups(IReadOnlyList<GeneratedOutputDefinition> definitions, IEnumerable<ToolDefinition> tools, IEnumerable<IGame> games)
    {
        var toolList = tools.ToList();
        var problems = new List<string>();

        problems.AddRange(Duplicates(definitions.Select(d => d.Id.Value), "Output id"));
        problems.AddRange(Duplicates(definitions.Select(d => d.GroupName), "Group name"));
        problems.AddRange(Duplicates(definitions.SelectMany(d => d.Plugins).Select(p => p.FileName), "Plugin file name"));

        foreach (var definition in definitions)
        {
            var tool = toolList.FirstOrDefault(t => t.Id == definition.Tool);
            if (tool is null)
            {
                problems.Add($"Output {definition.Id} names tool {definition.Tool}, which is not in the catalogue");
                continue;
            }

            (string? toolGroup, CaptureMode? expectedCapture) = tool.Output switch
            {
                ToolOutput.DeclaredFolder declared => ((string?)declared.GroupName, (CaptureMode?)CaptureMode.Replace),
                ToolOutput.GameFolder gameFolder => (gameFolder.GroupName, CaptureMode.Merge),
                _ => (null, null),
            };

            if (expectedCapture is null)
            {
                problems.Add($"Output {definition.Id} names tool {definition.Tool}, which keeps no output");
                continue;
            }

            if (toolGroup != definition.GroupName)
                problems.Add($"Output {definition.Id} uses group \"{definition.GroupName}\" but tool {definition.Tool} writes to \"{toolGroup}\"");
            if (definition.Capture != expectedCapture)
                problems.Add($"Output {definition.Id} captures with {definition.Capture} but tool {definition.Tool} needs {expectedCapture}");
        }

        var covered = definitions.Select(d => d.Tool).ToHashSet();
        foreach (var tool in toolList.Where(t => t.Id is { } id && t.Output != ToolOutput.None && !covered.Contains(id)))
            problems.Add($"Tool {tool.Id} keeps output but has no generated output definition");

        try
        {
            var graph = new GeneratedOutputGraph(definitions);
            foreach (var game in games)
            {
                try { graph.For(game); }
                catch (InvalidOperationException e) { problems.Add($"The output graph does not resolve for {game.GameId}: {e.Message}"); }
            }
        }
        catch (InvalidOperationException e)
        {
            problems.Add($"The output graph is invalid: {e.Message}");
        }

        if (problems.Count > 0)
            throw new InvalidOperationException("Generated outputs and the tool catalogue disagree:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => "  - " + p)));
    }

    private static IEnumerable<string> Duplicates(IEnumerable<string> values, string what)
        => values.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => $"{what} \"{g.Key}\" is used more than once");

    private static IReadOnlyList<GeneratedOutputDefinition> Build() =>
    [
        ForTool("xedit", "xedit"),
        ForTool("bodyslide", "bodyslide"),
        ForTool("outfit-studio", "outfit-studio"),
        ForTool("oc-unleashed-configurator", "oc-unleashed-configurator"),
        ForTool("behaviour-pandora", "pandora"),
        ForTool("behaviour-nemesis", "nemesis"),
        ForTool(TerrainLod.Value, TerrainLodTool.Value),
        ForTool(TexGen.Value, "texgen") with { DependsOn = [TerrainLod] },
        ForTool("dyndolod", "dyndolod") with
        {
            DependsOn = [TerrainLod, TexGen],
            Plugins = [new("DynDOLOD.esm", IsMaster: true), new("DynDOLOD.esp"), new("Occlusion.esp")],
        },
    ];

    private static GeneratedOutputDefinition ForTool(string outputId, string toolId)
    {
        var id = new ToolId(toolId);
        var tool = CreationEngineToolCatalogue.All.Single(t => t.Id == id);
        var (group, capture) = tool.Output switch
        {
            ToolOutput.DeclaredFolder declared => (declared.GroupName, CaptureMode.Replace),
            ToolOutput.GameFolder gameFolder => (gameFolder.GroupName, CaptureMode.Merge),
            _ => throw new InvalidOperationException($"Tool {toolId} keeps no output, so it cannot back generated output {outputId}"),
        };

        return new GeneratedOutputDefinition
        {
            Id = new GeneratedOutputId(outputId),
            DisplayName = tool.DisplayName,
            AppliesTo = tool.AppliesTo,
            Tool = id,
            GroupName = group,
            Capture = capture,
        };
    }
}
