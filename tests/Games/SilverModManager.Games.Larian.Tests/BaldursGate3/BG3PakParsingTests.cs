using System.Text;
using FluentAssertions;
using SilverModManager.Games.Larian.Engine.Utils.LsxXmlParsing;
using SilverModManager.Games.Larian.Engine.Utils.PakParsing;
using NexusMods.Paths;

namespace SilverModManager.Games.Larian.Tests.BaldursGate3;

public class BG3PakParsingTests
{
    private readonly IFileSystem _fs;

    public BG3PakParsingTests(IFileSystem fs)
    {
        _fs = fs;
    }

    [Theory]
    [InlineData("AllItems.pak")]
    [InlineData("dnd5rbardcollegeofswordshomebr-hu6v.pak")]
    [InlineData("MoreSpellSlotsAndFeats.pak")]
    [InlineData("Waypoint Inside Emerald Grove.pak")]
    [InlineData("Carry Weight Increased 9000 - X900.pak")]
    [InlineData("MetamagicExtendedQuickenedSP2.pak")]
    public async Task ParsePakMeta_ShouldParseCorrectly(string pakFilePath)
    {
        var fullPath = _fs.GetKnownPath(KnownPath.EntryDirectory).Combine("BaldursGate3/Resources/PakFiles/" + pakFilePath);
        await using var pakFileStream = File.OpenRead(fullPath.ToString());
        var metaFileData = PakFileParser.ParsePakMeta(pakFileStream).MetaFileData;
        var sb = new StringBuilder();
        
        sb.AppendLine("ModuleShortDesc:");
        sb.Append(LsxXmlFormat.SerializeModuleShortDesc(metaFileData.ModuleShortDesc));
        sb.AppendLineN();
        var semanticVersion = metaFileData.ModuleShortDesc.SemanticVersion;
        sb.AppendLine($"Version: {semanticVersion.Major}.{semanticVersion.Minor}.{semanticVersion.Patch}.{semanticVersion.Build}");
        
        foreach (var dependency in metaFileData.Dependencies)
        {
            sb.AppendLine("Dependency:");
            sb.Append(LsxXmlFormat.SerializeModuleShortDesc(dependency));
            sb.AppendLineN();
            var ver = dependency.SemanticVersion;
            sb.AppendLine($"SemanticVersion: {ver.Major}.{ver.Minor}.{ver.Patch}.{ver.Build}");
        }
        await Verify(sb.ToString()).UseParameters(pakFilePath);
    }
    
    [Fact]
    public async Task ParsePakMeta_ShouldThrowOnBadPak()
    {
        var fullPath = _fs.GetKnownPath(KnownPath.EntryDirectory).Combine("BaldursGate3/Resources/PakFiles/malformed.pak");
        await using var pakFileStream = File.OpenRead(fullPath.ToString());
        {
            var act = () => PakFileParser.ParsePakMeta(pakFileStream);
            act.Should().Throw<InvalidDataException>();
        }
    }

    private const string Uuid = "5b3c4b7e-8d6a-4f0e-9f5d-2f1d6b0c9a11";

    private static string Meta(string? type = null)
        => SyntheticPak.MetaLsx("X", "Some Mod", Uuid, SyntheticPak.Version(1), "0", type);

