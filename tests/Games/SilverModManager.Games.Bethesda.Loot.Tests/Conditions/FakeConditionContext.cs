using SilverModManager.Games.Bethesda.Loot.Conditions;
using SilverModManager.Games.Bethesda.Loot.Masterlists;

namespace SilverModManager.Games.Bethesda.Loot.Tests.Conditions;

/// <summary>An <see cref="IConditionContext"/> over temp folders and plain collections, counting the questions asked.</summary>
internal sealed class FakeConditionContext : IConditionContext
{
    public FakeConditionContext(string dataDirectory, LootGame game = LootGame.SkyrimSE)
        : this([dataDirectory], game)
    {
    }

    public FakeConditionContext(IReadOnlyList<string> dataDirectories, LootGame game = LootGame.SkyrimSE)
    {
        DataDirectories = dataDirectories;
        Game = game;
    }

    public LootGame Game { get; }

    public IReadOnlyList<string> DataDirectories { get; }

    public string DataDirectory => DataDirectories[^1];

    public HashSet<string> Active { get; } = [];

    public Dictionary<string, (bool IsMaster, string? Description)> Plugins { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int IsMasterCalls { get; private set; }

    public IReadOnlySet<string> ActivePlugins => Active;

    public bool IsMaster(string pluginFileName)
    {
        IsMasterCalls++;
        return Plugins.TryGetValue(pluginFileName, out var plugin) && plugin.IsMaster;
    }

    public string? PluginDescription(string pluginFileName) =>
        Plugins.TryGetValue(pluginFileName, out var plugin) ? plugin.Description : null;
}
