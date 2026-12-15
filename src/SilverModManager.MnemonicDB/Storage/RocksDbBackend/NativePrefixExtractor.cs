using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.Internals;
using Reloaded.Memory.Pointers;
using RocksDbSharp;

namespace SilverModManager.MnemonicDB.Storage.RocksDbBackend;

public static class NativePrefixExtractor
{
    private const int PrefixSize = 8;

    internal const int SlotsPerThread = 64;

    // RocksDB's slice transform returns a pointer and never frees it, so the result has to
    // outlive the call. Each thread cycles through a small ring of pinned slots instead of
    // allocating a block per key. A result stays valid for the next SlotsPerThread - 1
    // Transform calls on the same thread. RocksDB's prefix seek and MultiGet paths hold up to
    // 32 results at once; the filter builders hold one. prefix_same_as_start holds one result
    // for a whole scan, which no ring size covers, so that option must not be set.
    private sealed unsafe class PrefixRing
    {
        private readonly ulong[] _slots = GC.AllocateUninitializedArray<ulong>(SlotsPerThread, pinned: true);
        private readonly ulong* _base;
        private int _next;

        public PrefixRing()
        {
            _base = (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_slots));
        }

        public ulong* Write(ulong value)
        {
            var slot = _base + _next;
            *slot = value;
            _next = (_next + 1) & (SlotsPerThread - 1);
            return slot;
        }
    }

    [ThreadStatic]
    private static PrefixRing? t_ring;

    private static readonly IntPtr s_name = Marshal.StringToHGlobalAnsi("ExtractorV1");

    internal static unsafe ulong Pack(byte* key)
    {
        var prefix = (*((KeyPrefix*)key));
        var indexType = prefix.Index;

        // All prefix keys are in the format of
        // Index (1 byte)
        // Value (7 bytes)
        
        // Store the index type first
        var outVal = ((ulong)indexType) << 56;
        
        switch (indexType)
        {
            case IndexType.EAVTCurrent:
            case IndexType.EAVTHistory:
                // The E value is already packed in the upper 56 bits of the lower
                outVal |= prefix.Lower >> 8;
                break;
            case IndexType.AEVTCurrent:
            case IndexType.AEVTHistory:
            case IndexType.AVETCurrent:
            case IndexType.AVETHistory:
                // A value is all we need, so we just put that in the lower 16 bits
                outVal |= prefix.A.Value;
                break;
            case IndexType.VAETCurrent:
            case IndexType.VAETHistory:
                // In this case, we need to get the reference id which is stored in the value
                var eid = *((ulong*)(key + KeyPrefix.Size));
                // Now we need to pack it by removing the left-but-one byte from the ulong
                var packed = ((eid & 0xFF00000000000000) >> 8) | (eid & 0x0000FFFFFFFFFFFF);
                outVal |= packed;
                break;
            case IndexType.TxLog:
                outVal |= prefix.Upper & 0x000000FFFFFFFFFF;
                break;
        }

        return outVal;
    }

    internal static unsafe ulong* WritePrefix(byte* key) => (t_ring ??= new PrefixRing()).Write(Pack(key));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe IntPtr TransformFunc(IntPtr state, IntPtr key, UIntPtr length, UIntPtr* prefixLen)
    {
        *prefixLen = PrefixSize;
        return (IntPtr)WritePrefix((byte*)key);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte InDomain(IntPtr state, IntPtr key, UIntPtr length) => (byte)((int)length >= KeyPrefix.Size ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte InRange(IntPtr state, IntPtr key, UIntPtr length) => (byte)((int)length == PrefixSize ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DestructorFunc(IntPtr state) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static IntPtr NameFunc(IntPtr state) => ExtractorName();

    internal static IntPtr ExtractorName() => s_name;
    
    /// <summary>
    /// Get the function pointer for the method of the given name
    /// </summary>
    public static IntPtr GetNativeFnPtr(string name)
    {
        return typeof(NativePrefixExtractor).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.MethodHandle.GetFunctionPointer();
    }

    public static unsafe IntPtr MakeSliceTransform()
    {
        delegate* unmanaged[Cdecl]<IntPtr, void> destructorPtr;
        destructorPtr = &DestructorFunc;
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, UIntPtr, UIntPtr*, IntPtr> transformPtr;
        transformPtr = &TransformFunc;
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, UIntPtr, byte> inDomainPtr;
        inDomainPtr = &InDomain;
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, UIntPtr, byte> inRangePtr;
        inRangePtr = &InRange;
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr> namePtr;
        namePtr = &NameFunc;
        
        
        var ptr = Native.Instance.rocksdb_slicetransform_create(
            IntPtr.Zero,
            (IntPtr)destructorPtr,
            (IntPtr)transformPtr,
            (IntPtr)inDomainPtr,
            (IntPtr)inRangePtr,
            (IntPtr)namePtr);
        return ptr;
    }
}
