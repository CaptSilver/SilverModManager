using System.Buffers.Binary;
using NexusMods.Paths;
using static SilverModManager.Games.Bethesda.Archives.Tests.TestArchives;

namespace SilverModManager.Games.Bethesda.Archives.Tests;

public class Ba2TextureFitTests : IDisposable
{
    private const byte Bc1 = 71;

    private readonly TemporaryFileManager _temp = new(
        FileSystem.Shared,
        FileSystem.Shared.FromUnsanitizedFullPath(TestScratch.Combine($"Bethesda.Archives.Tests-{Guid.NewGuid()}")));

    public void Dispose() => _temp.Dispose();

    private static RelativePath P(string path) => RelativePath.FromUnsanitizedInput(path);

    private static Ba2Dx10FileState Recorded(int width, int height, int mips, byte format = Bc1, byte isCubeMap = 0, params Ba2Chunk[] chunks)
        => new(3, P("textures\\t.dds"), chunks, format, (byte)mips, (ushort)width, (ushort)height, 24, 0, 1, "dds\0", 2, isCubeMap, 8);

    private static Ba2Dx10FileState Recorded(int width, int height, int mips, byte format, params Ba2Chunk[] chunks)
        => Recorded(width, height, mips, format, isCubeMap: 0, chunks);

    private static byte[] Dds(int width, int height, int mips, byte format, int pixelBytes, bool dx10Header = false)
    {
        var header = DdsHeader.Build(width, height, mips, format, isCubeMap: false);
        if (dx10Header)
        {
            // The same texture spelled with a DX10 extension header, as some tools write BC1.
            header = DdsHeader.Build(width, height, mips, 98, isCubeMap: false);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(128), format);
        }

