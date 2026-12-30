using System.Buffers;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using FluentAssertions;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.ValueSerializers;
using Xunit;

namespace SilverModManager.MnemonicDB.Tests;

public unsafe class MnemonicDbValueSerializerTests
{
    private static byte[] SerializeWithTag<T>(ValueTag tag, T value)
    {
        var writer = new ArrayBufferWriter<byte>();
        tag.Write(value, writer);
        return writer.WrittenSpan.ToArray();
    }

    private static int CompareViaSerializer(ValueTag tag, byte[] a, byte[] b)
    {
        fixed (byte* ptrA = a)
        fixed (byte* ptrB = b)
        {
            return tag.Compare(ptrA, a.Length, ptrB, b.Length);
        }
    }

    private static int CompareDirect<TSerializer, TValue>(byte[] a, byte[] b)
        where TSerializer : IValueSerializer<TValue>
    {
        var spanResult = TSerializer.Compare(a, b);
        int ptrResult;
        fixed (byte* ptrA = a)
        fixed (byte* ptrB = b)
        {
            ptrResult = TSerializer.Compare(ptrA, a.Length, ptrB, b.Length);
        }

        Math.Sign(spanResult).Should().Be(Math.Sign(ptrResult),
            $"{typeof(TSerializer).Name} span and pointer Compare must agree");
        return spanResult;
    }

    private static void VerifyOrderedSerializer<TSerializer, TValue>(
        ValueTag tag,
        TValue low,
        TValue mid,
        TValue high)
        where TSerializer : IValueSerializer<TValue>
    {
        TSerializer.ValueTag.Should().Be(tag);

        foreach (var value in new[] { low, mid, high })
        {
            var directWriter = new ArrayBufferWriter<byte>();
            TSerializer.Write(value, directWriter);
            var directBytes = directWriter.WrittenSpan.ToArray();

            var tagBytes = SerializeWithTag(tag, value);
            tagBytes.Should().Equal(directBytes, $"{tag} Serializer.Write must match {typeof(TSerializer).Name}.Write");

            TSerializer.Read(directBytes).Should().Be(value);
            tag.Read<TValue>(tagBytes).Should().Be(value);
        }

        var bLow = SerializeWithTag(tag, low);
        var bMid = SerializeWithTag(tag, mid);
        var bHigh = SerializeWithTag(tag, high);

        CompareDirect<TSerializer, TValue>(bLow, bLow).Should().Be(0);
        CompareDirect<TSerializer, TValue>(bMid, bMid).Should().Be(0);
        CompareDirect<TSerializer, TValue>(bLow, bMid).Should().BeLessThan(0);
        CompareDirect<TSerializer, TValue>(bMid, bLow).Should().BeGreaterThan(0);
        CompareDirect<TSerializer, TValue>(bMid, bHigh).Should().BeLessThan(0);
        CompareDirect<TSerializer, TValue>(bHigh, bMid).Should().BeGreaterThan(0);
        CompareDirect<TSerializer, TValue>(bLow, bHigh).Should().BeLessThan(0);
        CompareDirect<TSerializer, TValue>(bHigh, bLow).Should().BeGreaterThan(0);

        CompareViaSerializer(tag, bLow, bHigh).Should().BeLessThan(0);
        CompareViaSerializer(tag, bHigh, bLow).Should().BeGreaterThan(0);
        CompareViaSerializer(tag, bMid, bMid).Should().Be(0);
    }

    [Fact]
    public void AllNumericAndReferenceSerializers_RoundTripAndCompareCorrectly()
    {
        VerifyOrderedSerializer<UInt8Serializer, byte>(ValueTag.UInt8, byte.MinValue, 42, byte.MaxValue);
        VerifyOrderedSerializer<UInt16Serializer, ushort>(ValueTag.UInt16, ushort.MinValue, 1234, ushort.MaxValue);
        VerifyOrderedSerializer<UInt32Serializer, uint>(ValueTag.UInt32, uint.MinValue, 100_000u, uint.MaxValue);
        VerifyOrderedSerializer<UInt64Serializer, ulong>(ValueTag.UInt64, ulong.MinValue, 0x0102030405060708UL, ulong.MaxValue);
        VerifyOrderedSerializer<UInt128Serializer, UInt128>(ValueTag.UInt128, UInt128.MinValue, new UInt128(1, 42), UInt128.MaxValue);

        VerifyOrderedSerializer<Int16Serializer, short>(ValueTag.Int16, short.MinValue, 0, short.MaxValue);
        VerifyOrderedSerializer<Int32Serializer, int>(ValueTag.Int32, int.MinValue, 0, int.MaxValue);
        VerifyOrderedSerializer<Int64Serializer, long>(ValueTag.Int64, long.MinValue, 0, long.MaxValue);
        VerifyOrderedSerializer<Int128Serializer, Int128>(ValueTag.Int128, Int128.MinValue, Int128.Zero, Int128.MaxValue);

        VerifyOrderedSerializer<Float32Serializer, float>(ValueTag.Float32, -123.5f, 0.0f, 987.25f);
        VerifyOrderedSerializer<Float64Serializer, double>(ValueTag.Float64, -1e100, 0.0, 1e100);

        VerifyOrderedSerializer<EntityIdSerializer, EntityId>(
            ValueTag.Reference,
            EntityId.From(1),
            PartitionId.Entity.MakeEntityId(42),
            PartitionId.Entity.MakeEntityId(999));
    }

