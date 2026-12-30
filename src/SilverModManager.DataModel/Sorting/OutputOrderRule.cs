using System.Collections.Immutable;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;

namespace SilverModManager.DataModel.Sorting;

/// <summary>Where a generated output group sits in the dependency order of its game's outputs.</summary>
/// <param name="Id">The output the new group holds.</param>
/// <param name="GraphOrder">The game's outputs in dependency order, earliest first.</param>
/// <param name="DependsOn">Whether the first output builds on the second, directly or through others. Outputs with no such path between them are independent, and the graph order says nothing about which should win; null counts every earlier one in <paramref name="GraphOrder"/> as a dependency.</param>
public sealed record OutputPlacement(GeneratedOutputId Id, IReadOnlyList<GeneratedOutputId> GraphOrder, Func<GeneratedOutputId, GeneratedOutputId, bool>? DependsOn = null);

/// <summary>The order after the rule ran, lowest priority first, and the groups it moved below an output.</summary>
public readonly record struct OutputOrder(
    ImmutableArray<LoadoutItemGroupId> Order,
    ImmutableArray<(LoadoutItemGroupId Group, LoadoutItemGroupId Output)> Lowered);

/// <summary>
/// Keeps generated output groups from being outranked by groups that did not outrank them before. A tool's output
/// only wins its files while it stays above what was installed before the tool ran, so a group that is new to the
/// order, or one a caller lists above an output, goes directly below that output instead. A stored rule outranks
/// that: lowering a group past one the rules make it sit above would break the rule, and the next resolve would put
/// the group back where the rule says.
/// </summary>
public static class OutputOrderRule
{
    /// <param name="ascending">The order the transaction resolved, lowest priority first.</param>
    /// <param name="placed">The groups the transaction gives a place. Every other group keeps its place relative to the other unplaced ones.</param>
    /// <param name="basisAscending">The order before the transaction. A group missing from it had no priority row.</param>
    /// <param name="outputs">Every marked group of <paramref name="ascending"/>, including one being created.</param>
    /// <param name="graphOrder">The game's outputs in dependency order, earliest first.</param>
    /// <param name="mustOutrank">Whether the rules make the first group sit above the second. A group is not lowered past one it must outrank. Null means no rules.</param>
    /// <param name="dependsOn">Whether the first output builds on the second; see <see cref="OutputPlacement"/>. Null counts every earlier output in <paramref name="graphOrder"/> as a dependency.</param>
    public static OutputOrder Apply(
        IReadOnlyList<LoadoutItemGroupId> ascending,
        IReadOnlySet<LoadoutItemGroupId> placed,
        IReadOnlyList<LoadoutItemGroupId> basisAscending,
        IReadOnlyDictionary<LoadoutItemGroupId, GeneratedOutputId> outputs,
        IReadOnlyList<GeneratedOutputId> graphOrder,
        Func<LoadoutItemGroupId, LoadoutItemGroupId, bool>? mustOutrank = null,
        Func<GeneratedOutputId, GeneratedOutputId, bool>? dependsOn = null)
    {
        if (!ascending.Any(outputs.ContainsKey)) return new OutputOrder([..ascending], []);

        var basisIndex = new Dictionary<LoadoutItemGroupId, int>();
        for (var i = 0; i < basisAscending.Count; i++) basisIndex.TryAdd(basisAscending[i], i);

        var order = ascending.ToList();
        PlaceNewOutputs(order, placed, basisIndex, outputs, graphOrder, dependsOn);
        var lowered = LowerPlainGroups(order, placed, basisIndex, outputs, mustOutrank);
        return new OutputOrder([..order], [..lowered]);
    }

