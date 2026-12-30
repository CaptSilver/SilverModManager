using System.Buffers.Binary;
using System.Text;
using NexusMods.Paths;
using static SilverModManager.Games.Bethesda.Archives.Tests.TestArchives;

namespace SilverModManager.Games.Bethesda.Archives.Tests;

public class ArchiveBoundsTests
{
    private const long ThreeGiB = 3L * 1024 * 1024 * 1024;
    private const long FourGiB = 4L * 1024 * 1024 * 1024;
    private const long FiveGiB = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// A seekable stream with an arbitrary virtual length backed by small byte overlays. Lets tests exercise
    /// multi-gigabyte archive headers and record tables without allocating gigabytes of memory.
    /// </summary>
    private sealed class SparseArchiveStream(long length, params (long Offset, byte[] Data)[] overlays) : Stream
    {
        private long _position;

        public long TotalBytesRead { get; private set; }

        public int MaxReadRequest { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(Span<byte> buffer)
        {
            MaxReadRequest = Math.Max(MaxReadRequest, buffer.Length);
            if (_position >= length || buffer.Length == 0) return 0;

            var count = (int)Math.Min(buffer.Length, length - _position);
            var slice = buffer[..count];
            slice.Clear();

            var end = _position + count;
            foreach (var (offset, data) in overlays)
            {
                var overlayEnd = offset + data.Length;
                if (overlayEnd <= _position || offset >= end) continue;

                var start = Math.Max(_position, offset);
                var stop = Math.Min(end, overlayEnd);
                var copyLength = (int)(stop - start);
                data.AsSpan((int)(start - offset), copyLength).CopyTo(slice.Slice((int)(start - _position), copyLength));
            }

            _position += count;
            TotalBytesRead += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            Position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Ba2Header(uint version, string type, uint fileCount, ulong nameTableOffset)
    {
        var header = new byte[24];
        "BTDX"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), version);
        Encoding.ASCII.GetBytes(type).CopyTo(header, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), fileCount);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), nameTableOffset);
        return header;
    }

    private static byte[] Ba2NameTable(params string[] names)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        foreach (var name in names)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            w.Write((ushort)bytes.Length);
            w.Write(bytes);
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task Tes5FolderWithOverflowingFileRecordByteLengthShouldThrowArchiveException()
    {
        var bytes = Tes5(104, FolderAndFileNames, new Tes5Entry("f", "a.bin", Pattern(4, 1), false));
        // Header file count and first folder record count both 0x10000000 so count * 16 overflows int.
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 0x10000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36 + 8), 0x10000000u);

        var act = () => BethesdaArchive.Open(new MemoryStream(bytes), CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
    }

    [Fact]
    public async Task Tes5FolderRecordBlockExceedingArrayMaxLengthShouldThrowArchiveException()
    {
        var bytes = Tes5(104, FolderAndFileNames, new Tes5Entry("f", "a.bin", Pattern(4, 1), false));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 0x10000000u); // folderCount * 16 = 4 GiB
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 0u);
        await using var stream = new SparseArchiveStream(FiveGiB, (0, bytes));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
    }

    [Fact]
    public async Task Tes5FileNameBlockExceedingArrayMaxLengthShouldThrowArchiveException()
    {
        var bytes = Tes5(104, FolderAndFileNames);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 0x80000000u); // totalFileNameLength = 2 GiB
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, bytes));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
    }

    [Fact]
    public async Task Ba2Over2GiBWithNameTableOffsetInsideRecordsShouldThrowArchiveException()
    {
        var header = Ba2Header(1, "GNRL", fileCount: 1, nameTableOffset: 24);
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, header));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public async Task Ba2Over2GiBWithValidNameTableShouldStreamNamesWithoutReadingWholeTail()
    {
        // Header (24) + one general record (36) = 60; place the name table right after the record on a 3 GiB stream.
        var header = Ba2Header(1, "GNRL", fileCount: 1, nameTableOffset: 60);
        var names = Ba2NameTable("meshes\\a.nif");
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, header), (60, names));

        await using var reader = await BethesdaArchive.Open(stream, CancellationToken.None);

        reader.Entries.Should().ContainSingle().Which.Path
            .Should().Be(RelativePath.FromUnsanitizedInput("meshes/a.nif"));
        stream.TotalBytesRead.Should().BeLessThan(128 * 1024);
        stream.MaxReadRequest.Should().BeLessThanOrEqualTo(64 * 1024);
    }

    [Fact]
    public async Task Ba2Over2GiBWithTruncatedNameEntryShouldThrowArchiveException()
    {
        var header = Ba2Header(1, "GNRL", fileCount: 1, nameTableOffset: ThreeGiB - 4);
        var truncatedName = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(truncatedName, 100);
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, header), (ThreeGiB - 4, truncatedName));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public async Task Ba2GeneralRecordBlockExceedingArrayMaxLengthShouldThrowArchiveException()
    {
        // 0x04000000 * 36 = 0x90000000 (> int.MaxValue, < 3 GiB).
        var header = Ba2Header(1, "GNRL", fileCount: 0x04000000u, nameTableOffset: 0);
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, header));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public async Task Ba2PayloadLz4WithPackedSizeAboveIntMaxShouldThrowArchiveException()
    {
        await using var stream = new SparseArchiveStream(ThreeGiB);
        await using var source = new ArchiveSource(stream, ArchiveKind.Ba2);

        var act = () => Ba2Payload.CopyTo(
            source, position: 0, packedSize: 0x80000000u, fullSize: 0x80000000u,
            lz4: true, destination: Stream.Null, what: "big.bin", CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().Be(0);
    }

    [Fact]
    public async Task Ba2PayloadLz4WithFullSizeAboveArrayMaxLengthShouldThrowArchiveException()
    {
        await using var stream = new SparseArchiveStream(ThreeGiB);
        await using var source = new ArchiveSource(stream, ArchiveKind.Ba2);
        // 8_500_000 * 255 > Array.MaxLength + 1 so the LZ4 expansion ratio check passes and the array bound runs.
        var act = () => Ba2Payload.CopyTo(
            source, position: 0, packedSize: 8_500_000u, fullSize: (uint)Array.MaxLength + 1u,
            lz4: true, destination: Stream.Null, what: "big.bin", CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().Be(0);
    }

    [Fact]
    public async Task Tes3FileTableExceedingArrayMaxLengthShouldThrowArchiveException()
    {
        var header = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), 0x100u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0xFFFFFFFFu);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x10000000u); // * 12 = 3 GiB, * 8 = 2 GiB
        await using var stream = new SparseArchiveStream(FourGiB, (0, header));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public async Task Tes3NameBlockExceedingArrayMaxLengthShouldThrowArchiveException()
    {
        var header = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), 0x100u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x90000000u); // > int.MaxValue, < 3 GiB
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1u);
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, header));

        var act = () => BethesdaArchive.Open(stream, CancellationToken.None);

        await act.Should().ThrowAsync<BethesdaArchiveException>();
        stream.TotalBytesRead.Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public async Task Ba2NameTableSpanningMultipleBufferRefillsShouldDecodeAllNames()
    {
        // Exceed the 64 KiB read buffer and include a maximum-length (65535-byte) name to exercise buffer compaction.
        var expected = Enumerable.Range(0, 1500).Select(i => $"meshes\\folder{i % 20}\\item_{i:D4}.nif")
            .Append(new string('a', ushort.MaxValue))
            .ToArray();
        var recordsEnd = 24L + (long)expected.Length * 36;
        var header = Ba2Header(1, "GNRL", fileCount: (uint)expected.Length, nameTableOffset: (ulong)recordsEnd);
        var names = Ba2NameTable(expected);
        await using var stream = new SparseArchiveStream(ThreeGiB, (0, header), (recordsEnd, names));

        await using var reader = await BethesdaArchive.Open(stream, CancellationToken.None);

        reader.Entries.Should().HaveCount(expected.Length);
        reader.Entries[0].Path.Should().Be(RelativePath.FromUnsanitizedInput("meshes/folder0/item_0000.nif"));
        reader.Entries[^1].Path.ToString().Should().Be(new string('a', ushort.MaxValue));
        stream.MaxReadRequest.Should().BeLessThanOrEqualTo(64 * 1024);
    }

    [Fact]
    public void Lz4MaximumOutputSizeAboveCodecLimitShouldThrowArchiveException()
    {
        // K4os.Compression.LZ4 returns 0 above LZ4_MAX_INPUT_SIZE (0x7E000000).
        var act = () => ArchiveCompression.Lz4MaximumOutputSize(0x7E000001);

        act.Should().Throw<BethesdaArchiveException>();
    }

    [Fact]
    public void Lz4BlockWithZeroOutputCapacityShouldThrowArchiveException()
    {
        var act = () => ArchiveCompression.Lz4Block([1, 2, 3, 4], outputCapacity: 0);

        act.Should().Throw<BethesdaArchiveException>();
    }

    [Fact]
    public void Lz4BlockWhenEncoderFailsShouldThrowArchiveException()
    {
        var incompressible = new byte[64];
        new Random(42).NextBytes(incompressible);

        var act = () => ArchiveCompression.Lz4Block(incompressible, outputCapacity: 1);

        act.Should().Throw<BethesdaArchiveException>();
    }

    [Fact]
    public void Lz4MaximumOutputSizeAtCodecLimitAndEmptyBlockShouldSucceed()
    {
        ArchiveCompression.Lz4MaximumOutputSize(0x7E000000).Should().BeGreaterThan(0);
        ArchiveCompression.Lz4Block([]).Should().BeEmpty();
    }
}
