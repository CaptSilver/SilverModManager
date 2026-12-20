namespace SilverModManager.Abstractions.Games.Tools;

/// <summary>
/// Every registered generated output and the one order they build in: dependencies first, registration order
/// breaking ties. A bad graph (duplicate id, unknown dependency, cycle) is a programming error in the
/// registrations, so it fails at construction rather than per game.
/// </summary>
public sealed class GeneratedOutputGraph
{
    private readonly List<GeneratedOutputDefinition> _definitions;

    public GeneratedOutputGraph(IEnumerable<GeneratedOutputDefinition> definitions)
    {
        _definitions = definitions.ToList();
        Validate();
    }

    /// <summary>The definitions that apply to <paramref name="game"/>, in graph order.</summary>
    public IReadOnlyList<GeneratedOutputDefinition> For(IGame game)
    {
        var applicable = _definitions.Where(d => d.AppliesTo(game)).ToList();
        var applicableIds = applicable.Select(d => d.Id).ToHashSet();
        var placed = new HashSet<GeneratedOutputId>();
        var ordered = new List<GeneratedOutputDefinition>(applicable.Count);

        // Repeatedly take the first definition (in registration order) whose applicable dependencies are all placed.
        // Validate has already ruled out cycles, so every pass places one.
        while (ordered.Count < applicable.Count)
        {
            var next = applicable.First(d => !placed.Contains(d.Id)
                && d.DependsOn.All(dep => !applicableIds.Contains(dep) || placed.Contains(dep)));
            placed.Add(next.Id);
            ordered.Add(next);
        }

        return ordered;
    }

    public IReadOnlyList<GeneratedOutputId> Order(IGame game) => For(game).Select(d => d.Id).ToList();

    /// <summary>
    /// Whether <paramref name="output"/> builds on <paramref name="other"/>, directly or through the outputs between
    /// them. Two outputs with no such path either way, such as two tools that write the same behaviour files, have no
    /// order the graph can state.
    /// </summary>
    public bool DependsOn(GeneratedOutputId output, GeneratedOutputId other)
    {
        var byId = _definitions.ToDictionary(d => d.Id);
        var seen = new HashSet<GeneratedOutputId>();
        var pending = new Stack<GeneratedOutputId>([output]);
        while (pending.TryPop(out var at))
        {
            if (!byId.TryGetValue(at, out var definition)) continue;
            foreach (var dependency in definition.DependsOn)
            {
                if (dependency == other) return true;
                if (seen.Add(dependency)) pending.Push(dependency);
            }
        }

        return false;
    }

    /// <summary>The output <paramref name="tool"/> produces for <paramref name="game"/>, or null when it produces none.</summary>
    public GeneratedOutputDefinition? ForTool(IGame game, ToolId tool)
        => _definitions.FirstOrDefault(d => d.Tool == tool && d.AppliesTo(game));

    private void Validate()
    {
        var duplicates = _definitions.GroupBy(d => d.Id).Where(g => g.Count() > 1).Select(g => g.Key.Value).ToList();
        if (duplicates.Count > 0)
            throw new InvalidOperationException($"Generated output ids registered more than once: {string.Join(", ", duplicates)}");

        var known = _definitions.Select(d => d.Id).ToHashSet();
        var missing = _definitions
            .SelectMany(d => d.DependsOn.Where(dep => !known.Contains(dep)).Select(dep => $"{d.Id} depends on {dep}"))
            .ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"Generated outputs depend on ids that are not registered: {string.Join("; ", missing)}");

        // Whatever cannot be placed once every satisfiable definition has been is on or behind a cycle.
        var placed = new HashSet<GeneratedOutputId>();
        bool progressed;
        do
        {
            progressed = false;
            foreach (var d in _definitions)
            {
                if (placed.Contains(d.Id) || !d.DependsOn.All(placed.Contains)) continue;
                placed.Add(d.Id);
                progressed = true;
            }
        } while (progressed);

        var stuck = _definitions.Where(d => !placed.Contains(d.Id)).Select(d => d.Id.Value).ToList();
        if (stuck.Count > 0)
            throw new InvalidOperationException($"Generated outputs form a dependency cycle: {string.Join(", ", stuck)}");
    }
}
