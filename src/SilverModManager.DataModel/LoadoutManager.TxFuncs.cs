using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DynamicData.Kernel;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Sorting;
using SilverModManager.DataModel.Tools;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel;

internal partial class LoadoutManager
{
    private class ResolveFileConflictsTxFunc : ITxFunction
    {
        private readonly LoadoutId _loadoutId;
        private readonly LoadoutItemGroupPriorityId[] _winnerIds;
        private readonly Optional<LoadoutItemGroupPriorityId> _loserId;

        public ResolveFileConflictsTxFunc(LoadoutId loadoutId, LoadoutItemGroupPriorityId[] winnerIds, Optional<LoadoutItemGroupPriorityId> loserId)
        {
            _loadoutId = loadoutId;
            _winnerIds = winnerIds;
            _loserId = loserId;
        }

        public bool Equals(ITxFunction? obj) => obj is ResolveFileConflictsTxFunc other && other._loadoutId == _loadoutId;
        public override int GetHashCode() => _loadoutId.GetHashCode();

        public void Apply(ITransaction tx, IDb basis)
        {
            var priorities = LoadoutItemGroupPriority
                .FindByLoadout(basis, _loadoutId)
                .OrderBy(static model => model.Priority)
                .ToList();

            // recalculate new priorities
            var start = 0UL;
            foreach (var model in Reorder(priorities, _winnerIds, _loserId))
            {
                var newPriority = ConflictPriority.From(++start);
                tx.Add(model.Id, LoadoutItemGroupPriority.Priority, newPriority);
            }
        }

        /// <summary>
        /// The order the rows end up in when <paramref name="winnerIds"/> move directly above <paramref name="loserId"/>
        /// (to the bottom when there is none), keeping their relative order. Pure, so a caller can check the result
        /// against the loadout's rules before anything is written.
        /// </summary>
        /// <param name="ascending">The loadout's rows, lowest priority first.</param>
        public static List<LoadoutItemGroupPriority.ReadOnly> Reorder(
            IReadOnlyList<LoadoutItemGroupPriority.ReadOnly> ascending,
            LoadoutItemGroupPriorityId[] winnerIds,
            Optional<LoadoutItemGroupPriorityId> loserId)
        {
            var priorities = ascending.ToList();

            var items = priorities
                .Where(x => winnerIds.Contains(x.LoadoutItemGroupPriorityId))
                .ToArray();

            var loserIndex = loserId.Convert(id => priorities.FindIndex(other => other.Id == id.Value));

            // remove items
            foreach (var item in items)
            {
                var index = priorities.FindIndex(other => other.Id == item.Id);
                Debug.Assert(index != -1, "should be an existing model");
                priorities.RemoveAt(index);

                if (loserIndex.HasValue && loserIndex.Value >= index) loserIndex = loserIndex.Value - 1;
            }

            // insert items
            var insertIndex = loserIndex.HasValue ? loserIndex.Value + 1 : 0;

            Debug.Assert(insertIndex >= 0 || insertIndex < priorities.Count);
            priorities.InsertRange(index: insertIndex, items);
            return priorities;
        }
    }

    private readonly record struct PriorityClaim(Type Writer, bool Renumbered);

    private static readonly ConditionalWeakTable<ITransaction, Dictionary<LoadoutId, PriorityClaim>> PriorityWriters = new();

