using SilverModManager.Abstractions.Games.Tools;

namespace SilverModManager.DataModel;

/// <summary>
/// The group a tool's output goes to: the name to create it under, and the id that finds it again after the user
/// renamed it. A target without an id is found by name alone.
/// </summary>
public sealed record ToolOutputGroup(string Name, GeneratedOutputId? OutputId);
