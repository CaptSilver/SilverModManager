using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.DataModel;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;

namespace SilverModManager.Platform.Proton.Tools;

/// <summary>Builds <see cref="ModdingTool"/>s with the services they run on.</summary>
public sealed class ModdingToolFactory(IToolRunner toolRunner, IProcessRunner processRunner, ToolArgumentResolver resolver, IPrefixResolver prefixResolver, ToolOutputCapture outputCapture, ToolPrefixSetup prefixSetup, GeneratedOutputGraph outputs)
{
    /// <summary>
    /// A tool for <paramref name="definition"/> on <paramref name="game"/>. It carries the id of the generated output
    /// the catalogue has for the definition on that game, if any; a program added by hand has none.
    /// </summary>
    public ModdingTool Create(ToolDefinition definition, InstalledTool installed, IGame game)
    {
        var output = definition.Id is { } id ? outputs.ForTool(game, id) : null;
        return new(definition, installed, game.GameId, toolRunner, processRunner, resolver, prefixResolver, outputCapture, prefixSetup, output?.Id);
    }
}
