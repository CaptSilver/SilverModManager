using System;
using System.Runtime.InteropServices;
using System.Threading;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.MnemonicDB.Abstractions.Internals;
using RocksDbSharp;

namespace SilverModManager.MnemonicDB.Storage.RocksDbBackend;

internal sealed class Snapshot : ADatomsIndex<RocksDbIteratorWrapper>, IRefDatomEnumeratorFactory<RocksDbIteratorWrapper>, ISnapshot, IDisposable
{
    /// <summary>
    /// The backend, needed to create iterators and release the native snapshot safely.
    /// </summary>
    private readonly Backend _backend;

    /// <summary>
    /// The read options, pre-populated with the snapshot
    /// </summary>
    private readonly ReadOptions _readOptions;

    /// <summary>
    /// Native RocksDB snapshot owned by this wrapper. RocksDbSharp.Snapshot has no finalizer, so Dispose and
    /// the finalizer release it through the backend once no Db or iterator references this Snapshot.
    /// </summary>
    private readonly RocksDbSharp.Snapshot _snapshot;

    private int _released;

    public Snapshot(Backend backend, AttributeCache attributeCache, ReadOptions readOptions, RocksDbSharp.Snapshot snapshot) : base(attributeCache)
    {
        _backend = backend;
        _readOptions = readOptions;
        _snapshot = snapshot;
    }

    internal RocksDbSharp.Snapshot NativeSnapshot => _snapshot;

    public void Dispose()
    {
        ReleaseNativeSnapshot();
        GC.SuppressFinalize(this);
    }

    ~Snapshot()
    {
        ReleaseNativeSnapshot();
    }

    private void ReleaseNativeSnapshot()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;

        _backend.ReleaseSnapshot(_snapshot);
    }

    public IDb MakeDb(TxId txId, AttributeCache attributeCache, IConnection? connection)
    {
        return new Db<Snapshot, RocksDbIteratorWrapper>(this, txId, attributeCache, connection);
    }

    public unsafe bool TryGetMaxIdInPartition(PartitionId partitionId, out EntityId id)
    {
        var prefix = new KeyPrefix(partitionId.MaxValue, AttributeId.Min, TxId.MinValue, false, ValueTag.Null, IndexType.EAVTCurrent);
        var spanTo = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in prefix, 1));
        
        var options = new ReadOptions()
            .SetTotalOrderSeek(true)
            .SetSnapshot(_snapshot)
            .SetPinData(false);
        try
        {
            using var lease = _backend.BeginUse();
            if (_backend.Db is not { } db)
                throw new ObjectDisposedException(nameof(Backend));
            var it = db.NewIterator(null, options);
            using var release = new Release(it);
            it.Seek(spanTo);
            it.Prev();

            if (!it.Valid())
            {
                id = partitionId.MinValue;
                return false;
            }

            var keySpan = it.GetKeySpan();
            var prefixRead = KeyPrefix.Read(keySpan);
            id = prefixRead.E;
            if (id.Partition == partitionId)
                return true;
            id = partitionId.MinValue;
            return false;
        }
        finally
        {
            GC.KeepAlive(options);
            GC.KeepAlive(this);
        }
    }

    public override RocksDbIteratorWrapper GetRefDatomEnumerator(bool totalOrdered)
    {
        if (!totalOrdered)
            return new RocksDbIteratorWrapper(_backend, _backend.NewIterator(_readOptions), this);
        var options = new ReadOptions()
            .SetTotalOrderSeek(true)
            .SetSnapshot(_snapshot)
            .SetPinData(true);
        var iterator = _backend.NewIterator(options);
        GC.KeepAlive(options);
        return new RocksDbIteratorWrapper(_backend, iterator, this);
    }

    private readonly struct Release(Iterator iterator) : IDisposable
    {
        public void Dispose() => iterator.Dispose();
    }
}
