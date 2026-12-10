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

    private static Ba2Dx10FileState Recorded(int width, int height, int mips, byte format = Bc1, params Ba2Chunk[] chunks)
        => new(3, P("textures\\t.dds"), chunks, format, (byte)mips, (ushort)width, (ushort)height, 24, 0, 1, "dds\0", 2, 0, 8);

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
}
