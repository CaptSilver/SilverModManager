using System.Runtime.InteropServices;
using FluentAssertions;
using Xunit;
using SilverModManager.MnemonicDB.Storage.RocksDbBackend;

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
}
