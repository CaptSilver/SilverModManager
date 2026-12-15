using System.Runtime.InteropServices;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.Internals;

namespace SilverModManager.MnemonicDB.Tests;

/// <summary>
/// An inner enumerator that replays a fixed list of datoms, so tests can feed the
/// time filter exact key bytes without a database.
/// </summary>
internal sealed unsafe class ScriptedDatomEnumerator : IRefDatomPeekingEnumerator
{
    private readonly byte[][] _datoms;
    private int _index = -1;

    public ScriptedDatomEnumerator(params byte[][] datoms) => _datoms = datoms;

    /// <summary>
    /// Builds a datom key: a key prefix followed by the value bytes.
    /// </summary>
    public static byte[] Datom(ulong entity, ulong tx, bool isRetract, params byte[] value)
    {
        var prefix = new KeyPrefix(
            EntityId.From(PartitionId.Entity.MakeEntityId(entity).Value),
            AttributeId.From(1),
            TxId.From(PartitionId.Transactions.MakeEntityId(tx).Value),
            isRetract,
            ValueTag.UInt8);
        var bytes = new byte[KeyPrefix.Size + value.Length];
        MemoryMarshal.Write(bytes, in prefix);
        value.CopyTo(bytes, KeyPrefix.Size);
        return bytes;
    }

    public static TxId Tx(ulong tx) => TxId.From(PartitionId.Transactions.MakeEntityId(tx).Value);

    public bool MoveNext<TSliceDescriptor>(TSliceDescriptor descriptor, bool useHistory = false)
        where TSliceDescriptor : ISliceDescriptor, allows ref struct
    {
        if (_index + 1 >= _datoms.Length)
            return false;
        _index++;
        return true;
    }

    // The pinned handles live as long as the process: the test datoms are tiny.
    private Ptr PtrTo(byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        return new Ptr((byte*)handle.AddrOfPinnedObject(), bytes.Length);
    }

    public KeyPrefix KeyPrefix => Current.Read<KeyPrefix>(0);
    public Ptr Current => PtrTo(_datoms[_index]);
    public Ptr ValueSpan => Current.SliceFast(KeyPrefix.Size);
    public Ptr ExtraValueSpan => default;

    public bool TryGetRetractionId(out TxId id)
    {
        id = default;
        return false;
    }

    public void Dispose() { }
}