    /// <summary>
    /// Records which kind of function writes a loadout's priority rows in this transaction. Every function of a
    /// transaction gets the same <paramref name="tx"/>, so a second kind for the same loadout is found here: both
    /// would compute a position from the database as it was before the transaction and write a row for the same
    /// group, and a duplicate row would only show up later as a wrong winner.
    /// </summary>
    /// <remarks>
    /// Two <see cref="AddPriorityTxFunc"/>s are no safer when either renumbers the loadout: each would compute its
    /// order from the same basis, so the second's numbers would collide with the first's. A group that only takes the
    /// top slot writes one row above the basis's highest, which two of them can share without losing a row.
    /// </remarks>
    /// <param name="renumbers">Whether the function rewrites the numbers of rows other than its own.</param>
    private static void ClaimPriorityRows(ITransaction tx, LoadoutId loadoutId, Type writer, bool renumbers = false)
    {
        var claims = PriorityWriters.GetOrCreateValue(tx);
        lock (claims)
        {
            claims.TryGetValue(loadoutId, out var existing);
            if (existing.Writer is not null && existing.Writer != writer)
            {
                throw new InvalidOperationException(
                    $"{existing.Writer.Name} and {writer.Name} both write the priority rows of loadout {loadoutId.Value} in one transaction; " +
                    "a transaction that touches a loadout's rules or removes groups must let ApplyGroupRulesTxFunc add its new groups too.");
            }

            if (existing.Writer is not null && writer == typeof(AddPriorityTxFunc) && (renumbers || existing.Renumbered))
            {
                throw new InvalidOperationException(
                    $"Two groups added to loadout {loadoutId.Value} in one transaction would both renumber its priority rows; " +
                    "add one top-level empty group per transaction, or let ApplyGroupRulesTxFunc place them together.");
            }

            claims[loadoutId] = new PriorityClaim(writer, renumbers || existing.Renumbered);
        }
    }

    /// <summary>A loadout's priority rows as they stand before a transaction.</summary>
    /// <param name="Ascending">The groups that have a live row, lowest priority first.</param>
    /// <param name="ByGroup">The row of each group in <paramref name="Ascending"/>.</param>
    /// <param name="Stale">Rows whose group is gone. They are not part of the order and have to be deleted when the order is rewritten.</param>
    internal sealed record LiveRows(
        List<LoadoutItemGroupId> Ascending,
        Dictionary<LoadoutItemGroupId, LoadoutItemGroupPriority.ReadOnly> ByGroup,
        List<LoadoutItemGroupPriority.ReadOnly> Stale);

    private static LiveRows ReadLiveRows(IDb basis, LoadoutId loadoutId, IReadOnlySet<LoadoutItemGroupId> removed)
    {
        var byGroup = new Dictionary<LoadoutItemGroupId, LoadoutItemGroupPriority.ReadOnly>();
        var stale = new List<LoadoutItemGroupPriority.ReadOnly>();
        foreach (var row in LoadoutItemGroupPriority.FindByLoadout(basis, loadoutId).OrderBy(static model => model.Priority))
        {
            if (removed.Contains(row.TargetId)) continue;

            if (!row.Target.IsValid())
            {
                stale.Add(row);
                continue;
            }

            byGroup[row.TargetId] = row;
        }

        return new LiveRows([..byGroup.Keys.OrderBy(group => byGroup[group].Priority)], byGroup, stale);
    }

    /// <summary>
    /// Numbers <paramref name="order"/> from 1 and writes only the rows whose number changed. A group without a row
    /// gets one.
    /// </summary>
    private static void NumberOrder(
        ITransaction tx,
        LoadoutId loadoutId,
        IEnumerable<LoadoutItemGroupId> order,
        IReadOnlyDictionary<LoadoutItemGroupId, LoadoutItemGroupPriority.ReadOnly> rowOfGroup)
    {
        var next = 0UL;
        foreach (var group in order)
        {
            var priority = ConflictPriority.From(++next);
            if (rowOfGroup.TryGetValue(group, out var row))
            {
                if (row.Priority != priority) tx.Add(row.Id, LoadoutItemGroupPriority.Priority, priority);
                continue;
            }

            var id = tx.TempId();
            tx.Add(id, LoadoutItemGroupPriority.Loadout, loadoutId);
            tx.Add(id, LoadoutItemGroupPriority.Target, group);
            tx.Add(id, LoadoutItemGroupPriority.Priority, priority);
        }
    }

    /// <summary>
    /// Adds a priority to an item.
    /// </summary>
    /// <remarks>
    /// Used by <see cref="AddEmptyGroup"/>, which has no rules to honour. A transaction that also resolves rules for
    /// the loadout (an install, a removal, a new rule) must not mix the two: see <see cref="ClaimPriorityRows"/>.
    /// The group goes on top unless that would put it above a generated output group it did not outrank (it has no
    /// row yet, so none): then it goes through <see cref="OutputOrderRule"/> and the loadout is renumbered, which only
    /// one such function per loadout and transaction may do. A group that is itself an output goes where its
    /// <see cref="OutputPlacement"/> says.
    /// </remarks>
    internal class AddPriorityTxFunc : ITxFunction
    {
        private readonly LoadoutId _loadoutId;
        private readonly LoadoutItemGroupId _targetId;
        private readonly OutputPlacement? _placement;