    [Fact]
    public void NullSerializer_RoundTripAndCompareReturnsZero()
    {
        NullSerializer.ValueTag.Should().Be(ValueTag.Null);

        var bytes = SerializeWithTag(ValueTag.Null, Null.Instance);
        bytes.Should().BeEmpty();
        NullSerializer.Read(bytes).Should().Be(Null.Instance);
        ValueTag.Null.Read<Null>(bytes).Should().Be(Null.Instance);

        CompareDirect<NullSerializer, Null>(bytes, bytes).Should().Be(0);
        CompareViaSerializer(ValueTag.Null, bytes, bytes).Should().Be(0);
    }

    [Fact]
    public void AsciiAndUtf8Serializers_RoundTripAndCompareCaseSensitively()
    {
        VerifyOrderedSerializer<AsciiSerializer, string>(ValueTag.Ascii, "", "Alpha", "alpha");
        VerifyOrderedSerializer<Utf8Serializer, string>(ValueTag.Utf8, "", "Alpha", "alpha");
        VerifyOrderedSerializer<Utf8Serializer, string>(ValueTag.Utf8, "Mod_A", "Mod_ä", "Mod_😀");
    }

    [Fact]
    public void Utf8InsensitiveSerializer_RoundTripCaseFoldingAndTransitivity()
    {
        VerifyOrderedSerializer<Utf8InsensitiveSerializer, string>(ValueTag.Utf8Insensitive, "", "alpha", "BETA");

        var lower = SerializeWithTag(ValueTag.Utf8Insensitive, "Data/Mods/Skyrim");
        var upper = SerializeWithTag(ValueTag.Utf8Insensitive, "DATA/MODS/SKYRIM");
        CompareDirect<Utf8InsensitiveSerializer, string>(lower, upper).Should().Be(0);
        CompareViaSerializer(ValueTag.Utf8Insensitive, lower, upper).Should().Be(0);

        // Long s ('ſ' U+017F) and ASCII punctuation must preserve transitivity through the serializer.
        var underscore = SerializeWithTag(ValueTag.Utf8Insensitive, "_");
        var asciiS = SerializeWithTag(ValueTag.Utf8Insensitive, "s");
        var longS = SerializeWithTag(ValueTag.Utf8Insensitive, "\u017F");

        CompareDirect<Utf8InsensitiveSerializer, string>(asciiS, longS).Should().Be(0);
        CompareDirect<Utf8InsensitiveSerializer, string>(underscore, asciiS).Should().BeLessThan(0);
        CompareDirect<Utf8InsensitiveSerializer, string>(underscore, longS).Should().BeLessThan(0);
        CompareDirect<Utf8InsensitiveSerializer, string>(longS, underscore).Should().BeGreaterThan(0);
    }

    [Fact]
    public void BlobSerializer_RoundTripAndLexicographicCompare()
    {
        BlobSerializer.ValueTag.Should().Be(ValueTag.Blob);

        Memory<byte> empty = Array.Empty<byte>();
        Memory<byte> low = new byte[] { 0x01, 0x02 };
        Memory<byte> high = new byte[] { 0x01, 0x03 };

        foreach (var sample in new[] { empty, low, high })
        {
            var bytes = SerializeWithTag(ValueTag.Blob, sample);
            BlobSerializer.Read(bytes).ToArray().Should().Equal(sample.ToArray());
            ValueTag.Blob.Read<Memory<byte>>(bytes).ToArray().Should().Equal(sample.ToArray());
        }

        var bEmpty = SerializeWithTag(ValueTag.Blob, empty);
        var bLow = SerializeWithTag(ValueTag.Blob, low);
        var bHigh = SerializeWithTag(ValueTag.Blob, high);

        CompareDirect<BlobSerializer, Memory<byte>>(bEmpty, bLow).Should().BeLessThan(0);
        CompareDirect<BlobSerializer, Memory<byte>>(bLow, bHigh).Should().BeLessThan(0);
        CompareDirect<BlobSerializer, Memory<byte>>(bHigh, bLow).Should().BeGreaterThan(0);
        CompareDirect<BlobSerializer, Memory<byte>>(bLow, bLow).Should().Be(0);
        CompareViaSerializer(ValueTag.Blob, bLow, bHigh).Should().BeLessThan(0);
    }

