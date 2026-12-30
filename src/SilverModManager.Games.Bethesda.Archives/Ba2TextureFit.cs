namespace SilverModManager.Games.Bethesda.Archives;

/// <summary>
/// A texture's bytes matched to the entry that will hold them. A BA2 texture entry records the size, mip count, format
/// and chunk layout of the pixel data it stores, so bytes that are not the texture the entry was recorded for need an
/// entry of their own.
/// </summary>
public sealed class Ba2TextureFit : IAsyncDisposable
{
    private Ba2TextureFit(Ba2Dx10FileState state, Stream data, string? difference)
    {
        State = state;
        Data = data;
        Difference = difference;
    }

    /// <summary>The entry to add <see cref="Data"/> under: the recorded one when it describes the texture, otherwise one read from the texture.</summary>
    public Ba2Dx10FileState State { get; }

    /// <summary>The texture, laid out as the builder reads it. Disposing it disposes the stream <see cref="Fit"/> was given.</summary>
    public Stream Data { get; }

    /// <summary>What the recorded entry gets wrong about the texture; null when it describes it.</summary>
    public string? Difference { get; }

    public bool AsRecorded => Difference is null;

    public ValueTask DisposeAsync() => Data.DisposeAsync();

    /// <summary>
    /// <paramref name="data"/> must be a DDS file in a seekable stream, positioned at its start. The texture is stored as a
    /// single chunk of all its mips, whichever way the recorded entry split them.
    /// </summary>
    /// <exception cref="BethesdaArchiveException">The bytes cannot be held by a BA2 texture entry; the message says why.</exception>
    public static async Task<Ba2TextureFit> Fit(Ba2Dx10FileState recorded, Stream data, CancellationToken cancellationToken)
    {
        if (!data.CanSeek) throw new BethesdaArchiveException($"{recorded.Path}: a texture has to be in a seekable stream to be matched to its entry");

        var head = new byte[(int)Math.Min(148, data.Length)];
        await data.ReadExactlyAsync(head, cancellationToken);
        if (!DdsHeader.TryDescribe(head, data.Length, out var described, out var problem))
            throw new BethesdaArchiveException($"{recorded.Path} cannot be stored as a BA2 texture: {problem}");

        var builtHeader = DdsHeader.Build(described.Width, described.Height, described.MipLevels, described.DxgiFormat, described.IsCubeMap);
        var asRecorded = recorded.Width == described.Width && recorded.Height == described.Height
            && recorded.NumMips == described.MipLevels && recorded.PixelFormat == described.DxgiFormat
            && (recorded.IsCubeMap == 1) == described.IsCubeMap && builtHeader.Length == described.DataOffset;
        if (asRecorded)
        {
            data.Position = 0;
            return new Ba2TextureFit(recorded, data, null);
        }

        var pixelBytes = data.Length - described.DataOffset;
        if (pixelBytes is <= 0 or > uint.MaxValue)
            throw new BethesdaArchiveException($"{recorded.Path} cannot be stored as a BA2 texture: it holds {Math.Max(0, pixelBytes)} bytes of pixel data");

        // Compression and alignment follow what the list recorded for the entry, so the entry looks like its neighbours.
        var model = recorded.Chunks.Length > 0 ? recorded.Chunks[0] : new Ba2Chunk(true, 0xBAADF00D, 0, 0, 0);
        var chunk = model with { StartMip = 0, EndMip = (ushort)(described.MipLevels - 1), FullSz = (uint)pixelBytes };
        var state = recorded with
        {
            Chunks = [chunk],
            Width = (ushort)described.Width,
            Height = (ushort)described.Height,
            NumMips = (byte)described.MipLevels,
            PixelFormat = (byte)described.DxgiFormat,
            IsCubeMap = (byte)(described.IsCubeMap ? 1 : 0),
        };
        data.Position = described.DataOffset;
        var difference = FormatDifference(recorded, described, builtHeader.Length);
        return new Ba2TextureFit(state, new PrefixedStream(builtHeader, data), difference);
    }

    private static string FormatDifference(Ba2Dx10FileState recorded, DdsHeader.Description described, int builtHeaderLength)
    {
        var recordedKind = recorded.IsCubeMap == 1 ? "cube map" : "2D";
        var describedKind = described.IsCubeMap ? "cube map" : "2D";
        var describedDetail = builtHeaderLength == described.DataOffset
            ? describedKind
            : $"{describedKind}, {described.DataOffset}-byte header instead of {builtHeaderLength}-byte";
        return $"the archive records {recorded.Width}x{recorded.Height} with {recorded.NumMips} mip(s) in DXGI format {recorded.PixelFormat} ({recordedKind}), " +
            $"the texture is {described.Width}x{described.Height} with {described.MipLevels} mip(s) in DXGI format {described.DxgiFormat} ({describedDetail})";
    }
}