        public AddPriorityTxFunc(LoadoutId loadoutId, LoadoutItemGroupId targetId, OutputPlacement? placement = null)
        {
            _loadoutId = loadoutId;
            _targetId = targetId;
            _placement = placement;
        }

        public bool Equals(ITxFunction? obj)
        {
            if (obj is not AddPriorityTxFunc other) return false;
            return other._loadoutId.Equals(_loadoutId) && other._targetId.Equals(_targetId);
        }

        public override int GetHashCode() => HashCode.Combine(_loadoutId, _targetId);

        public void Apply(ITransaction tx, IDb basis)
        {
            var live = ReadLiveRows(basis, _loadoutId, new HashSet<LoadoutItemGroupId>());
            var outputs = GeneratedOutputGroups.In(basis, _loadoutId).ToDictionary();
            if (_placement is { } placement) outputs[_targetId] = placement.Id;

            var ordered = OutputOrderRule.Apply(
                [..live.Ascending, _targetId],
                new HashSet<LoadoutItemGroupId> { _targetId },
                live.Ascending,
                outputs,
                _placement?.GraphOrder ?? [],
                dependsOn: _placement?.DependsOn).Order;

            var onTop = ordered[^1] == _targetId;
            ClaimPriorityRows(tx, _loadoutId, typeof(AddPriorityTxFunc), renumbers: !onTop);

            if (onTop)
            {
                var priority = GetNextPriority(_loadoutId, basis);
                var id = tx.TempId();
                tx.Add(id, LoadoutItemGroupPriority.Loadout, _loadoutId);
                tx.Add(id, LoadoutItemGroupPriority.Target, _targetId);
                tx.Add(id, LoadoutItemGroupPriority.Priority, priority);
                return;
            }

            foreach (var row in live.Stale) tx.Delete(row.Id, recursive: false);
            NumberOrder(tx, _loadoutId, ordered, live.ByGroup);
        }
    }

    /// <summary>The full result of resolving group rules and the output order rule for a loadout.</summary>
    internal sealed record ResolvedGroupOrder(
        LiveRows Live,
        List<LoadoutItemGroupId> ProjectedOrder,
        List<LoadoutGroupRule.ReadOnly> StoredRules,
        List<(GroupRule Rule, int Origin)> ExpandedRules,
        OutputOrder Ordered);

    /// <summary>
    /// Shared pipeline used by both <see cref="SetGroupOrder"/> and <see cref="ApplyGroupRulesTxFunc"/> so the
    /// previewed order and the committed priority order are always computed from the same live rows, rules, and
    /// output-order rules.
    /// </summary>
    internal static ResolvedGroupOrder ResolveGroupOrder(IDb db, LoadoutId loadoutId, RuleDelta delta)
    {
        var removed = delta.RemovedGroups.ToHashSet();
        var live = ReadLiveRows(db, loadoutId, removed);
        var rowOfGroup = live.ByGroup;

        // Rules on a collection stand for rules on its mods, which are what the order is made of.
        var collections = CollectionMembers(db, loadoutId, delta.MovedGroups);
        var storedRules = LoadoutGroupRule.FindByLoadout(db, loadoutId).ToList();
        var expanded = RuleResolver.ExpandCollections(
            storedRules.Select(static rule => new GroupRule(rule.SourceId, rule.OtherId, rule.Kind)).ToList(),
            collections);
        var expandedRules = expanded.Select(static e => e.Rule).ToList();
        var expandedDelta = delta with
        {
            Candidates = [..RuleResolver.ExpandCollections(delta.Candidates, collections).Select(static e => e.Rule)],
        };

        var basisOrder = live.Ascending;
        var projectedOrder = basisOrder;
        if (!delta.BlockAscending.IsEmpty)
            projectedOrder = ProjectBlock(basisOrder, delta.BlockAscending.Where(group => !removed.Contains(group)).ToList(), delta.UnplacedBlockGroups);

        var resolution = RuleResolver.Resolve(projectedOrder, expandedRules, expandedDelta);
        if (resolution.Cycle is { } cycle)
            throw new InvalidOperationException($"The group rules of loadout {loadoutId.Value} contradict each other: {cycle.First.Value} and {cycle.Second.Value}.");

        var placed = delta.NewGroups
            .Concat(delta.UnplacedBlockGroups)
            .Concat(delta.BlockAscending.Where(group => !rowOfGroup.ContainsKey(group)))
            .ToHashSet();
        var inOrder = resolution.Order.ToHashSet();
        var outputs = GeneratedOutputGroups.In(db, loadoutId)
            .Where(output => inOrder.Contains(output.Key))
            .ToDictionary();

        // This path creates no output group, so there is no graph to place one by. The rules go in so a group a
        // rule forces above an output is not lowered: the next resolve would undo that, and the output would lose
        // the files after an unrelated change.
        var ordered = OutputOrderRule.Apply(
            resolution.Order,
            placed,
            OutputRuleBasis(db, loadoutId, delta, basisOrder),
            outputs,
            [],
            new RuleReach([..expandedRules, ..expandedDelta.Candidates]).MustSitAbove);

        return new ResolvedGroupOrder(live, projectedOrder, storedRules, expanded, ordered);
    }