    [Fact]
    public void HashedBlobSerializer_RoundTripAndComparesByXxHash3Prefix()
    {
        HashedBlobSerializer.ValueTag.Should().Be(ValueTag.HashedBlob);

        Memory<byte> a = new byte[] { 1, 2, 3, 4, 5 };
        Memory<byte> b = new byte[] { 9, 8, 7, 6, 5 };

        var bytesA = SerializeWithTag(ValueTag.HashedBlob, a);
        var bytesB = SerializeWithTag(ValueTag.HashedBlob, b);

        bytesA.Length.Should().Be(sizeof(ulong) + a.Length);
        MemoryMarshal.Read<ulong>(bytesA).Should().Be(XxHash3.HashToUInt64(a.Span));

        HashedBlobSerializer.Read(bytesA).ToArray().Should().Equal(a.ToArray());
        ValueTag.HashedBlob.Read<Memory<byte>>(bytesA).ToArray().Should().Equal(a.ToArray());
        HashedBlobSerializer.Read(bytesB).ToArray().Should().Equal(b.ToArray());

        var expectedSign = Math.Sign(XxHash3.HashToUInt64(a.Span).CompareTo(XxHash3.HashToUInt64(b.Span)));
        Math.Sign(CompareDirect<HashedBlobSerializer, Memory<byte>>(bytesA, bytesB)).Should().Be(expectedSign);
        Math.Sign(CompareDirect<HashedBlobSerializer, Memory<byte>>(bytesB, bytesA)).Should().Be(-expectedSign);
        CompareDirect<HashedBlobSerializer, Memory<byte>>(bytesA, bytesA).Should().Be(0);
        Math.Sign(CompareViaSerializer(ValueTag.HashedBlob, bytesA, bytesB)).Should().Be(expectedSign);
    }

    [Fact]
    public void Tuple2_UShort_Utf8I_Serializer_RoundTripAndOrderedComparison()
    {
        Tuple2_UShort_Utf8I_Serializer.ValueTag.Should().Be(ValueTag.Tuple2_UShort_Utf8I);

        var t1 = ((ushort)1, "Data/Meshes");
        var t1Upper = ((ushort)1, "DATA/MESHES");
        var t2 = ((ushort)1, "data/textures");
        var t3 = ((ushort)2, "aaa");

        foreach (var tuple in new[] { t1, t1Upper, t2, t3, ((ushort)0, ""), ((ushort)7, "mod/\u017F/ä") })
        {
            var bytes = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, tuple);
            Tuple2_UShort_Utf8I_Serializer.Read(bytes).Should().Be(tuple);
            ValueTag.Tuple2_UShort_Utf8I.Read<(ushort, string)>(bytes).Should().Be(tuple);
        }

