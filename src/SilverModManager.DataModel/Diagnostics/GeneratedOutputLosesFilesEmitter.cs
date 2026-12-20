using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Diagnostics.Emitters;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.Abstractions.Diagnostics.Values;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Extensions;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Tools;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Diagnostics;

/// <summary>
/// Reports the files of an enabled generated output that the game folder gets from another group. The sync tree
/// names the row that is deployed at each path; when it is not the output's own file, the group holding it is the
/// winner. Winners in the Overrides group are reported apart, because the way out differs: their rows are deleted,
/// while a mod can be moved. A pair of output and winner the player ignored stays quiet.
/// </summary>
public sealed class GeneratedOutputLosesFilesEmitter : ASyncTreeEmitter
{
    private const int MaxListedFiles = 10;

    private static readonly DiagnosticId LosesFilesId = new("SilverModManager.DataModel.GeneratedOutputs", number: 1);

    /// <inheritdoc />
    protected override async IAsyncEnumerable<Diagnostic> DiagnoseTree(Loadout.ReadOnly loadout, FrozenDictionary<GamePath, SyncNode> syncTree, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        var db = loadout.Db;
        var overrides = OverridesGroupLookup.Find(loadout);
        var dismissed = DiagnosticDismissals.For(db, loadout.LoadoutId, LosesFilesId);
        var priorities = GeneratedOutputGroups.PriorityByGroup(db, loadout.LoadoutId);
        var outputs = GeneratedOutputGroups.In(db, loadout.LoadoutId);

        foreach (var outputId in outputs.Keys.OrderBy(static id => id.Value.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = LoadoutItemGroup.Load(db, outputId);
            if (!output.IsValid() || !output.AsLoadoutItem().IsEnabled()) continue;

            var lostToOverrides = new List<GamePath>();
            var lostToGroups = new Dictionary<EntityId, List<GamePath>>();
            foreach (var file in output.Children.OfTypeLoadoutItemWithTargetPath().OfTypeLoadoutFile())
            {
                var item = file.AsLoadoutItemWithTargetPath();
                var path = (GamePath)item.TargetPath;
                // A node without a loadout row is an intrinsic file or one with no deployed row to compare with.
                if (!syncTree.TryGetValue(path, out var node) || !node.HaveLoadout || !node.Loadout.HaveEntityId) continue;
                if (node.Loadout.EntityId == item.AsLoadoutItem().Id) continue;
                if (OwningGroup.Of(db, node) is not { } winner) continue;
                if (!CanBeMovedBelow(winner, overrides, outputs, priorities, outputId)) continue;

                if (winner == overrides)
                {
                    lostToOverrides.Add(path);
                    continue;
                }
                if (!lostToGroups.TryGetValue(winner, out var paths)) lostToGroups[winner] = paths = [];
                paths.Add(path);
            }

            var reference = output.ToReference(loadout);
            var outputName = output.AsLoadoutItem().Name;

            var pairs = lostToGroups
                .Select(pair => (Winner: pair.Key, Paths: pair.Value, Subject: SubjectOf(db, pair.Key, outputName, outputId)))
                .Where(pair => !IsDismissed(dismissed, pair.Winner, outputId))
                .OrderByDescending(pair => priorities.GetValueOrDefault(LoadoutItemGroupId.From(pair.Winner)))
                .ThenBy(pair => pair.Subject, StringComparer.Ordinal)
                .ToArray();
            if (pairs.Length > 0)
            {
                var all = pairs.SelectMany(pair => pair.Paths).ToArray();
                var diagnostic = GeneratedOutputDiagnostics.CreateGeneratedOutputLosesFiles(reference, all.Length, WinnerList(db, pairs.Select(pair => (pair.Winner, pair.Paths.Count))), FileList(all));
                yield return diagnostic with
                {
                    Actions =
                    [
                        DiagnosticActions.LoadGroupAfter(outputId.Value, pairs[0].Winner),
                        DiagnosticActions.DismissDiagnosticSubjects(diagnostic.Id, diagnostic.Title, [.. pairs.Select(pair => (pair.Subject, (string?)null))]),
                    ],
                };
            }

            if (lostToOverrides.Count > 0)
            {
                var diagnostic = GeneratedOutputDiagnostics.CreateGeneratedOutputLosesToOverrides(reference, lostToOverrides.Count, FileList(lostToOverrides));
                yield return diagnostic with { Actions = [DiagnosticActions.RemoveLoadoutFiles(lostToOverrides, overrides)] };
            }
        }
    }

    // The fix is to load the output after the winner, so it only fits a winner that ranks above the output. One that
    // ranks below it wins through a pin the player set on that path, and moving the output would change nothing. Two
    // outputs are ordered by the output graph, not by this finding. The Overrides group has no priority row: it wins
    // by being what the player edited, and is reported on its own.
    private static bool CanBeMovedBelow(EntityId winner, EntityId overrides, IReadOnlyDictionary<LoadoutItemGroupId, GeneratedOutputId> outputs, Dictionary<LoadoutItemGroupId, ulong> priorities, LoadoutItemGroupId output)
    {
        if (winner == overrides) return true;

        var winnerGroup = LoadoutItemGroupId.From(winner);
        if (outputs.ContainsKey(winnerGroup)) return false;
        return !priorities.TryGetValue(winnerGroup, out var winnerPriority) || winnerPriority > priorities.GetValueOrDefault(output);
    }

    // The ids come last and are what a dismissal is matched by, so renaming either group keeps it. The Health Check
    // page prints the subject as it is, which is why the names come first.
    private static string SubjectOf(IDb db, EntityId winner, string outputName, LoadoutItemGroupId output)
        => $"{LoadoutItem.Load(db, winner).Name} loads after {outputName} {IdsOf(winner, output)}";

    private static string IdsOf(EntityId winner, LoadoutItemGroupId output)
        => $"({winner.Value}/{output.Value.Value})";

    private static bool IsDismissed(IReadOnlyList<DiagnosticDismissals.Dismissed> dismissed, EntityId winner, LoadoutItemGroupId output)
    {
        var ids = IdsOf(winner, output);
        return dismissed.Any(d => d.Subject.EndsWith(ids, StringComparison.Ordinal));
    }

    private static MarkdownFragment WinnerList(IDb db, IEnumerable<(EntityId Winner, int FileCount)> winners)
    {
        var sb = new StringBuilder();
        foreach (var (winner, count) in winners)
            sb.Append("* ").Append(MarkdownText.Inline(LoadoutItem.Load(db, winner).Name)).Append(": ").Append(count).AppendLine(count == 1 ? " file" : " files");
        return new MarkdownFragment(sb.ToString().TrimEnd());
    }

    private static MarkdownFragment FileList(IReadOnlyCollection<GamePath> paths)
    {
        var sb = new StringBuilder();
        foreach (var path in paths.OrderBy(static p => p.ToString(), StringComparer.Ordinal).Take(MaxListedFiles))
            sb.Append("* ").AppendLine(MarkdownText.Code(path.Path));
        if (paths.Count > MaxListedFiles) sb.Append("* and ").Append(paths.Count - MaxListedFiles).Append(" more");
        return new MarkdownFragment(sb.ToString().TrimEnd());
    }
}