    // The order the output rule compares against. A group that replaces removed ones takes the place of the
    // highest-ranked of them, so updating a mod that outranked an output does not drop it below the output.
    private static List<LoadoutItemGroupId> OutputRuleBasis(IDb db, LoadoutId loadoutId, RuleDelta delta, List<LoadoutItemGroupId> basisOrder)
    {
        if (delta.ReplacedGroups.IsEmpty) return basisOrder;

        var replaced = delta.ReplacedGroups.ToHashSet();
        var withReplaced = ReadLiveRows(db, loadoutId, new HashSet<LoadoutItemGroupId>()).Ascending;
        var anchor = withReplaced.FindLastIndex(replaced.Contains);
        if (anchor < 0) return basisOrder;

        var result = new List<LoadoutItemGroupId>(withReplaced.Count + delta.NewGroups.Length);
        for (var i = 0; i < withReplaced.Count; i++)
        {
            if (i == anchor) result.AddRange(delta.NewGroups);
            else if (!replaced.Contains(withReplaced[i])) result.Add(withReplaced[i]);
        }

        return result;
    }

    /// <summary>
    /// Rewrites a loadout's group priorities so the stored rules, plus the changes in <paramref name="delta"/>, hold.
    /// </summary>
    /// <remarks>
    /// A tx function only sees the database from before its transaction, and every function in a transaction gets the
    /// same one, so two resolvers for one loadout would each compute a whole order over it and write the same rows.
    /// Equality is therefore the loadout alone: the method that owns the transaction builds one complete delta (every
    /// candidate rule, new group and removed group) and adds one function. Groups the delta creates get their
    /// priority row from here, since a row another function created under its own temp id can't be addressed.
    /// A group the delta places (a new group, a listed group with no row or just installed) is then kept from
    /// ending above a generated output group it did not outrank before, whatever the rules and the listed order say:
    /// see <see cref="OutputOrderRule"/>.
    /// </remarks>
    internal class ApplyGroupRulesTxFunc(LoadoutId loadoutId, RuleDelta delta) : ITxFunction
    {
        public bool Equals(ITxFunction? other) => other is ApplyGroupRulesTxFunc func && func.LoadoutId == loadoutId;

        public override int GetHashCode() => loadoutId.GetHashCode();

        private LoadoutId LoadoutId => loadoutId;

        public void Apply(ITransaction tx, IDb basis)
        {
            ClaimPriorityRows(tx, loadoutId, typeof(ApplyGroupRulesTxFunc));
            var resolved = ResolveGroupOrder(basis, loadoutId, delta);
            foreach (var row in resolved.Live.Stale) tx.Delete(row.Id, recursive: false);
            NumberOrder(tx, loadoutId, resolved.Ordered.Order, resolved.Live.ByGroup);
        }
    }
}
