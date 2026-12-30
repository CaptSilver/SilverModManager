using DynamicData;
using DynamicData.Kernel;
using FluentAssertions;
using OneOf;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Games.Tests.SortOrder;

public class ASortOrderVarietyTests(ITestOutputHelper helper) : AStubbedGameIsolatedTest<ASortOrderVarietyTests>(helper)
{
    private sealed class TestReactiveSortItem(SortItemKey<string> key, int sortIndex) : IReactiveSortItem<TestReactiveSortItem, SortItemKey<string>>
    {
        public SortItemKey<string> Key { get; } = key;
        public int SortIndex { get; set; } = sortIndex;
        public string DisplayName => Key.Key;
        public string ModName { get; set; } = string.Empty;
        public Optional<LoadoutItemGroupId> ModGroupId { get; set; }
        public bool IsActive { get; set; } = true;
        public ISortItemLoadoutData? LoadoutData { get; set; }
    }

    private sealed class TestSortOrderVariety(IServiceProvider provider)
        : ASortOrderVariety<SortItemKey<string>, TestReactiveSortItem, SortItemLoadoutData<SortItemKey<string>>, SortItemData<SortItemKey<string>>>(provider)
    {
        private readonly Dictionary<EntityId, string> _keysByEntity = new();

        public int PersistAttempts { get; private set; }

        public override SortOrderVarietyId SortOrderVarietyId { get; } = SortOrderVarietyId.From(Guid.NewGuid());

        public void TrackEntity(EntityId entityId, string key) => _keysByEntity[entityId] = key;

        public override ValueTask<SortOrderId> GetOrCreateSortOrderFor(
            LoadoutId loadoutId,
            OneOf<LoadoutId, CollectionGroupId> parentEntity,
            CancellationToken token = default) => throw new NotSupportedException();

        public override IObservable<IChangeSet<TestReactiveSortItem, SortItemKey<string>>> GetSortOrderItemsChangeSet(SortOrderId sortOrderId)
            => throw new NotSupportedException();

        public override IReadOnlyList<TestReactiveSortItem> GetSortOrderItems(SortOrderId sortOrderId, IDb? db) =>
            RetrieveSortOrder(sortOrderId, db ?? Connection.Db)
                .Select(item => new TestReactiveSortItem(item.Key, item.SortIndex))
                .ToList();

        protected override async ValueTask<bool> TryPersistSortOrder(
            SortOrderId sortOrderId,
            IReadOnlyList<SortItemData<SortItemKey<string>>> newOrder,
            IDb startingDb,
            CancellationToken token = default)
        {
            PersistAttempts++;
            return await base.TryPersistSortOrder(sortOrderId, newOrder, startingDb, token);
        }

        protected override IReadOnlyList<SortItemData<SortItemKey<string>>> RetrieveSortOrder(SortOrderId sortOrderId, IDb db)
        {
            return db.Datoms(SortOrderItem.ParentSortOrder, sortOrderId)
                .Select(d => SortOrderItem.Load(db, d.E))
                .Where(item => item.IsValid())
                .OrderBy(item => item.SortIndex)
                .Select(item => new SortItemData<SortItemKey<string>>(new SortItemKey<string>(_keysByEntity[item.Id]), item.SortIndex))
                .ToList();
        }

        protected override void PersistSortOrderCore(
            SortOrderId sortOrderId,
            IReadOnlyList<SortItemData<SortItemKey<string>>> newOrder,
            ITransaction tx,
            IDb startingDb,
            CancellationToken token = default)
        {
            var existing = startingDb.Datoms(SortOrderItem.ParentSortOrder, sortOrderId)
                .Select(d => SortOrderItem.Load(startingDb, d.E))
                .Where(item => item.IsValid())
                .ToList();

            foreach (var dbItem in existing)
            {
                var key = _keysByEntity[dbItem.Id];
                var match = newOrder.FirstOrOptional(entry => entry.Key.Key == key);
                if (!match.HasValue)
                {
                    tx.Delete(dbItem, recursive: false);
                    continue;
                }

                var newIdx = newOrder.IndexOf(match.Value);
                if (dbItem.SortIndex != newIdx)
                {
                    tx.Add(dbItem, SortOrderItem.SortIndex, newIdx);
                }
            }
        }

        protected override IReadOnlyList<SortItemLoadoutData<SortItemKey<string>>> RetrieveLoadoutData(
            LoadoutId loadoutId,
            Optional<CollectionGroupId> collectionGroupId,
            IDb? db) => [];

        protected override IReadOnlyList<(SortItemData<SortItemKey<string>> SortedEntry, SortItemLoadoutData<SortItemKey<string>> ItemLoadoutData)> Reconcile(
            IReadOnlyList<SortItemData<SortItemKey<string>>> sourceSortedEntries,
            IReadOnlyList<SortItemLoadoutData<SortItemKey<string>>> loadoutDataItems) => [];
    }