        var b1 = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, t1);
        var b1Upper = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, t1Upper);
        var b2 = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, t2);
        var b3 = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, t3);

        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(b1, b1Upper).Should().Be(0);
        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(b1, b2).Should().BeLessThan(0);
        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(b2, b1).Should().BeGreaterThan(0);
        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(b2, b3).Should().BeLessThan(0);
        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(b3, b2).Should().BeGreaterThan(0);

        // Verify transitivity with long s and underscore on Item2 when Item1 matches.
        var bUnder = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, ((ushort)5, "_"));
        var bS = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, ((ushort)5, "s"));
        var bLongS = SerializeWithTag(ValueTag.Tuple2_UShort_Utf8I, ((ushort)5, "\u017F"));

        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(bS, bLongS).Should().Be(0);
        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(bUnder, bS).Should().BeLessThan(0);
        CompareDirect<Tuple2_UShort_Utf8I_Serializer, (ushort, string)>(bUnder, bLongS).Should().BeLessThan(0);
        CompareViaSerializer(ValueTag.Tuple2_UShort_Utf8I, bUnder, bLongS).Should().BeLessThan(0);
    }

    [Fact]
    public void Tuple3_Ref_UShort_Utf8I_Serializer_RoundTripComparisonAndRemap()
    {
        Tuple3_Ref_UShort_Utf8I_Serializer.ValueTag.Should().Be(ValueTag.Tuple3_Ref_UShort_Utf8I);

        var e1 = PartitionId.Entity.MakeEntityId(10);
        var e2 = PartitionId.Entity.MakeEntityId(20);
        var remapped = PartitionId.Entity.MakeEntityId(99);

        var a = (e1, (ushort)1, "Data/Plugin.esp");
        var aUpper = (e1, (ushort)1, "DATA/PLUGIN.ESP");
        var b = (e1, (ushort)1, "data/readme.txt");
        var c = (e1, (ushort)2, "aaa");
        var d = (e2, (ushort)0, "aaa");

        foreach (var tuple in new[] { a, aUpper, b, c, d, (e1, (ushort)0, ""), (e2, (ushort)3, "ä/\u017F") })
        {
            var bytes = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, tuple);
            Tuple3_Ref_UShort_Utf8I_Serializer.Read(bytes).Should().Be(tuple);
            ValueTag.Tuple3_Ref_UShort_Utf8I.Read<(EntityId, ushort, string)>(bytes).Should().Be(tuple);
        }

        var ba = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, a);
        var baUpper = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, aUpper);
        var bb = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, b);
        var bc = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, c);
        var bd = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, d);

        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(ba, baUpper).Should().Be(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(ba, bb).Should().BeLessThan(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bb, ba).Should().BeGreaterThan(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bb, bc).Should().BeLessThan(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bc, bd).Should().BeLessThan(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bd, ba).Should().BeGreaterThan(0);

        // Verify transitivity with long s and underscore on Item3 when Item1 & Item2 match.
        var bUnder = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, (e1, (ushort)1, "_"));
        var bS = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, (e1, (ushort)1, "s"));
        var bLongS = SerializeWithTag(ValueTag.Tuple3_Ref_UShort_Utf8I, (e1, (ushort)1, "\u017F"));

        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bS, bLongS).Should().Be(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bUnder, bS).Should().BeLessThan(0);
        CompareDirect<Tuple3_Ref_UShort_Utf8I_Serializer, (EntityId, ushort, string)>(bUnder, bLongS).Should().BeLessThan(0);
        CompareViaSerializer(ValueTag.Tuple3_Ref_UShort_Utf8I, bUnder, bLongS).Should().BeLessThan(0);

        // Remap replaces only Item1 (EntityId) and leaves Item2/Item3 intact.
        var toRemap = ba.ToArray();
        ValueTag.Tuple3_Ref_UShort_Utf8I.Remap(toRemap, id => id == e1 ? remapped : id);
        Tuple3_Ref_UShort_Utf8I_Serializer.Read(toRemap).Should().Be((remapped, (ushort)1, "Data/Plugin.esp"));
    }

    [Fact]
    public void EntityIdSerializer_Remap_RewritesReferenceInPlace()
    {
        var original = PartitionId.Entity.MakeEntityId(5);
        var target = PartitionId.Entity.MakeEntityId(500);

        var bytes = SerializeWithTag(ValueTag.Reference, original);
        ValueTag.Reference.Remap(bytes, id => id == original ? target : id);

        EntityIdSerializer.Read(bytes).Should().Be(target);
    }

    [Fact]
    public void Serializer_Compare_DifferentTags_OrdersByValueTag()
    {
        var u8 = SerializeWithTag(ValueTag.UInt8, (byte)255);
        var u16 = SerializeWithTag(ValueTag.UInt16, (ushort)0);

        fixed (byte* ptrA = u8)
        fixed (byte* ptrB = u16)
        {
            Serializer.Compare(ValueTag.UInt8, ptrA, u8.Length, ValueTag.UInt16, ptrB, u16.Length)
                .Should().BeLessThan(0);
            Serializer.Compare(ValueTag.UInt16, ptrB, u16.Length, ValueTag.UInt8, ptrA, u8.Length)
                .Should().BeGreaterThan(0);
        }
    }

    [Fact]
    public void AllValueTagEnumValues_AreCoveredByTests()
    {
        ValueTag[] covered =
        [
            ValueTag.Null,
            ValueTag.UInt8,
            ValueTag.UInt16,
            ValueTag.UInt32,
            ValueTag.UInt64,
            ValueTag.UInt128,
            ValueTag.Int16,
            ValueTag.Int32,
            ValueTag.Int64,
            ValueTag.Int128,
            ValueTag.Float32,
            ValueTag.Float64,
            ValueTag.Ascii,
            ValueTag.Utf8,
            ValueTag.Utf8Insensitive,
            ValueTag.Blob,
            ValueTag.HashedBlob,
            ValueTag.Reference,
            ValueTag.Tuple3_Ref_UShort_Utf8I,
            ValueTag.Tuple2_UShort_Utf8I,
        ];

        Enum.GetValues<ValueTag>().Should().BeEquivalentTo(covered);
    }
}
