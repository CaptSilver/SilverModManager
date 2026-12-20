using System.Collections.Immutable;
using JetBrains.Annotations;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Diagnostics;

/// <summary>
/// Moves a group to load directly after another one, so the files it shares with it win. A restore point comes
/// first, so the loadout's revisions can undo the move. The move is refused, with the reason in plain words and
/// nothing written, when the group already loads after the other (moving it down would drag it past every group
/// between them) or a stored rule forbids it.
/// </summary>
[UsedImplicitly]
public sealed class LoadGroupAfterActionHandler(IConnection connection, ILoadoutManager loadouts, IDiagnosticManager diagnosticManager) : IDiagnosticActionHandler
{
    /// <inheritdoc />
    public string ActionId => DiagnosticActions.LoadGroupAfterId;

    /// <inheritdoc />
    public bool RunsUnattended => true;

    /// <inheritdoc />
    public async Task ExecuteAsync(LoadoutId loadoutId, ImmutableArray<string> arguments)
    {
        var (group, other) = DiagnosticActions.ParseLoadGroupAfter(arguments);
        var (groupRow, otherRow) = (RowOf(loadoutId, group), RowOf(loadoutId, other));

        // Moving a group that already ranks higher would put it directly above the other one, which is a move down.
        if (groupRow.Priority.Value > otherRow.Priority.Value)
            throw new GroupMoveRefusedException($"{NameOf(group)} already loads after {NameOf(other)}, so moving it would not change which of them wins a file. A file that still comes from {NameOf(other)} was pinned to it in File Conflicts.");

        // Winning means ranking higher, so the group goes directly above the other one.
        var winnerIds = new[] { groupRow.LoadoutItemGroupPriorityId };
        var loserId = otherRow.LoadoutItemGroupPriorityId;
        var check = loadouts.CheckFileConflictMove(winnerIds, loserId);
        if (check.IsRuleViolation) throw RefusedByRule(check);

        await LoadoutSnapshot.WriteRestorePoint(connection, loadoutId);

        var result = await loadouts.ResolveFileConflicts(winnerIds, loserId);
        if (result.IsRuleViolation) throw RefusedByRule(result);

        await diagnosticManager.RefreshAsync(loadoutId);
    }

    private static GroupMoveRefusedException RefusedByRule(ConflictMoveResult result)
        => new($"That move would break the rule '{GroupRuleText.WinsOver(result.Rule)}'. Change or remove the rule in File Conflicts first.");

    private string NameOf(LoadoutItemGroupId group)
    {
        var item = LoadoutItem.Load(connection.Db, group.Value);
        return item.IsValid() ? item.Name : "A group the finding names";
    }

    private LoadoutItemGroupPriority.ReadOnly RowOf(LoadoutId loadoutId, LoadoutItemGroupId group)
    {
        foreach (var row in LoadoutItemGroupPriority.FindByLoadout(connection.Db, loadoutId))
        {
            if (row.Target.IsValid() && row.TargetId == group) return row;
        }

        throw new GroupMoveRefusedException($"{NameOf(group)} is no longer in this loadout's load order, so it cannot be moved. Run the Health Check again.");
    }
}