        return [.. header, .. Pattern(pixelBytes, 9)];
    }

    private static async Task<byte[]> ReadAll(Stream stream)
    {
        await using var _ = stream;
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    [Fact]
    public async Task ATextureThatMatchesItsEntryIsPassedThroughUnchanged()
    {
        var dds = Dds(8, 8, 1, Bc1, 32);
        var recorded = Recorded(8, 8, 1, Bc1, new Ba2Chunk(true, 7, 0, 0, 32));

        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(dds), CancellationToken.None);

        fit.AsRecorded.Should().BeTrue();
        fit.Difference.Should().BeNull();
        fit.State.Should().BeSameAs(recorded);
        (await ReadAll(fit.Data)).Should().Equal(dds);
    }

    [Fact]
    public async Task ATextureOfAnotherSizeGetsAnEntryWithItsOwnSizeMipsFormatAndOneChunk()
    {
        // 16x16 BC1 with two mips: 128 + 32 bytes of pixels.
        var dds = Dds(16, 16, 2, Bc1, 160);
        var recorded = Recorded(4, 4, 1, 98, new Ba2Chunk(false, 5, 0, 0, 16));

        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(dds), CancellationToken.None);

        fit.AsRecorded.Should().BeFalse();
        fit.Difference.Should().Contain("4x4").And.Contain("16x16");
        var state = fit.State;
        (state.Width, state.Height, state.NumMips, state.PixelFormat, state.IsCubeMap).Should().Be(((ushort)16, (ushort)16, (byte)2, Bc1, (byte)0));
        state.Chunks.Should().Equal(new Ba2Chunk(false, 5, EndMip: 1, StartMip: 0, FullSz: 160));
        state.Path.Should().Be(recorded.Path);
        state.Index.Should().Be(recorded.Index);
        state.NameHash.Should().Be(recorded.NameHash);
        (await ReadAll(fit.Data)).Should().Equal(dds);
    }

    [Fact]
    public async Task ADx10HeaderThatTheBuilderWouldWriteAsLegacyIsRewrittenSoTheHeaderLengthMatches()
    {
        var dds = Dds(8, 8, 1, Bc1, 32, dx10Header: true);
        dds.Length.Should().Be(148 + 32);
        var recorded = Recorded(8, 8, 1, Bc1, new Ba2Chunk(true, 0, 0, 0, 32));

        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(dds), CancellationToken.None);

        fit.AsRecorded.Should().BeFalse();
        fit.Difference.Should().Contain("148-byte").And.Contain("128-byte");
        var bytes = await ReadAll(fit.Data);
        bytes.Should().Equal([.. DdsHeader.Build(8, 8, 1, Bc1, false), .. dds.AsSpan(148).ToArray()]);
        fit.State.Chunks.Should().ContainSingle().Which.FullSz.Should().Be(32);
    }

    [Fact]
    public async Task ARewrittenTextureBuildsIntoAnArchiveThatReadsBackWithItsOwnPixels()
    {
        var dds = Dds(16, 16, 2, Bc1, 160);
        var recorded = Recorded(4, 4, 1, 98, new Ba2Chunk(false, Align: 0xBAADF00D, 0, 0, 16));
        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(dds), CancellationToken.None);

        await using var builder = BethesdaArchiveBuilder.Create(new Ba2ArchiveState(true, Ba2EntryType.Dx10, "BTDX", 1, 0, 0, 0), _temp);
        await builder.AddFile(fit.State, fit.Data, CancellationToken.None);
        var archive = new MemoryStream();
        await builder.Build(archive, CancellationToken.None);

        await using var reader = await BethesdaArchive.Open(new MemoryStream(archive.ToArray()), CancellationToken.None);
        var extracted = new MemoryStream();
        await reader.Entries.Should().ContainSingle().Subject.CopyToAsync(extracted, CancellationToken.None);
        extracted.ToArray().Should().Equal(dds);
    }

    [Fact]
    public async Task AnEntryWithNoChunksStillGetsOneForATextureOfAnotherSize()
    {
        var dds = Dds(8, 8, 1, Bc1, 32);

        await using var fit = await Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(dds), CancellationToken.None);

        fit.State.Chunks.Should().ContainSingle().Which.Should().Be(new Ba2Chunk(true, 0xBAADF00D, 0, 0, 32));
    }

    [Fact]
    public async Task AFileThatIsNotADdsCannotBeFitted()
    {
        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(Pattern(300, 3)), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain("textures").And.Contain("DDS header");
    }

    [Fact]
    public async Task ATextureWithNoPixelDataCannotBeFitted()
    {
        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(Dds(8, 8, 1, Bc1, 0)), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain("0 bytes of pixel data");
    }

    [Theory]
    [InlineData(0x200000u, "3D texture")]
    [InlineData(0x200u, "missing faces")]
    public async Task ALegacyVolumeOrIncompleteCubeMapCannotBeFitted(uint caps2, string reason)
    {
        var dds = Dds(8, 8, 1, Bc1, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(112), caps2);

        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(dds), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain(reason);
    }

    [Fact]
    public async Task ADx10TextureArrayCannotBeFitted()
    {
        var dds = Dds(8, 8, 1, Bc1, 32, dx10Header: true);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(140), 4);

        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(dds), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain("array size 4");
    }

    [Fact]
    public async Task APixelFormatWithNoDxgiEquivalentCannotBeFitted()
    {
        var dds = Dds(8, 8, 1, Bc1, 32);
        "ZZZZ"u8.CopyTo(dds.AsSpan(84));

        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(dds), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain("no DXGI equivalent");
    }

    [Fact]
    public async Task ATextureTooLargeForARecordCannotBeFitted()
    {
        var dds = Dds(8, 8, 1, Bc1, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16), 70000);

        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new MemoryStream(dds), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain("70000");
    }

    [Fact]
    public async Task AStreamThatCannotSeekCannotBeFitted()
    {
        var act = () => Ba2TextureFit.Fit(Recorded(4, 4, 1), new PrefixedStream([], new MemoryStream()), CancellationToken.None);

        (await act.Should().ThrowAsync<BethesdaArchiveException>()).Which.Message.Should().Contain("seekable");
    }

    [Fact]
    public async Task ABa2ExtractedLegacyCubeMapMatchesItsRecordedEntryAndPreservesAllSixFaces()
    {
        // 8x8 BC1 with 2 mips: 32 + 8 = 40 bytes per face, 240 bytes across six faces, split across two chunks.
        var firstChunk = Pattern(120, 11);
        var secondChunk = Pattern(120, 12);
        var archiveBytes = Ba2Dx10(1, 0,
            new Ba2Texture("textures\\cubemaps\\env.dds", 8, 8, 2, Bc1, (firstChunk, true), (secondChunk, false)) { IsCubeMap = true });

        await using var reader = await BethesdaArchive.Open(new MemoryStream(archiveBytes), CancellationToken.None);
        var entry = reader.Entries.Should().ContainSingle().Subject;
        var recorded = entry.State.Should().BeOfType<Ba2Dx10FileState>().Subject;
        recorded.IsCubeMap.Should().Be(1);

        var extractedStream = new MemoryStream();
        await entry.CopyToAsync(extractedStream, CancellationToken.None);
        var extracted = extractedStream.ToArray();
        // Hash-compatibility constraint: legacy DDS headers extracted from a BA2 leave dwCaps2 zero.
        BinaryPrimitives.ReadUInt32LittleEndian(extracted.AsSpan(112)).Should().Be(0u);

        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(extracted), CancellationToken.None);

        fit.AsRecorded.Should().BeTrue();
        fit.Difference.Should().BeNull();
        fit.State.Should().BeSameAs(recorded);
        fit.State.IsCubeMap.Should().Be(1);
        fit.State.Chunks.Should().HaveCount(2);
        (await ReadAll(fit.Data)).Should().Equal(extracted);
    }

    [Theory]
    [InlineData((byte)71, 40)]  // BC1: 8x8 (32) + 4x4 (8)
    [InlineData((byte)77, 80)]  // BC3: 8x8 (64) + 4x4 (16)
    [InlineData((byte)83, 80)]  // BC5U: 8x8 (64) + 4x4 (16)
    [InlineData((byte)28, 320)] // R8G8B8A8: 8x8 (256) + 4x4 (64)
    public async Task ABa2ExtractedLegacyCubeMapKeepsItsCubeMapFlagWhenRewritten(byte format, int faceBytes)
    {
        var dds = Dds(8, 8, 2, format, 6 * faceBytes);
        BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(112)).Should().Be(0u);
        var recorded = Recorded(4, 4, 1, 98, isCubeMap: 1, new Ba2Chunk(true, 0, 0, 0, 6 * 16));

        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(dds), CancellationToken.None);

        fit.AsRecorded.Should().BeFalse();
        fit.State.IsCubeMap.Should().Be(1);
        fit.State.Chunks.Should().ContainSingle().Which.FullSz.Should().Be((uint)(6 * faceBytes));
    }

    [Fact]
    public async Task ACubeMapMismatchReportsBothSidesInTheDifference()
    {
        var twoD = Dds(8, 8, 1, Bc1, 32);
        var recordedCube = Recorded(8, 8, 1, Bc1, isCubeMap: 1, new Ba2Chunk(true, 0, 0, 0, 192));

        await using var twoDFit = await Ba2TextureFit.Fit(recordedCube, new MemoryStream(twoD), CancellationToken.None);

        twoDFit.AsRecorded.Should().BeFalse();
        twoDFit.State.IsCubeMap.Should().Be(0);
        twoDFit.Difference.Should().Contain("cube map").And.Contain("2D");

        var legacyCube = Dds(8, 8, 1, Bc1, 6 * 32);
        var recorded2D = Recorded(8, 8, 1, Bc1, isCubeMap: 0, new Ba2Chunk(true, 0, 0, 0, 32));

        await using var cubeFit = await Ba2TextureFit.Fit(recorded2D, new MemoryStream(legacyCube), CancellationToken.None);

        cubeFit.AsRecorded.Should().BeFalse();
        cubeFit.State.IsCubeMap.Should().Be(1);
        cubeFit.Difference.Should().Contain("2D").And.Contain("cube map");
    }

    [Fact]
    public async Task ANonSquareLegacyTextureWithSixTimesPayloadIsNotTreatedAsACubeMap()
    {
        // 16x8 BC1 is 64 bytes per face; six times that in a non-square texture must stay 2D.
        var dds = Dds(16, 8, 1, Bc1, 6 * 64);
        var recorded = Recorded(16, 8, 1, Bc1, isCubeMap: 0, new Ba2Chunk(true, 0, 0, 0, 6 * 64));

        await using var fit = await Ba2TextureFit.Fit(recorded, new MemoryStream(dds), CancellationToken.None);

        fit.AsRecorded.Should().BeTrue();
        fit.State.IsCubeMap.Should().Be(0);
    }
}