    private static void PlaceNewOutputs(
        List<LoadoutItemGroupId> order,
        IReadOnlySet<LoadoutItemGroupId> placed,
        Dictionary<LoadoutItemGroupId, int> basisIndex,
        IReadOnlyDictionary<LoadoutItemGroupId, GeneratedOutputId> outputs,
        IReadOnlyList<GeneratedOutputId> graphOrder,
        Func<GeneratedOutputId, GeneratedOutputId, bool>? dependsOn)
    {
        var graphIndex = new Dictionary<GeneratedOutputId, int>();
        for (var i = 0; i < graphOrder.Count; i++) graphIndex.TryAdd(graphOrder[i], i);
        int GraphIndex(LoadoutItemGroupId group) => graphIndex.GetValueOrDefault(outputs[group], int.MaxValue);
        bool Builds(GeneratedOutputId later, GeneratedOutputId earlier) => dependsOn is null || dependsOn(later, earlier);

        // Graph order first, unknown ids last in the order they came, so two new outputs keep graph order between themselves.
        var created = order
            .Where(g => outputs.ContainsKey(g) && placed.Contains(g) && !basisIndex.ContainsKey(g))
            .OrderBy(GraphIndex)
            .ToList();
        var createdSet = created.ToHashSet();
        order.RemoveAll(createdSet.Contains);

        var reinserted = new HashSet<LoadoutItemGroupId>();
        foreach (var output in created)
        {
            var mine = GraphIndex(output);
            LoadoutItemGroupId? follower = null, predecessor = null;
            if (mine != int.MaxValue)
            {
                foreach (var other in order.Where(outputs.ContainsKey))
                {
                    var theirs = GraphIndex(other);
                    if (theirs == int.MaxValue) continue;

                    // Only an output that builds on this one, or one this builds on, has an order to keep. Any other
                    // is independent, and the newest run of two tools that write the same files should win.
                    if (theirs > mine && Builds(outputs[other], outputs[output]) && (follower is null || theirs < GraphIndex(follower.Value))) follower = other;
                    if (theirs < mine && Builds(outputs[output], outputs[other]) && (predecessor is null || theirs > GraphIndex(predecessor.Value))) predecessor = other;
                }
            }

            if (follower is { } below) order.Insert(order.IndexOf(below), output);
            else if (predecessor is { } above) order.Insert(order.IndexOf(above) + 1, output);
            else
            {
                var top = order.FindLastIndex(g => !placed.Contains(g) || reinserted.Contains(g));
                order.Insert(top + 1, output);
            }
            reinserted.Add(output);
        }
    }

    private static List<(LoadoutItemGroupId Group, LoadoutItemGroupId Output)> LowerPlainGroups(
        List<LoadoutItemGroupId> order,
        IReadOnlySet<LoadoutItemGroupId> placed,
        Dictionary<LoadoutItemGroupId, int> basisIndex,
        IReadOnlyDictionary<LoadoutItemGroupId, GeneratedOutputId> outputs,
        Func<LoadoutItemGroupId, LoadoutItemGroupId, bool>? mustOutrank)
    {
        // The lowest marked group a plain group may not sit above, by the order as it stands before any move.
        var moves = new List<(LoadoutItemGroupId Group, LoadoutItemGroupId Output)>();
        var moveTargetIndex = new Dictionary<LoadoutItemGroupId, int>();
        for (var i = 0; i < order.Count; i++)
        {
            var group = order[i];
            if (!placed.Contains(group) || outputs.ContainsKey(group)) continue;

            for (var j = 0; j < i; j++)
            {
                var output = order[j];
                if (!outputs.ContainsKey(output)) continue;
                var outranked = basisIndex.TryGetValue(group, out var g) && basisIndex.TryGetValue(output, out var o) && g > o;
                if (outranked || BlockedByRule(order, j, i, moveTargetIndex, mustOutrank)) continue;
                moves.Add((group, output));
                moveTargetIndex[group] = j;
                break;
            }
        }

        order.RemoveAll(moves.Select(m => m.Group).ToHashSet().Contains);
        foreach (var (group, output) in moves) order.Insert(order.IndexOf(output), group);
        return moves;
    }

    // Lowering the group to just below the output at outputIndex passes every group from outputIndex up to the
    // group's own place. A rule that makes it sit above one of them (the output itself, or a group above the output)
    // would be broken, unless that group is also scheduled to move below an output at or below outputIndex and so
    // ends up strictly below the group after insertion.
    private static bool BlockedByRule(
        List<LoadoutItemGroupId> order,
        int outputIndex,
        int groupIndex,
        Dictionary<LoadoutItemGroupId, int> moveTargetIndex,
        Func<LoadoutItemGroupId, LoadoutItemGroupId, bool>? mustOutrank)
    {
        if (mustOutrank is null) return false;

        var group = order[groupIndex];
        for (var k = outputIndex; k < groupIndex; k++)
        {
            var passed = order[k];
            if (moveTargetIndex.TryGetValue(passed, out var targetIdx) && targetIdx <= outputIndex) continue;
            if (mustOutrank(group, passed)) return true;
        }

        return false;
    }
}