    [Theory]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(13)]
    public void ReadsTheMetaLsxOfALegacyPak(int version)
    {
        var pak = SyntheticPak.Build(version, ("Mods/X/meta.lsx", Meta()));

        var meta = PakFileParser.ParsePakMeta(new MemoryStream(pak)).MetaFileData;

        meta.ModuleShortDesc.Uuid.Should().Be(Uuid);
        meta.ModuleShortDesc.Name.Should().Be("Some Mod");
    }

    [Fact]
    public void AV13PakWhoseBodyStartsWithTheSignatureIsReadFromTheTrailer()
    {
        // The first entry's stored bytes begin with "LSPK" and a plausible version, as a nested pak would.
        var pak = SyntheticPak.Build(13,
            ("Mods/X/nested.bin", "LSPK\u0012\0\0\0"),
            ("Mods/X/meta.lsx", Meta()));

        PakFileParser.ParsePakMeta(new MemoryStream(pak)).MetaFileData.ModuleShortDesc.Uuid.Should().Be(Uuid);
    }

    [Fact]
    public void DataOffsetStillLocatesPartZeroEntriesNextToAPartOneEntry()
    {
        var pak = SyntheticPak.Build(10, ("Mods/X/meta.lsx", Meta()), ("Mods/X/other.txt", "x"));
        var inPartOne = SyntheticPak.WithArchivePart(pak, "Mods/X/other.txt", 1);

        // The part-0 meta.lsx still resolves, which it only does when DataOffset was added to its offset.
        PakFileParser.ParsePakMeta(new MemoryStream(inPartOne)).MetaFileData.ModuleShortDesc.Uuid.Should().Be(Uuid);
    }

    [Fact]
    public void AnEntryInAnotherPartIsRefusedByName()
    {
        var pak = SyntheticPak.WithArchivePart(SyntheticPak.Build(10, ("Mods/X/meta.lsx", Meta())), "Mods/X/meta.lsx", 1);

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>()
            .WithMessage("Mods/X/meta.lsx is stored in part 1 of a multi-part package, which is not supported");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    public void AMultiPartEntryIsRefusedInEveryFileEntryLayout(int version)
    {
        var pak = SyntheticPak.WithArchivePart(SyntheticPak.Build(version, ("Mods/X/meta.lsx", Meta())), "Mods/X/meta.lsx", 2);

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>().WithMessage("*part 2 of a multi-part package*");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(13)]
    [InlineData(18)]
    public void ASolidPakIsRefusedAtTheHeader(int version)
    {
        var pak = SyntheticPak.WithSolidFlag(SyntheticPak.Build(version, ("Mods/X/meta.lsx", Meta())));

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>().WithMessage("solid packages are not supported");
    }

    // A foreign file whose first Int32 happens to be 7, or a damaged legacy header, must fail as a bad pak
    // (the error every caller catches), not as an overflow or a table allocation sized from garbage.
    [Theory]
    [InlineData(7, 17, 0x7FFFFFFFu)]   // FileEntry7 count, end of the bare header
    [InlineData(10, 20, 0x7FFFFFFFu)]  // FileEntry10 count, end of the v10 header
    [InlineData(10, 20, 1_000_000u)]   // a count whose table fits in an int but not in the file
    [InlineData(13, -32, 0u)]          // v13 FileListSize, smaller than its own entry count
    [InlineData(13, -32, 0x7FFFFFF0u)] // v13 FileListSize, past the end of the file
    public void ALegacyFileTableLargerThanThePakIsRefused(int version, int fieldOffset, uint value)
    {
        var pak = SyntheticPak.Build(version, ("Mods/X/meta.lsx", Meta()));
        BitConverter.GetBytes(value).CopyTo(pak, fieldOffset >= 0 ? fieldOffset : pak.Length + fieldOffset);

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>().WithMessage("*file table*");
    }

    [Fact]
    public void TheModuleTypeIsRead()
    {
        var pak = SyntheticPak.Build(("Mods/X/meta.lsx", Meta("Adventure")));

        PakFileParser.ParsePakMeta(new MemoryStream(pak)).MetaFileData.ModuleShortDesc.Type.Should().Be("Adventure");
    }

    [Fact]
    public void EveryKnownExtenderConfigIsReturnedByName()
    {
        var pak = SyntheticPak.Build(
            ("Mods/X/meta.lsx", Meta()),
            ("Mods/X/ScriptExtender/Config.json", "{\"RequiredVersion\": 9}"),
            ("Mods/X/OsiToolsConfig.json", "{\"RequiredVersion\": 55}"));

        var meta = PakFileParser.ParsePakMeta(new MemoryStream(pak));

        meta.ScriptExtenderConfigs.Keys.Should().BeEquivalentTo("ScriptExtender/Config.json", "OsiToolsConfig.json");
        meta.ScriptExtenderConfigs["ScriptExtender/Config.json"].SeRequiredVersion.Should().Be(9);
        meta.ScriptExtenderConfigs["OsiToolsConfig.json"].SeRequiredVersion.Should().Be(55);
        meta.ScriptExtenderConfigMetadata.Value.SeRequiredVersion.Should().Be(9);
    }

    [Fact]
    public void APakWithoutExtenderConfigHasNoneInTheMap()
    {
        var meta = PakFileParser.ParsePakMeta(new MemoryStream(SyntheticPak.Build(("Mods/X/meta.lsx", Meta()))));

        meta.ScriptExtenderConfigs.Should().BeEmpty();
        meta.ScriptExtenderConfigMetadata.HasValue.Should().BeFalse();
    }

    [Fact]
    public void TruncatedV16HeaderThrowsInvalidDataException()
    {
        var truncated = new byte[8];
        Encoding.ASCII.GetBytes("LSPK").CopyTo(truncated, 0);
        BitConverter.GetBytes(16u).CopyTo(truncated, 4);

        var parseMeta = () => PakFileParser.ParsePakMeta(new MemoryStream(truncated));
        var parseModules = () => PakFileParser.ParseModules(new MemoryStream(truncated));

        parseMeta.Should().Throw<InvalidDataException>();
        parseModules.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void MalformedMetaLsxXmlThrowsInvalidDataException()
    {
        var pak = SyntheticPak.Build(18, ("Mods/X/meta.lsx", "<save><unclosed>"));

        var parseMeta = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));
        var parseModules = () => PakFileParser.ParseModules(new MemoryStream(pak));

        parseMeta.Should().Throw<InvalidDataException>();
        parseModules.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData(16, -1, null)]
    [InlineData(16, int.MaxValue, null)]
    [InlineData(16, null, -1)]
    [InlineData(18, -1, null)]
    [InlineData(18, int.MaxValue, null)]
    [InlineData(18, null, -1)]
    public void ModernFileTableInvalidHeaderCountsAreRefused(int version, int? numOfFiles, int? compressedSize)
    {
        var pak = SyntheticPak.WithFileTableHeader(
            SyntheticPak.Build(version, ("Mods/X/meta.lsx", Meta())),
            numOfFiles: numOfFiles,
            compressedSize: compressedSize);

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData(16)]
    [InlineData(18)]
    public void ModernFileTableCompressedSizePastEofIsRefused(int version)
    {
        var validPak = SyntheticPak.Build(version, ("Mods/X/meta.lsx", Meta()));
        var tableOffset = (int)BitConverter.ToUInt64(validPak, 8);
        var actualCompressedSize = BitConverter.ToInt32(validPak, tableOffset + 4);
        var pak = SyntheticPak.WithFileTableHeader(validPak, compressedSize: actualCompressedSize + 512);

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>().WithMessage("*file table*");
    }

    [Fact]
    public void V18EntryWithOversizedSizeOnDiskIsRefused()
    {
        var pakNegativeAsInt = SyntheticPak.BuildWithEntrySizes(18, "Mods/X/meta.lsx", Meta(), sizeOnDisk: 0x80000000u, uncompressedSize: 1024);
        var pakPastEof = SyntheticPak.BuildWithEntrySizes(18, "Mods/X/meta.lsx", Meta(), sizeOnDisk: 100_000u, uncompressedSize: 1024);

        var actNegative = () => PakFileParser.ParsePakMeta(new MemoryStream(pakNegativeAsInt));
        var actPastEof = () => PakFileParser.ParsePakMeta(new MemoryStream(pakPastEof));

        actNegative.Should().Throw<InvalidDataException>();
        actPastEof.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void V18EntryWithOversizedUncompressedSizeIsRefused()
    {
        var meta = Meta();
        var uncompressedBytes = Encoding.UTF8.GetBytes(meta);
        var storedPak = SyntheticPak.BuildWithEntrySizes(
            18, "Mods/X/meta.lsx", meta,
            sizeOnDisk: (ulong)uncompressedBytes.Length,
            uncompressedSize: 0xFFFFFFFFu,
            compression: LspkPackageFormat.CompressionFlags.MethodNone);
        var compressedPak = SyntheticPak.BuildWithEntrySizes(
            18, "Mods/X/meta.lsx", meta,
            sizeOnDisk: 16,
            uncompressedSize: 0xFFFFFFFFu,
            compression: LspkPackageFormat.CompressionFlags.MethodZlib);

        var actStored = () => PakFileParser.ParsePakMeta(new MemoryStream(storedPak));
        var actCompressed = () => PakFileParser.ParsePakMeta(new MemoryStream(compressedPak));

        actStored.Should().Throw<InvalidDataException>();
        actCompressed.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void V16EntryWithOversizedSizeOnDiskOrUncompressedSizeIsRefused()
    {
        var meta = Meta();
        var uncompressedBytes = Encoding.UTF8.GetBytes(meta);
        var hugeDisk = SyntheticPak.BuildWithEntrySizes(
            16, "Mods/X/meta.lsx", meta,
            sizeOnDisk: ulong.MaxValue,
            uncompressedSize: (ulong)uncompressedBytes.Length);
        var hugeUncompressed = SyntheticPak.BuildWithEntrySizes(
            16, "Mods/X/meta.lsx", meta,
            sizeOnDisk: 16,
            uncompressedSize: 1UL << 40,
            compression: LspkPackageFormat.CompressionFlags.MethodZlib);

        var actDisk = () => PakFileParser.ParsePakMeta(new MemoryStream(hugeDisk));
        var actUncompressed = () => PakFileParser.ParsePakMeta(new MemoryStream(hugeUncompressed));

        actDisk.Should().Throw<InvalidDataException>();
        actUncompressed.Should().Throw<InvalidDataException>();
    }

    private static string LargeMeta(int dependencyCount)
    {
        var deps = Enumerable.Range(0, dependencyCount)
            .Select(i => new SyntheticPak.Dependency(
                $"DependencyModule_{i:D4}_{Guid.NewGuid():N}",
                new Guid(i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1).ToString(),
                SyntheticPak.Version(1, (ulong)(i % 10), (ulong)(i % 100))))
            .ToArray();
        return SyntheticPak.MetaLsx("LargeMod", "Large Mod", Uuid, SyntheticPak.Version(1), deps);
    }

    [Theory]
    [InlineData(LspkPackageFormat.CompressionFlags.MethodZlib, 200)]
    [InlineData(LspkPackageFormat.CompressionFlags.MethodZstd, 800)]
    public void MultiBufferCompressedMetaLsxIsExtractedCompletely(LspkPackageFormat.CompressionFlags compression, int dependencyCount)
    {
        var metaXml = LargeMeta(dependencyCount);
        var pak = SyntheticPak.BuildCompressed(18, compression, ("Mods/LargeMod/meta.lsx", metaXml));

        var parsed = PakFileParser.ParsePakMeta(new ChunkedReadStream(pak, maxChunkSize: 7));

        parsed.MetaFileData.ModuleShortDesc.Uuid.Should().Be(Uuid);
        parsed.MetaFileData.Dependencies.Should().HaveCount(dependencyCount);
    }

    [Theory]
    [InlineData(LspkPackageFormat.CompressionFlags.MethodZlib)]
    [InlineData(LspkPackageFormat.CompressionFlags.MethodZstd)]
    public void TruncatedCompressedEntryThrowsInvalidDataException(LspkPackageFormat.CompressionFlags compression)
    {
        var meta = Meta();
        // Build an entry whose compressed bytes decode to fewer bytes than UncompressedSize claims.
        var compressedBytes = compression == LspkPackageFormat.CompressionFlags.MethodZlib
            ? CompressZlib(Encoding.UTF8.GetBytes(meta))
            : CompressZstd(Encoding.UTF8.GetBytes(meta));
        var pak = SyntheticPak.BuildWithEntrySizes(
            18, "Mods/X/meta.lsx", meta,
            sizeOnDisk: (ulong)compressedBytes.Length,
            uncompressedSize: (ulong)Encoding.UTF8.GetByteCount(meta) + 128,
            compression: compression);

        var act = () => PakFileParser.ParsePakMeta(new MemoryStream(pak));

        act.Should().Throw<InvalidDataException>();
    }

    private static byte[] CompressZlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    private static byte[] CompressZstd(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZstdSharp.CompressionStream(ms, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, maxChunkSize));
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
