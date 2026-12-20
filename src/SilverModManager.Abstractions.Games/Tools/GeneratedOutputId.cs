namespace SilverModManager.Abstractions.Games.Tools;

/// <summary>Names a generated output (<c>dyndolod</c>, <c>bashed-patch</c>). Stable across runs, so it is what stamps and dependencies refer to.</summary>
public readonly record struct GeneratedOutputId(string Value)
{
    public override string ToString() => Value;
}
