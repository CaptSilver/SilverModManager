using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;

namespace SilverModManager.DataModel.Sorting;

/// <summary>
/// Answers whether the rules force one group to sit above another, directly or through a chain of other groups.
/// Pure, built once from the rules a transaction resolves.
/// </summary>
public sealed class RuleReach
{
    // Each group maps to the groups a rule makes sit directly above it.
    private readonly Dictionary<LoadoutItemGroupId, List<LoadoutItemGroupId>> _above = [];

    /// <param name="rules">Rules between groups of the order; a rule on a collection is expanded to its mods first.</param>
    public RuleReach(IEnumerable<GroupRule> rules)
    {
        foreach (var rule in rules)
        {
            var (lower, higher) = rule.Kind == GroupRuleKind.After ? (rule.Other, rule.Source) : (rule.Source, rule.Other);
            if (!_above.TryGetValue(lower, out var list)) _above[lower] = list = [];
            list.Add(higher);
        }
    }

    /// <summary>Whether the rules make <paramref name="group"/> sit above <paramref name="other"/>.</summary>
    public bool MustSitAbove(LoadoutItemGroupId group, LoadoutItemGroupId other)
    {
        if (group == other || !_above.ContainsKey(other)) return false;

        var seen = new HashSet<LoadoutItemGroupId> { other };
        var queue = new Queue<LoadoutItemGroupId>([other]);
        while (queue.TryDequeue(out var at))
        {
            if (!_above.TryGetValue(at, out var higher)) continue;
            foreach (var next in higher)
            {
                if (next == group) return true;
                if (seen.Add(next)) queue.Enqueue(next);
            }
        }

        return false;
    }
}