    private async Task<(TestSortOrderVariety Variety, SortOrderId OrderId, Dictionary<string, EntityId> ItemIds, IDb Db)> SeedOrder(
        params (string Key, int SortIndex)[] entries)
    {
        var loadout = await CreateLoadout();
        var variety = new TestSortOrderVariety(ServiceProvider);

        using var tx = Connection.BeginTransaction();
        var order = new Abstractions.Loadouts.SortOrder.New(tx)
        {
            LoadoutId = loadout.LoadoutId,
            ParentEntity = loadout.LoadoutId,
            SortOrderTypeId = variety.SortOrderVarietyId.Value,
        };

        var tempIds = new List<(string Key, SortOrderItem.New Item)>();
        foreach (var (key, index) in entries)
        {
            var item = new SortOrderItem.New(tx)
            {
                ParentSortOrderId = order,
                SortIndex = index,
            };
            tempIds.Add((key, item));
        }

        var result = await tx.Commit();
        var orderId = result.Remap(order).SortOrderId;
        var itemIds = new Dictionary<string, EntityId>();
        foreach (var (key, item) in tempIds)
        {
            var resolved = result.Remap(item).Id;
            itemIds[key] = resolved;
            variety.TrackEntity(resolved, key);
        }

        return (variety, orderId, itemIds, result.Db);
    }

    [Fact]
    public async Task MoveItemDelta_ConcurrentTrailingItemDeletion_RejectsStaleCommitAndLeavesNoOrphanedDatoms()
    {
        var (variety, orderId, itemIds, startingDb) = await SeedOrder(("A", 0), ("B", 1), ("C", 2));

        // Concurrently delete trailing item C without touching the SortOrder entity or items A/B.
        using (var tx = Connection.BeginTransaction())
        {
            tx.Delete(itemIds["C"], recursive: false);
            await tx.Commit();
        }

        // Attempt a move of C based on the stale startingDb. Without deletion detection, this commits an
        // orphaned SortIndex datom onto the deleted entity C and leaves B at SortIndex 2.
        await variety.MoveItemDelta(orderId, new SortItemKey<string>("C"), -1, db: startingDb);

        Connection.Db.Get(itemIds["C"]).Should().BeEmpty("a stale move must not write an orphaned SortIndex datom onto a deleted item");
        var stored = variety.GetSortOrderItems(orderId, Connection.Db);
        stored.Select(i => (i.Key.Key, i.SortIndex)).Should().Equal(("A", 0), ("B", 1));
    }

    [Fact]
    public async Task MoveItems_ConcurrentTrailingItemDeletion_RetriesAgainstLatestOrder()
    {
        var (variety, orderId, itemIds, startingDb) = await SeedOrder(("A", 0), ("B", 1), ("C", 2));

        using (var tx = Connection.BeginTransaction())
        {
            tx.Delete(itemIds["C"], recursive: false);
            await tx.Commit();
        }

        await variety.MoveItems(orderId, [new SortItemKey<string>("A")], new SortItemKey<string>("B"), TargetRelativePosition.AfterTarget, db: startingDb);

        variety.PersistAttempts.Should().Be(2, "attempt 1 must fail optimistic concurrency on trailing deletion and retry against latest DB");
        Connection.Db.Get(itemIds["C"]).Should().BeEmpty();
        var stored = variety.GetSortOrderItems(orderId, Connection.Db);
        stored.Select(i => (i.Key.Key, i.SortIndex)).Should().Equal(("B", 0), ("A", 1));
    }

    [Fact]
    public async Task MoveItemDelta_WithGappedSortIndices_MovesUpWithoutThrowing()
    {
        var (variety, orderId, _, _) = await SeedOrder(("A", 1), ("B", 2));

        await variety.MoveItemDelta(orderId, new SortItemKey<string>("B"), -1);

        var stored = variety.GetSortOrderItems(orderId, Connection.Db);
        stored.Select(i => (i.Key.Key, i.SortIndex)).Should().Equal(("B", 0), ("A", 1));
    }

    [Fact]
    public async Task MoveItemDelta_WithGappedSortIndices_MovesDownInsteadOfNoOp()
    {
        var (variety, orderId, _, _) = await SeedOrder(("A", 1), ("B", 2));

        await variety.MoveItemDelta(orderId, new SortItemKey<string>("A"), +1);

        var stored = variety.GetSortOrderItems(orderId, Connection.Db);
        stored.Select(i => (i.Key.Key, i.SortIndex)).Should().Equal(("B", 0), ("A", 1));
    }

    [Fact]
    public async Task MoveItems_WithGappedSortIndices_MovesAfterTargetWithoutThrowing()
    {
        var (variety, orderId, _, _) = await SeedOrder(("A", 5), ("B", 6));

        await variety.MoveItems(orderId, [new SortItemKey<string>("A")], new SortItemKey<string>("B"), TargetRelativePosition.AfterTarget);

        var stored = variety.GetSortOrderItems(orderId, Connection.Db);
        stored.Select(i => (i.Key.Key, i.SortIndex)).Should().Equal(("B", 0), ("A", 1));
    }

    [Fact]
    public async Task MoveItems_WithGappedSortIndices_MovesBeforeTargetToCorrectPosition()
    {
        var (variety, orderId, _, _) = await SeedOrder(("A", 1), ("B", 2), ("C", 3));

        await variety.MoveItems(orderId, [new SortItemKey<string>("A")], new SortItemKey<string>("B"), TargetRelativePosition.BeforeTarget);

        var stored = variety.GetSortOrderItems(orderId, Connection.Db);
        stored.Select(i => (i.Key.Key, i.SortIndex)).Should().Equal(("A", 0), ("B", 1), ("C", 2));
    }
}
