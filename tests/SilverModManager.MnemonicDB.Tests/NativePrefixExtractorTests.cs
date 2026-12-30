using System.Runtime.InteropServices;
using FluentAssertions;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.Internals;
using SilverModManager.MnemonicDB.Abstractions.Query;
using SilverModManager.MnemonicDB.Storage.RocksDbBackend;
using Xunit;

namespace SilverModManager.MnemonicDB.Tests;

// Every test is synchronous, so all calls run on one thread and share one ring.
public unsafe class NativePrefixExtractorTests
{
    private const int KeyLength = 24;
    private const int IndexByte = 5;

    private static byte[] Prefix(ulong* result)
    {
        var bytes = new byte[8];
        new ReadOnlySpan<byte>(result, 8).CopyTo(bytes);
        return bytes;
    }

    private static ulong* Write(byte index, byte fill)
    {
        var key = stackalloc byte[KeyLength];
        for (var i = 0; i < KeyLength; i++)
            key[i] = fill == 0 ? (byte)(0x10 + i) : fill;
        key[IndexByte] = index;
        return NativePrefixExtractor.WritePrefix(key);
    }

    // The bytes below are what the extractor has always produced. Filters stored in
    // existing databases were built from them, so a change here silently breaks reads.
    public static TheoryData<byte, byte[]> SequentialKeyPrefixes => new()
    {
        { 1, [0x10, 0x11, 0x12, 0x13, 0x14, 0x00, 0x00, 0x01] },
        { 2, [0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x02] },
        { 3, [0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x03] },
        { 4, [0x16, 0x17, 0x00, 0x00, 0x00, 0x00, 0x00, 0x04] },
        { 5, [0x16, 0x17, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05] },
        { 6, [0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x27, 0x06] },
        { 7, [0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x27, 0x07] },
        { 8, [0x16, 0x17, 0x00, 0x00, 0x00, 0x00, 0x00, 0x08] },
        { 9, [0x16, 0x17, 0x00, 0x00, 0x00, 0x00, 0x00, 0x09] },
        { 0, [0, 0, 0, 0, 0, 0, 0, 0x00] },
        { 10, [0, 0, 0, 0, 0, 0, 0, 0x0A] },
        { 255, [0, 0, 0, 0, 0, 0, 0, 0xFF] },
    };

    [Theory]
    [MemberData(nameof(SequentialKeyPrefixes))]
    public void PackedPrefixBytesForEachIndexType(byte index, byte[] expected)
    {
        Prefix(Write(index, fill: 0)).Should().Equal(expected);
    }

