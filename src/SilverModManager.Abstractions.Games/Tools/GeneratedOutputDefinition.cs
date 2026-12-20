using SilverModManager.Sdk.Games;

namespace SilverModManager.Abstractions.Games.Tools;

/// <summary>
/// One generated output as data: which tool produces it, the group its files land in, what it must be built after,
/// and the plugins it contributes.
/// </summary>
public record GeneratedOutputDefinition
{
    public required GeneratedOutputId Id { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Whether the output exists for a game. A predicate for the same reason as <see cref="ToolDefinition.AppliesTo"/>.</summary>
    public required Func<IGame, bool> AppliesTo { get; init; }

    /// <summary>The catalogue tool that produces this output.</summary>
    public required ToolId Tool { get; init; }

    /// <summary>Name of the loadout group the output's files are captured into.</summary>
    public required string GroupName { get; init; }

    public required CaptureMode Capture { get; init; }

    /// <summary>Outputs that must be built before this one. Dependencies on outputs that do not apply to the game are ignored.</summary>
    public IReadOnlyList<GeneratedOutputId> DependsOn { get; init; } = [];

    /// <summary>The plugins the output contributes, in load order.</summary>
    public IReadOnlyList<GeneratedPluginRule> Plugins { get; init; } = [];
}
