namespace SilverModManager.Abstractions.Games.Tools;

/// <summary>
/// A plugin file an output produces. A master is placed like any other master and is not an insertion point for
/// the output's position in the load order.
/// </summary>
public sealed record GeneratedPluginRule(string FileName, bool IsMaster = false);