    // Every byte but the index byte is 0xFF, so a mask or shift that drops a bit shows up.
    public static TheoryData<byte, byte[]> SaturatedKeyPrefixes => new()
    {
        { 1, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x01] },
        { 2, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x02] },
        { 3, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x03] },
        { 4, [0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x04] },
        { 5, [0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05] },
        { 6, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x06] },
        { 7, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x07] },
        { 8, [0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x08] },
        { 9, [0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x09] },
        { 0, [0, 0, 0, 0, 0, 0, 0, 0x00] },
        { 255, [0, 0, 0, 0, 0, 0, 0, 0xFF] },
    };

    [Theory]
    [MemberData(nameof(SaturatedKeyPrefixes))]
    public void PackedPrefixBytesForSaturatedKeys(byte index, byte[] expected)
    {
        Prefix(Write(index, fill: 0xFF)).Should().Equal(expected);
    }

    [Fact]
    public void ResultsOnOneThreadStayInsideOneRing()
    {
        var addresses = new HashSet<nint>();
        for (var i = 0; i < 1000; i++)
            addresses.Add((nint)Write(2, fill: (byte)(i % 200 + 1)));

        addresses.Count.Should().BeLessThanOrEqualTo(NativePrefixExtractor.SlotsPerThread);
        (addresses.Max() - addresses.Min()).Should().BeLessThan(NativePrefixExtractor.SlotsPerThread * 8);
    }

    [Fact]
    public void TheLastSixtyFourResultsKeepTheirBytesAndTheNextCallReusesTheOldestSlot()
    {
        var results = new ulong*[NativePrefixExtractor.SlotsPerThread];
        var expected = new byte[NativePrefixExtractor.SlotsPerThread][];
        for (var i = 0; i < results.Length; i++)
        {
            results[i] = Write(2, fill: (byte)(i + 1));
            expected[i] = Prefix(results[i]);
        }

        for (var i = 0; i < results.Length; i++)
            Prefix(results[i]).Should().Equal(expected[i], $"result {i} must survive the later calls");

        var next = Write(2, fill: 0xEE);
        ((nint)next).Should().Be((nint)results[0]);
        Prefix(next).Should().Equal(0xEE, 0xEE, 0xEE, 0xEE, 0xEE, 0xEE, 0xEE, 0x02);
    }

    [Fact]
    public void TheExtractorNameIsAllocatedOnce()
    {
        var first = NativePrefixExtractor.ExtractorName();
        NativePrefixExtractor.ExtractorName().Should().Be(first);
        Marshal.PtrToStringAnsi(first).Should().Be("ExtractorV1");
    }

    [Fact]
    public void TheComparatorNameIsAllocatedOnce()
    {
        var first = NativeComparators.ComparatorName();
        NativeComparators.ComparatorName().Should().Be(first);
        Marshal.PtrToStringAnsi(first).Should().Be("GlobalCompare");
    }

    private static ulong PackKey(byte[] key)
    {
        fixed (byte* ptr = key)
            return NativePrefixExtractor.Pack(ptr);
    }

    private static byte[] BuildKey(KeyPrefix prefix, EntityId? trailingRef = null)
    {
        var key = new byte[KeyPrefix.Size + sizeof(ulong)];
        MemoryMarshal.Write(key, prefix);
        if (trailingRef is { } target)
            MemoryMarshal.Write(key.AsSpan(KeyPrefix.Size), target);
        return key;
    }

    [Theory]
    [InlineData(IndexType.VAETCurrent)]
    [InlineData(IndexType.VAETHistory)]
    public void VaetPrefix_DependsOnlyOnIndexAndReferencedEntityId(IndexType indexType)
    {
        var target = PartitionId.Entity.MakeEntityId(0x0012_3456_789A);
        var otherTargetSamePartition = PartitionId.Entity.MakeEntityId(0x0012_3456_789B);
        var otherTargetOtherPartition = PartitionId.Temp.MakeEntityId(0x0012_3456_789A);

        var datomA = BuildKey(
            new KeyPrefix(PartitionId.Entity.MakeEntityId(1), AttributeId.From(10), TxId.From(100), false, ValueTag.Reference, indexType),
            target);
        var datomB = BuildKey(
            new KeyPrefix(PartitionId.Entity.MakeEntityId(999), AttributeId.From(500), TxId.From(9999), true, ValueTag.Reference, indexType),
            target);
        var seekMin = BuildKey(
            new KeyPrefix(EntityId.MinValueNoPartition, AttributeId.Min, TxId.MinValue, false, ValueTag.Reference, indexType),
            target);
        var seekMax = BuildKey(
            new KeyPrefix(EntityId.MaxValueNoPartition, AttributeId.Max, TxId.MaxValue, true, ValueTag.Reference, indexType),
            target);

        var expectedPrefix = ((ulong)indexType << 56)
            | ((target.Value & 0xFF00000000000000UL) >> 8)
            | (target.Value & 0x0000FFFFFFFFFFFFUL);

        PackKey(datomA).Should().Be(expectedPrefix);
        PackKey(datomB).Should().Be(expectedPrefix);
        PackKey(seekMin).Should().Be(expectedPrefix);
        PackKey(seekMax).Should().Be(expectedPrefix);

        var differentValue = BuildKey(
            new KeyPrefix(PartitionId.Entity.MakeEntityId(1), AttributeId.From(10), TxId.From(100), false, ValueTag.Reference, indexType),
            otherTargetSamePartition);
        var differentPartition = BuildKey(
            new KeyPrefix(PartitionId.Entity.MakeEntityId(1), AttributeId.From(10), TxId.From(100), false, ValueTag.Reference, indexType),
            otherTargetOtherPartition);

        PackKey(differentValue).Should().NotBe(expectedPrefix);
        PackKey(differentPartition).Should().NotBe(expectedPrefix);
    }

    [Fact]
    public void VaetPrefix_ReferencesSliceBoundsMatchDatomPrefix()
    {
        var target = PartitionId.Entity.MakeEntityId(0x00AB_CDEF_0123);
        var slice = SliceDescriptor.CreateReferenceTo(target);
        var (from, to, _) = slice;

        var datom = BuildKey(
            new KeyPrefix(PartitionId.Entity.MakeEntityId(42), AttributeId.From(7), TxId.From(55), false, ValueTag.Reference, IndexType.VAETCurrent),
            target);

        var datomPrefix = PackKey(datom);
        PackKey(from.ToArray()).Should().Be(datomPrefix);
        PackKey(to.ToArray()).Should().Be(datomPrefix);

        var historyDatom = BuildKey(
            new KeyPrefix(PartitionId.Entity.MakeEntityId(42), AttributeId.From(7), TxId.From(55), false, ValueTag.Reference, IndexType.VAETHistory),
            target);
        PackKey(historyDatom).Should().NotBe(datomPrefix);
        (PackKey(historyDatom) & 0x00FF_FFFF_FFFF_FFFFUL).Should().Be(datomPrefix & 0x00FF_FFFF_FFFF_FFFFUL);
    }

    [Fact]
    public void StructuredPrefixes_ExtractPrimaryKeyComponentPerIndex()
    {
        var e1 = PartitionId.Entity.MakeEntityId(42);
        var e2 = PartitionId.Entity.MakeEntityId(43);

        // EAVT depends only on IndexType + E
        var eavt1 = BuildKey(new KeyPrefix(e1, AttributeId.From(1), TxId.From(10), false, ValueTag.UInt64, IndexType.EAVTCurrent));
        var eavt2 = BuildKey(new KeyPrefix(e1, AttributeId.From(99), TxId.From(999), true, ValueTag.Utf8, IndexType.EAVTCurrent));
        var eavtOther = BuildKey(new KeyPrefix(e2, AttributeId.From(1), TxId.From(10), false, ValueTag.UInt64, IndexType.EAVTCurrent));
        PackKey(eavt1).Should().Be(PackKey(eavt2));
        PackKey(eavt1).Should().NotBe(PackKey(eavtOther));

        // AEVT and AVET depend only on IndexType + A
        foreach (var indexType in new[] { IndexType.AEVTCurrent, IndexType.AEVTHistory, IndexType.AVETCurrent, IndexType.AVETHistory })
        {
            var a1 = BuildKey(new KeyPrefix(e1, AttributeId.From(12), TxId.From(10), false, ValueTag.UInt64, indexType));
            var a2 = BuildKey(new KeyPrefix(e2, AttributeId.From(12), TxId.From(999), true, ValueTag.Utf8, indexType));
            var aOther = BuildKey(new KeyPrefix(e1, AttributeId.From(13), TxId.From(10), false, ValueTag.UInt64, indexType));
            PackKey(a1).Should().Be(PackKey(a2));
            PackKey(a1).Should().NotBe(PackKey(aOther));
            PackKey(a1).Should().Be(((ulong)indexType << 56) | 12UL);
        }

        // TxLog depends only on IndexType + T
        var tx1 = BuildKey(new KeyPrefix(e1, AttributeId.From(1), TxId.From(77), false, ValueTag.UInt64, IndexType.TxLog));
        var tx2 = BuildKey(new KeyPrefix(e2, AttributeId.From(99), TxId.From(77), true, ValueTag.Utf8, IndexType.TxLog));
        var txOther = BuildKey(new KeyPrefix(e1, AttributeId.From(1), TxId.From(78), false, ValueTag.UInt64, IndexType.TxLog));
        PackKey(tx1).Should().Be(PackKey(tx2));
        PackKey(tx1).Should().NotBe(PackKey(txOther));
    }
}
