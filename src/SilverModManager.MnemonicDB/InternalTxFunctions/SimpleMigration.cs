using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.BuiltInEntities;
using SilverModManager.MnemonicDB.Abstractions.DatomIterators;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.MnemonicDB.Abstractions.Internals;
using SilverModManager.MnemonicDB.Abstractions.Query;
using SilverModManager.MnemonicDB.Storage;
using SilverModManager.MnemonicDB.Storage.Abstractions;

namespace SilverModManager.MnemonicDB.InternalTxFunctions;

internal class SimpleMigration : AInternalFn
{
    private readonly IAttribute[] _declaredAttributes;
    private ulong _tempId = PartitionId.Temp.MakeEntityId(1).Value;

    private static string[] InternalNamespaces = ["NexusMods.MnemonicDB.DatomStore", "NexusMods.MnemonicDB.Transactions"]; 
    public SimpleMigration(IAttribute[] attributes)
    {
        _declaredAttributes = attributes;
    }
    

    /// <inhertdoc />
    public EntityId TempId(PartitionId entityPartition)
    {
        var tempId = Interlocked.Increment(ref _tempId);
        // Add the partition to the id
        var actualId = ((ulong)entityPartition << 40) | tempId;
        return EntityId.From(actualId);
    }
    
    public override void Execute(DatomStore store)
    {
        var cache = store.AttributeCache;

        // Validate every declared attribute before writing anything so a type mismatch
        // on a later attribute cannot leave earlier index changes committed on disk.
        foreach (var attribute in _declaredAttributes)
        {
            if (InternalNamespaces.Contains(attribute.Id.Namespace))
                continue;

            if (!cache.TryGetAttributeId(attribute.Id, out var aid))
                continue;

            var storedType = cache.GetValueTag(aid);
            if (storedType != attribute.LowLevelType)
            {
                throw new InvalidOperationException(
                    $"Cannot convert types for attribute {attribute.Id} from stored {storedType} to declared {attribute.LowLevelType}, write a manual migration");
            }
        }

        using var batch = store.Backend.CreateBatch();
        using var builder = new IndexSegmentBuilder(cache);
        var madeChanges = false;
        foreach (var attribute in _declaredAttributes)
        {
            // Internal transactions are migrated elsewhere
            if (InternalNamespaces.Contains(attribute.Id.Namespace))
                continue;
            
            if (!cache.TryGetAttributeId(attribute.Id, out var aid))
            {
                madeChanges = true;
                AddAttribute(attribute, builder);
                continue;
            }

            if (cache.IsIndexed(aid) != attribute.IsIndexed)
            {
                if (attribute.IsIndexed)
                    AddIndex(store, aid, batch, builder, attribute.IndexedFlags);
                else
                    RemoveIndex(store, aid, batch, builder, attribute.IndexedFlags);
                madeChanges = true;
            }
        }

        if (!madeChanges) 
            return;
        
        var built = builder.Build();
        store.LogDatoms(batch, built, advanceTx: true);
        store.AttributeCache.Reset(store.CurrentSnapshot.MakeDb(store.AsOfTxId, store.AttributeCache));
    }


    private void AddAttribute(IAttribute definition, in IndexSegmentBuilder builder)
    {
        var id = TempId(PartitionId.Attribute);
        builder.Add(id, AttributeDefinition.UniqueId, definition.Id);
        builder.Add(id, AttributeDefinition.ValueType, definition.LowLevelType);
        builder.Add(id, AttributeDefinition.Cardinality, definition.Cardinalty);
        builder.Add(id, AttributeDefinition.Indexed, definition.IndexedFlags);
        
        if (definition.DeclaredOptional)
            builder.Add(id, AttributeDefinition.Optional, Null.Instance);
        
        if (definition.NoHistory)
            builder.Add(id, AttributeDefinition.NoHistory, Null.Instance);
    }

    /// <summary>
    /// Populate AVET indexes for a newly indexed attribute and queue its Indexed flag update in the shared batch.
    /// </summary>
    internal static void AddIndex(DatomStore store, AttributeId id, IWriteBatch batch, in IndexSegmentBuilder builder, IndexedFlags newFlags)
    {
        foreach (var datom in store.CurrentSnapshot.Datoms(SliceDescriptor.Create(id)))
        {
            batch.Add(IndexType.AVETCurrent, datom);
        }

        foreach (var datom in store.CurrentSnapshot.Datoms(new AttributeHistorySlice(id)))
        {
            batch.Add(IndexType.AVETHistory, datom);
        }

        builder.Add(EntityId.From(id.Value), AttributeDefinition.Indexed, newFlags);
    }

    /// <summary>
    /// Remove the indexed datoms for a specific attribute and queue its Indexed flag update in the shared batch.
    /// </summary>
    internal static void RemoveIndex(DatomStore store, AttributeId id, IWriteBatch batch, in IndexSegmentBuilder builder, IndexedFlags newFlags)
    {
        foreach (var datom in store.CurrentSnapshot.Datoms(SliceDescriptor.Create(id)))
        {
            batch.Delete(IndexType.AVETCurrent, datom);
            batch.Delete(IndexType.AVETHistory, datom);
        }

        foreach (var datom in store.CurrentSnapshot.Datoms(new AttributeHistorySlice(id)))
        {
            batch.Delete(IndexType.AVETHistory, datom);
        }

        builder.Add(EntityId.From(id.Value), AttributeDefinition.Indexed, newFlags);
    }

    /// <summary>
    /// Reads AEVTHistory directly for one attribute so AddIndex only copies retracted history pairs
    /// into AVETHistory and never duplicates live current datoms.
    /// </summary>
    private readonly struct AttributeHistorySlice(AttributeId attrId) : ISliceDescriptor
    {
        public void Reset<T>(T iterator, bool useHistory) where T : ILowLevelIterator, allows ref struct
        {
            var prefix = new KeyPrefix(EntityId.MinValueNoPartition, attrId, TxId.MinValue, false, ValueTag.Null, IndexType.AEVTHistory);
            var spanTo = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in prefix, 1));
            iterator.SeekTo(spanTo);
        }

        public void MoveNext<T>(T iterator) where T : ILowLevelIterator, allows ref struct
        {
            iterator.Next();
        }

        public bool ShouldContinue(ReadOnlySpan<byte> keySpan, bool useHistory)
        {
            var prefix = KeyPrefix.Read(keySpan);
            return prefix.A == attrId && prefix.Index == IndexType.AEVTHistory;
        }

        public void Deconstruct(out Datom from, out Datom to, out bool isReversed)
        {
            from = new Datom(new KeyPrefix(EntityId.MinValueNoPartition, attrId, TxId.MinValue, false, ValueTag.Null, IndexType.AEVTHistory), ReadOnlyMemory<byte>.Empty);
            to = new Datom(new KeyPrefix(EntityId.MaxValueNoPartition, attrId, TxId.MaxValue, false, ValueTag.Null, IndexType.AEVTHistory), ReadOnlyMemory<byte>.Empty);
            isReversed = false;
        }
    }
}
