using System.ComponentModel;
using DynamicData;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using SilverModManager.Sdk.Loadouts;
using OneOf;

namespace SilverModManager.Abstractions.Games;

/// <summary>
/// Abstract base class for a variety of sort order for a specific game.
/// </summary>
/// <typeparam name="TKey">The type of the key used by the game to identify sort order items</typeparam>
/// <typeparam name="TReactiveSortItem">The type of the ReactiveSortItem implementation used for this variety</typeparam>
/// <typeparam name="TItemLoadoutData">Represents an item in the loadout that can be sorted but without the sorting information</typeparam>
/// <typeparam name="TItemSortData">Represents the minimal information for persisting a sort order item inside a Sort Order</typeparam>
public abstract class ASortOrderVariety<TKey, TReactiveSortItem, TItemLoadoutData, TItemSortData> : ISortOrderVariety<TKey, TReactiveSortItem>, IGroupOrderSeedable
    where TKey : IEquatable<TKey>, ISortItemKey
    where TReactiveSortItem : IReactiveSortItem<TReactiveSortItem, TKey>
    where TItemLoadoutData : ISortItemLoadoutData<TKey>
    where TItemSortData : ISortItemData<TKey>
{
    private readonly ILogger<ASortOrderVariety<TKey, TReactiveSortItem, TItemLoadoutData, TItemSortData>> _logger;
    
    /// <summary>
    /// Database connection
    /// </summary>
    protected readonly IConnection Connection;

    protected ASortOrderVariety(IServiceProvider serviceProvider)
    {
        Connection = serviceProvider.GetRequiredService<IConnection>();
        _logger = serviceProvider.GetRequiredService<ILogger<ASortOrderVariety<TKey, TReactiveSortItem, TItemLoadoutData, TItemSortData>>>();
    }
        
#region public members
    
    /// <inheritdoc />
    public abstract SortOrderVarietyId SortOrderVarietyId { get; }

    /// <inheritdoc />
    public virtual SortOrderUiMetadata SortOrderUiMetadata => ISortOrderVariety.StaticSortOrderUiMetadata;
    
    /// <inheritdoc />
    public virtual ListSortDirection SortDirectionDefault => ListSortDirection.Ascending;

    /// <inheritdoc />
    public virtual IndexOverrideBehavior IndexOverrideBehavior => IndexOverrideBehavior.GreaterIndexWins;

    /// <inheritdoc />
    public Optional<SortOrderId> GetSortOrderIdFor(OneOf<LoadoutId, CollectionGroupId> parentEntity, IDb? db = null)
    {
        var dbToUse = db ?? Connection.Db;
        
        var entities = SortOrder.FindByParentEntity(dbToUse, parentEntity)
            .Where(e => e.SortOrderTypeId == SortOrderVarietyId.Value)
            .ToArray();
        
        switch (entities.Length)
        {
            case 0:
                return Optional<SortOrderId>.None;
            case > 1:
                _logger.LogWarning("Multiple SortOrder entities found for parent entity {ParentEntity} and variety {VarietyId}", parentEntity, SortOrderVarietyId);
                break;
        }

        return entities[0].SortOrderId;
    }

    /// <summary>
    /// Returns the parent's sort order of this variety, running <paramref name="create"/> only when it has none. The
    /// game's manager, the synchronizer and the page each ask through their own variety instance, and the check and
    /// the commit are separate steps, so without one gate shared by all of them two callers that both saw no order
    /// each made one, and the parent then had two (the lookup returns the first, and deleting that one leaves the other).
    /// </summary>
    protected async ValueTask<SortOrderId> GetOrCreateOnce(
        OneOf<LoadoutId, CollectionGroupId> parentEntity,
        Func<ValueTask<SortOrderId>> create,
        CancellationToken token)
    {
        var existing = GetSortOrderIdFor(parentEntity);
        if (existing.HasValue)
            return existing.Value;

        await SortOrderCreationGate.Gate.WaitAsync(token);
        try
        {
            // Latest database: whoever held the gate has committed before releasing it.
            existing = GetSortOrderIdFor(parentEntity);
            if (existing.HasValue)
                return existing.Value;

            token.ThrowIfCancellationRequested();
            return await create();
        }
        finally
        {
            SortOrderCreationGate.Gate.Release();
        }
    }

    /// <inheritdoc />
    public abstract ValueTask<SortOrderId> GetOrCreateSortOrderFor(
        LoadoutId loadoutId,
        OneOf<LoadoutId, CollectionGroupId> parentEntity,
        CancellationToken token = default);

    /// <inheritdoc />
    public abstract IObservable<IChangeSet<TReactiveSortItem, TKey>> GetSortOrderItemsChangeSet(SortOrderId sortOrderId);

    /// <inheritdoc />
    public abstract IReadOnlyList<TReactiveSortItem> GetSortOrderItems(SortOrderId sortOrderId, IDb? db);

    /// <inheritdoc />
    public Task MoveItems(
        SortOrderId sortOrderId,
        TKey[] itemsToMove,
        TKey dropTargetItem,
        TargetRelativePosition relativePosition,
        IDb? db = null,
        CancellationToken token = default) =>
        MoveWithRetry(sortOrderId, db, token, startingOrder =>
        {
            var stagingList = startingOrder.ToList();

            // prepare the data for moving, tracking list positions rather than stored SortIndex values
            var indexedSourceItems = new List<(int Index, TItemSortData Item)>();
            foreach (var key in itemsToMove)
            {
                var foundIndex = stagingList.FindIndex(item => item.Key.Equals(key));
                if (foundIndex != -1)
                    indexedSourceItems.Add((foundIndex, stagingList[foundIndex]));
                else
                    _logger.LogWarning("Unable to move Item: {ItemKey} not found in sort order {SortOrderId}", key, sortOrderId);
            }
            indexedSourceItems.Sort(static (a, b) => a.Index.CompareTo(b.Index));

            // Determine the index of the drop target item
            var dropTargetIndex = stagingList.FindIndex(item => item.Key.Equals(dropTargetItem));
            if (dropTargetIndex == -1)
            {
                _logger.LogWarning("Drop target item {DropTargetItem} not found in sort order {SortOrderId}", dropTargetItem, sortOrderId);
                return null;
            }

            var targetIndex = relativePosition == TargetRelativePosition.BeforeTarget ? dropTargetIndex : dropTargetIndex + 1;

            var insertPositionIndex = targetIndex;

            // Adjust the insert position index to account for any items before the target index that are also being moved
            foreach (var (index, _) in indexedSourceItems)
            {
                if (!(index < targetIndex))
                    break;
                insertPositionIndex--;
            }

            var sortedSourceItems = indexedSourceItems.Select(entry => entry.Item).ToList();

            // Remove items from the staging list and insert them at the new adjusted position
            stagingList.Remove(sortedSourceItems);
            stagingList.InsertRange(insertPositionIndex, sortedSourceItems);
            return stagingList;
        });

    /// <inheritdoc />
    public Task MoveItemDelta(SortOrderId sortOrderId, TKey sourceItem, int delta, IDb? db = null, CancellationToken token = default) =>
        MoveWithRetry(sortOrderId, db, token, startingOrder =>
        {
            var stagingList = startingOrder.ToList();

            // get the list position of the source item
            var currentIndex = stagingList.FindIndex(item => item.Key.Equals(sourceItem));
            if (currentIndex == -1)
            {
                _logger.LogWarning("Source item {SourceItem} not found in sort order {SortOrderId}", sourceItem, sortOrderId);
                return null;
            }
            var sortOrderItem = stagingList[currentIndex];

            // Ensure the new index is within bounds
            var newIndex = Math.Clamp(currentIndex + delta, 0, stagingList.Count - 1);
            if (newIndex == currentIndex) return null;

            stagingList.RemoveAt(currentIndex);
            stagingList.Insert(newIndex, sortOrderItem);
            return stagingList;
        });

    private const int MoveAttempts = 4;

    /// <summary>
    /// Applies a move to the stored order. The first attempt reads from <paramref name="db"/>; when something
    /// committed to the sort order since (a background reconcile, a switch), the persist is rejected rather than
    /// overwriting it, and the move is worked out again from the latest order. What the user asked for is a position
    /// relative to other items, so it is re-applied to whatever the order is now; it is dropped only when the items
    /// it names are gone.
    /// </summary>
    /// <param name="plan">Gives the complete new order for the given current one, or null when there is nothing to do.</param>
    private async Task MoveWithRetry(
        SortOrderId sortOrderId,
        IDb? db,
        CancellationToken token,
        Func<IReadOnlyList<TItemSortData>, List<TItemSortData>?> plan)
    {
        for (var attempt = 1; ; attempt++)
        {
            var last = attempt == MoveAttempts;
            var dbToUse = attempt == 1 ? db ?? Connection.Db : Connection.Db;

            var staging = plan(RetrieveSortOrder(sortOrderId, dbToUse));
            if (staging is null) return;

            // Update the sort index of all items
            for (var i = 0; i < staging.Count; i++)
                staging[i].SortIndex = i;

            if (token.IsCancellationRequested) return;

            if (!CanApplyOrder(staging))
            {
                _logger.LogDebug("Move in sort order {SortOrderId} rejected by the variety", sortOrderId);
                return;
            }

            try
            {
                if (await TryPersistSortOrder(sortOrderId, staging, dbToUse, token)) return;
            }
            catch (SortOrderChangedException) when (!last)
            {
            }

            if (last)
            {
                _logger.LogWarning("Move in sort order {SortOrderId} was not stored: the order kept changing", sortOrderId);
                return;
            }
            _logger.LogDebug("Sort order {SortOrderId} changed during a move, applying it to the latest order ({Attempt}/{Attempts})", sortOrderId, attempt, MoveAttempts);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Works on the rows <see cref="RetrieveSortOrder"/> returns. A variety that keeps rows it does not return, and
    /// whose indexes are therefore not the whole story, overrides this.
    /// </remarks>
    public virtual void SeedFromGroupOrder(SortOrderId sortOrderId, IReadOnlyList<LoadoutItemGroupId> winnerToLoser, ITransaction tx, IDb db)
    {
        var rows = RetrieveSortOrder(sortOrderId, db).OrderBy(row => row.SortIndex).ToList();
        var groups = GroupsByKey(sortOrderId, db);

        var items = rows.Select(row => (row.SortIndex, (LoadoutItemGroupId?)(groups.TryGetValue(row.Key, out var g) ? g : null))).ToList();
        var seeded = GroupOrderSlots.SlotOrder(items, winnerToLoser, IndexOverrideBehavior);
        if (seeded.SequenceEqual(items.Select(item => item.SortIndex))) return;

        for (var i = 0; i < rows.Count; i++)
            rows[i].SortIndex = seeded[i];

        PersistSortOrderCore(sortOrderId, rows.OrderBy(row => row.SortIndex).ToList(), tx, db);
    }

    /// <inheritdoc />
    public virtual async ValueTask ReconcileSortOrder(SortOrderId sortOrderId, IDb? referenceDb = null, CancellationToken token = default)
    {
        // If this is passed a specific database, don't retry the reconciliation using the most recent database.
        var noRetry = referenceDb is not null; 
        var retryCount = 0;

        while (retryCount <= 3)
        {
            var refDb = referenceDb ?? Connection.Db;

            // Check if the sort order still exists
            if (!SortOrder.Load(refDb.Connection.Db, sortOrderId).IsValid())
            {
                // Sort order no longer exists, collection/loadout was deleted, abort.
                return;
            }
            
            var reconciledItems = ReconcileSortOrderCore(sortOrderId, refDb);
            
            var succeeded = await TryPersistSortOrder(sortOrderId, reconciledItems.Select(tuple => tuple.SortedEntry).ToArray(), refDb, token);
            if (succeeded) return;
        
            if (noRetry)
            {
                _logger.LogWarning("Reconciliation of sort order {SortOrderId} failed, but no retry is allowed", sortOrderId);
                return;
            }
            
            retryCount++;
            _logger.LogWarning("Reconciliation of sort order {SortOrderId} failed, retrying ({RetryCount}/3)", sortOrderId, retryCount);
        }
        
        _logger.LogError("Reconciliation of sort order {SortOrderId} failed after 4 attempts", sortOrderId);
    }
    
    /// <inheritdoc />
    public virtual async ValueTask DeleteSortOrder(SortOrderId sortOrderId, CancellationToken token = default)
    {
        using var tx = Connection.BeginTransaction();
        
        // Delete the items
        foreach (var item in Connection.Db.Datoms(SortOrderItem.ParentSortOrder, sortOrderId))
        {
            tx.Delete(item.E, recursive: false);
        }
        
        // Delete the sort order
        tx.Delete(sortOrderId, recursive: false);
        
        try
        {
            await tx.Commit();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete sort order {SortOrderId}", sortOrderId);
        }
    }
    

#endregion public members
    
#region protected members
    
    /// <summary>
    /// Lets a variety veto a move. <see cref="MoveItems"/> and <see cref="MoveItemDelta"/> call this with the
    /// order the move would produce, before it is persisted; returning false leaves the stored order unchanged.
    /// Reconciliation does not go through here, so a variety can still seed or repair an order it would refuse to
    /// have a user build.
    /// </summary>
    /// <param name="proposed">The complete order the move would produce, with updated sort indices.</param>
    protected virtual bool CanApplyOrder(IReadOnlyList<TItemSortData> proposed) => true;

    /// <summary>
    /// Retrieves the sorted entries for the sortOrderId, and returns them as a sorted list of TSortedEntries, without the loadout data.
    /// </summary>
    protected abstract IReadOnlyList<TItemSortData> RetrieveSortOrder(SortOrderId sortOrderId, IDb db);

    /// <summary>
    /// Persists the sort order for the provided list of sort items.
    /// Returns false if the transaction fails due to a data race condition.
    /// </summary>
    protected virtual async ValueTask<bool> TryPersistSortOrder(SortOrderId sortOrderId, IReadOnlyList<TItemSortData> newOrder, IDb startingDb, CancellationToken token = default)
    {
        using var tx = Connection.BeginTransaction();
        
        PersistSortOrderCore(sortOrderId, newOrder, tx, startingDb, token);

        // A reconcile that finds the stored order already right writes nothing. Committing it anyway still takes a
        // transaction id, and one that lands after an apply recorded itself reads as a change to apply again.
        if (tx.IsEmpty) return true;

        var startingSnapshot = CaptureSortOrderSnapshot(sortOrderId, startingDb);
        if (startingSnapshot is null) return false;

        tx.Add(sortOrderId, startingSnapshot.Value,
            (_, txDb, orderId, oldSnapshot) =>
            {
                var currentSnapshot = CaptureSortOrderSnapshot(orderId, txDb);
                if (currentSnapshot is null || !currentSnapshot.Value.Matches(oldSnapshot))
                {
                    throw new InvalidOperationException(
                        $"Unable to complete transaction: Sort Order {orderId} changed, Current TxId: {currentSnapshot?.MaxTxId ?? default}, Old TxId: {oldSnapshot.MaxTxId}");
                }
            });
        
        try
        {
            await tx.Commit();
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to persist sort order {SortOrderId}", sortOrderId);
            return false;
        }

        return true;
    }
    
    /// <summary>
    /// Prepares the transaction to persist the sort order for the provided list of sort items.
    /// </summary>
    /// <param name="sortOrderId">Id of the sort order</param>
    /// <param name="newOrder">A sorted list of entries representing the new order to be persisted</param>
    /// <param name="tx">The transaction to be used. Will not be committed</param>
    /// <param name="startingDb">Db revision to base change on</param>
    /// <param name="token"></param>
    protected abstract void PersistSortOrderCore(
        SortOrderId sortOrderId,
        IReadOnlyList<TItemSortData> newOrder,
        ITransaction tx,
        IDb startingDb,
        CancellationToken token = default);
    
    
    protected virtual IReadOnlyList<(TItemSortData SortedEntry, TItemLoadoutData ItemLoadoutData)> ReconcileSortOrderCore(SortOrderId sortOrderId, IDb loadoutRevisionDb)
    {
        // Get the most recent sort order data
        var sortOrder = SortOrder.Load(loadoutRevisionDb.Connection.Db, sortOrderId);
        
        var collectionGroupId = sortOrder.ParentEntity.IsT1 ? 
            sortOrder.ParentEntity.AsT1 : 
            Optional<CollectionGroupId>.None;
        
        // Get the loadout data from the revision db
        var loadoutData = RetrieveLoadoutData(sortOrder.LoadoutId, collectionGroupId, loadoutRevisionDb);
        
        // Get the most recent sort order data
        var currentSortOrder = RetrieveSortOrder(sortOrderId, loadoutRevisionDb.Connection.Db);
        
        var reconciledItems = Reconcile(currentSortOrder, loadoutData);
        return reconciledItems;
    }
    
    /// <summary>
    /// Returns a collection of loadout-specific TItemLoadoutData for each relevant item found in the provided loadout/collection.
    /// These loadout data items are unsorted and do not have a sort index.
    /// This already filters out duplicates, currently selecting the most recently added enabled item for each key.
    /// </summary>
    protected abstract IReadOnlyList<TItemLoadoutData> RetrieveLoadoutData(
        LoadoutId loadoutId,
        Optional<CollectionGroupId> collectionGroupId,
        IDb? db);

    /// <summary>
    /// Reconciles the provided sorted entries with the loadout data items returning a list of sort items that include loadout data.
    /// </summary>
    protected abstract IReadOnlyList<(TItemSortData SortedEntry, TItemLoadoutData ItemLoadoutData)> Reconcile(
        IReadOnlyList<TItemSortData> sourceSortedEntries,
        IReadOnlyList<TItemLoadoutData> loadoutDataItems);
    
    
    /// <summary>
    /// The group of the mod that owns each item of the sort order, by item key; items no group owns are absent.
    /// </summary>
    protected Dictionary<TKey, LoadoutItemGroupId> GroupsByKey(SortOrderId sortOrderId, IDb db)
    {
        var sortOrder = SortOrder.Load(db, sortOrderId);
        var collectionGroupId = sortOrder.ParentEntity.IsT1 ? sortOrder.ParentEntity.AsT1 : Optional<CollectionGroupId>.None;

        var groups = new Dictionary<TKey, LoadoutItemGroupId>();
        foreach (var data in RetrieveLoadoutData(sortOrder.LoadoutId, collectionGroupId, db))
        {
            if (data.ModGroupId.HasValue) groups.TryAdd(data.Key, data.ModGroupId.Value);
        }
        return groups;
    }

    protected static TxId GetMaxTxIdForSortOrder(SortOrderId sortOrderId, IDb db)
    {
        var sortOrder = SortOrder.Load(db, sortOrderId);
        if (!sortOrder.IsValid()) return default(TxId);
        
        var maxTxId = db.Get(sortOrderId).Max(datom => datom.T);
        var maxIds = db.Datoms(SortOrderItem.ParentSortOrder, sortOrderId)
            .Select(d => db.Get(d.E).Max(datom => datom.T));
        
        foreach (var maxId in maxIds)
        {
            if (maxId > maxTxId)
                maxTxId = maxId;
        }
        return maxTxId;
    }

    private readonly record struct SortOrderSnapshot(TxId MaxTxId, EntityId[] ItemIds, int TotalDatomCount)
    {
        public bool Matches(SortOrderSnapshot other) =>
            MaxTxId == other.MaxTxId
            && TotalDatomCount == other.TotalDatomCount
            && ItemIds.AsSpan().SequenceEqual(other.ItemIds);
    }

    /// <summary>
    /// Captures the highest transaction id, the live child item entity ids, and the live datom count of
    /// <paramref name="sortOrderId"/> so concurrent item deletions (which do not bump any surviving datom's
    /// transaction id) and attribute retractions are detected alongside updates and additions.
    /// </summary>
    private static SortOrderSnapshot? CaptureSortOrderSnapshot(SortOrderId sortOrderId, IDb db)
    {
        var sortOrder = SortOrder.Load(db, sortOrderId);
        if (!sortOrder.IsValid()) return null;

        var orderDatoms = db.Get(sortOrderId);
        var maxTxId = orderDatoms.Max(datom => datom.T);
        var totalDatomCount = orderDatoms.Count;

        var itemIds = new List<EntityId>();
        foreach (var d in db.Datoms(SortOrderItem.ParentSortOrder, sortOrderId))
        {
            itemIds.Add(d.E);
            var itemDatoms = db.Get(d.E);
            totalDatomCount += itemDatoms.Count;
            foreach (var datom in itemDatoms)
            {
                if (datom.T > maxTxId)
                    maxTxId = datom.T;
            }
        }

        itemIds.Sort();
        return new SortOrderSnapshot(maxTxId, itemIds.ToArray(), totalDatomCount);
    }

#endregion protected members
}

/// <summary>One gate for every variety instance: the instances that race are not the same object.</summary>
internal static class SortOrderCreationGate
{
    public static readonly SemaphoreSlim Gate = new(1, 1);
}
