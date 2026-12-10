using DynamicData;
using SilverModManager.Sdk.Loadouts.Install;
using SilverModManager.Sdk.Hashes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Games.Bethesda.Archives;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Sdk.Library;
using SilverModManager.Wabbajack.Acquire;
using SilverModManager.Wabbajack.Format;
using SilverModManager.Wabbajack.Install;
using SilverModManager.Wabbajack.Models;

namespace SilverModManager.Wabbajack.Tests.Install;

public class InstallModlistBsaTests(ITestOutputHelper helper) : InstallTestBase<InstallModlistBsaTests>(helper)
{
    private static readonly InstallOptions Defaults = new(false, new HashSet<RelativePath>());

    private static async Task<Dictionary<string, byte[]>> MembersOf(byte[] archive)
    {
        await using var reader = await BethesdaArchive.Open(new MemoryStream(archive), CancellationToken.None);
        var members = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in reader.Entries)
        {
            using var copy = new MemoryStream();
            await entry.CopyToAsync(copy, CancellationToken.None);
            members[entry.Path.ToString().Replace('\\', '/')] = copy.ToArray();
        }
        return members;
    }

    [Fact]
    public async Task ABuiltArchiveHoldsEveryInputAndTheInputsLeaveNoLoadoutRows()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/one.nif", "one"));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/textures/two.dds", "two"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/one.nif", "textures/two.dds"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (job, group) = await Install(loadout, modlist, Defaults);

        SkipsOf(group).Should().BeEmpty();
        var members = await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.bsa"));
        members.Should().HaveCount(2);
        members["meshes/one.nif"].Should().Equal("one"u8.ToArray());
        members["textures/two.dds"].Should().Equal("two"u8.ToArray());
        TreeOf(group)["A"].Keys.Should().BeEquivalentTo(["Game/Data/pack.bsa"], "inputs of an archive are never loadout files");
        job.Progress.DroppedCount.Should().Be(0);
    }

    [Fact]
    public async Task EveryFileGoingIntoAnArchiveIsReportedWhileItIsBuilt()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/one.nif", "one"));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/two.nif", "two"));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/three.nif", "three"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/one.nif", "meshes/two.nif", "meshes/three.nif"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);
        var job = NewJob(loadout, modlist, Defaults);
        var building = new List<ModlistInstallProgress.ArchiveBuild>();
        using var subscription = job.Progress.Changes.Subscribe(s => { if (s.Archive is { } archive) building.Add(archive); });

        await Run(job);

        building.Should().Equal(
            new ModlistInstallProgress.ArchiveBuild("pack.bsa", 1, 1, 0, 3),
            new ModlistInstallProgress.ArchiveBuild("pack.bsa", 1, 1, 1, 3),
            new ModlistInstallProgress.ArchiveBuild("pack.bsa", 1, 1, 2, 3),
            new ModlistInstallProgress.ArchiveBuild("pack.bsa", 1, 1, 3, 3));
        job.Progress.Current.Archive.Should().BeNull("a finished archive is no longer being built");
    }

    [Fact]
    public async Task AnArchiveListedBeforeItsInputsIsStillBuiltFromThem()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/one.nif"));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/one.nif", "one"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, Defaults);

        SkipsOf(group).Should().BeEmpty();
        (await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.bsa")))["meshes/one.nif"].Should().Equal("one"u8.ToArray());
    }

    [Fact]
    public async Task AnArchiveWithARecompressedTextureInputBuildsWithoutAMismatchRow()
    {
        var archive = await AddZip("a.zip", new() { ["t.dds"] = Bc1Dds(64) });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        // The recorded hash is not what the re-encode writes; the archive has to be checked against what was written.
        list.Directives.Add(new TransformedTexture(P("TEMP_BSA_FILES/pack/textures/t.dds"), Xx64.From(7), 1,
            new ArchiveHashPath(archive.XxHash64, [P("t.dds")]), new ImageState(32, 32, 3, "BC7_UNORM")));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "textures/t.dds"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, Defaults);

        SkipsOf(group).Should().BeEmpty();
        var members = await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.bsa"));
        DdsHeader.Read(members["textures/t.dds"]).Should().Be(new DdsHeader(32, 32, 3, Bc7: true));
    }

    [Fact]
    public async Task AnArchiveWithATextureThatCannotBeReEncodedIsBuiltWithTheOriginalAndOneKeptOriginalRow()
    {
        var source = Bc1Dds(8);
        var archive = await AddZip("a.zip", new() { ["t.dds"] = source });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(UnwritableTexture("TEMP_BSA_FILES/pack/textures/t.dds", archive, "t.dds"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "textures/t.dds"));
        var loadout = await CreateLoadout();

        var (_, group) = await Install(loadout, await AddModlist(list.ToList(), list.Blobs), Defaults);

        (await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.bsa")))["textures/t.dds"].Should().Equal(source);
        var kept = SkipsOf(group).Should().ContainSingle().Subject;
        kept.Kind.Should().Be(SkipKind.KeptOriginal);
        kept.To.Should().Be("mods/A/pack.bsa");
        kept.Reason.Should().StartWith("kept the original 'textures/t.dds' because its format cannot be re-encoded to BC6H_UF16: ").And.NotContain("TEMP_BSA_FILES");
    }

    [Theory]
    [InlineData("truncated header")]
    [InlineData("truncated level data")]
    [InlineData("garbage")]
    public async Task AnArchiveWithACorruptSourceTextureIsBuiltWithTheOriginalAndOneKeptOriginalRow(string kind)
    {
        var good = Bc1Dds(8);
        var source = kind switch
        {
            "truncated header" => good[..40],
            "truncated level data" => good[..140],
            _ => Enumerable.Range(0, 300).Select(i => (byte)(i * 37 + 11)).ToArray(),
        };
        var archive = await AddZip("a.zip", new() { ["t.dds"] = source });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(new TransformedTexture(P("TEMP_BSA_FILES/pack/textures/t.dds"), Xx64.From(1), 1, new ArchiveHashPath(archive.XxHash64, [P("t.dds")]), new ImageState(8, 8, 1, "BC7_UNORM")));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "textures/t.dds"));
        var loadout = await CreateLoadout();

        var (_, group) = await Install(loadout, await AddModlist(list.ToList(), list.Blobs), Defaults);

        (await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.bsa")))["textures/t.dds"].Should().Equal(source);
        var kept = SkipsOf(group).Should().ContainSingle().Subject;
        kept.Kind.Should().Be(SkipKind.KeptOriginal);
        kept.Reason.Should().StartWith("kept the original 'textures/t.dds' because it could not be read as a texture: ").And.NotContain("TEMP_BSA_FILES");
    }

    [Fact]
    public async Task AnArchiveWithTwoTexturesThatCannotBeReEncodedRecordsARowForEach()
    {
        var archive = await AddZip("a.zip", new() { ["t.dds"] = Bc1Dds(8) });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(UnwritableTexture("TEMP_BSA_FILES/pack/textures/one.dds", archive, "t.dds"));
        list.Directives.Add(UnwritableTexture("TEMP_BSA_FILES/pack/textures/two.dds", archive, "t.dds"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "textures/one.dds", "textures/two.dds"));
        var loadout = await CreateLoadout();

        var (job, group) = await Install(loadout, await AddModlist(list.ToList(), list.Blobs), Defaults);

        (await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.bsa"))).Keys.Should().BeEquivalentTo(["textures/one.dds", "textures/two.dds"]);
        var rows = SkipsOf(group);
        rows.Should().HaveCount(2).And.OnlyContain(r => r.Kind == SkipKind.KeptOriginal);
        rows.Should().Contain(r => r.Reason.Contains("'textures/one.dds'")).And.Contain(r => r.Reason.Contains("'textures/two.dds'"));
        // The archive was built and installed, so none of its inputs were lost.
        job.Progress.DroppedCount.Should().Be(0);
    }

    /// <summary>A DDS with the legacy DXT1 header (128 bytes) and <paramref name="blocks"/> 8-byte blocks of recognisable pixel data.</summary>
    private static byte[] Dxt1Dds(int width, int height, int mips, int blocks)
    {
        var bytes = new byte[128 + blocks * 8];
        void Put(int at, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
        "DDS "u8.CopyTo(bytes);
        Put(4, 124);
        Put(8, 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | 0x80000);
        Put(12, (uint)height);
        Put(16, (uint)width);
        Put(20, (uint)(blocks * 8));
        Put(24, 1);
        Put(28, (uint)mips);
        Put(76, 32);
        Put(80, 0x4);
        "DXT1"u8.CopyTo(bytes.AsSpan(84));
        Put(108, 0x1000);
        for (var i = 128; i < bytes.Length; i++) bytes[i] = (byte)(i * 7 + 3);
        return bytes;
    }

    private static System.Text.Json.JsonElement Ba2TextureState(string path, int index, int size, int mips, int fullSize)
        => System.Text.Json.JsonDocument.Parse($$"""
            {"$type":"BA2DX10Entry","Index":{{index}},"Path":"{{path}}",
             "Chunks":[{"Compressed":false,"Align":0,"EndMip":{{mips - 1}},"StartMip":0,"FullSz":{{fullSize}}}],
             "PixelFormat":71,"NumMips":{{mips}},"Width":{{size}},"Height":{{size}},"ChunkHdrLen":24,"Unk8":0,"DirHash":0,"Extension":"dds\u0000","NameHash":0,"IsCubeMap":0,"TileMode":8}
            """).RootElement;

    private static System.Text.Json.JsonElement Ba2Dx10ArchiveState()
        => System.Text.Json.JsonDocument.Parse("{\"$type\":\"BA2State, Compression.BSA\",\"HasNameTable\":true,\"Type\":1,\"HeaderMagic\":\"BTDX\",\"Version\":1}").RootElement;

    [Fact]
    public async Task ATextureArchiveWithATextureThatCannotBeReEncodedIsStillBuiltAndHoldsTheOriginalWithItsOwnFormatAndSize()
    {
        var good = Dxt1Dds(4, 4, 1, 1);
        // The list records 4x4 for this entry, but the source texture is 8x8 with more mips, so the entry's recorded state cannot describe it.
        var source = Bc1Dds(8);
        var archive = await AddZip("a.zip", new() { ["good.dds"] = good, ["t.dds"] = source });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(list.Member("TEMP_BSA_FILES/pack/textures/good.dds", archive, "good.dds", good));
        list.Directives.Add(UnwritableTexture("TEMP_BSA_FILES/pack/textures/t.dds", archive, "t.dds"));
        list.Directives.Add(new CreateBsa(P("mods/A/pack.ba2"), Xx64.From(1), 2, P("pack"), Ba2Dx10ArchiveState(),
            [Ba2TextureState("textures/good.dds", 0, 4, 1, 8), Ba2TextureState("textures/t.dds", 1, 4, 1, 8)]));
        var loadout = await CreateLoadout();

        var (job, group) = await Install(loadout, await AddModlist(list.ToList(), list.Blobs), Defaults);

        var members = await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.ba2"));
        members.Keys.Should().BeEquivalentTo(["textures/good.dds", "textures/t.dds"]);
        members["textures/good.dds"].Should().Equal(good);
        // Whatever header the archive gives it back, the entry is the source's own size and pixel data.
        var extracted = members["textures/t.dds"];
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(extracted.AsSpan(16)).Should().Be(8);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(extracted.AsSpan(12)).Should().Be(8);
        extracted[DataStart(extracted)..].Should().Equal(source[DataStart(source)..]);
        var kept = SkipsOf(group).Should().ContainSingle().Subject;
        kept.Kind.Should().Be(SkipKind.KeptOriginal);
        kept.To.Should().Be("mods/A/pack.ba2");
        kept.Reason.Should().StartWith("kept the original 'textures/t.dds' because its format cannot be re-encoded to BC6H_UF16: ");
        job.Progress.DroppedCount.Should().Be(0);
    }

    /// <summary>Where the pixel data starts in a DDS: after the 128-byte header and the 20-byte DX10 extension when there is one.</summary>
    private static int DataStart(byte[] dds)
        => "DX10"u8.SequenceEqual(dds.AsSpan(84, 4)) ? 148 : 128;

    [Fact]
    public async Task ATextureArchiveWithAnUnreadableTextureIsBuiltWithoutItAndOneRowNamesIt()
    {
        var good = Dxt1Dds(4, 4, 1, 1);
        var garbage = Enumerable.Range(0, 300).Select(i => (byte)(i * 37 + 11)).ToArray();
        var archive = await AddZip("a.zip", new() { ["good.dds"] = good, ["bad.dds"] = garbage });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(list.Member("TEMP_BSA_FILES/pack/textures/good.dds", archive, "good.dds", good));
        list.Directives.Add(new TransformedTexture(P("TEMP_BSA_FILES/pack/textures/bad.dds"), Xx64.From(1), 1, new ArchiveHashPath(archive.XxHash64, [P("bad.dds")]), new ImageState(4, 4, 1, "BC7_UNORM")));
        list.Directives.Add(new CreateBsa(P("mods/A/pack.ba2"), Xx64.From(1), 2, P("pack"), Ba2Dx10ArchiveState(),
            [Ba2TextureState("textures/good.dds", 0, 4, 1, 8), Ba2TextureState("textures/bad.dds", 1, 4, 1, 8)]));
        var loadout = await CreateLoadout();

        var (job, group) = await Install(loadout, await AddModlist(list.ToList(), list.Blobs), Defaults);

        var members = await MembersOf(await InstalledBytes(group, "A", "Game/Data/pack.ba2"));
        members.Keys.Should().BeEquivalentTo(["textures/good.dds"]);
        members["textures/good.dds"].Should().Equal(good);
        var row = SkipsOf(group).Should().ContainSingle().Subject;
        row.To.Should().Be("mods/A/pack.ba2");
        row.Reason.Should().Contain("'textures/bad.dds'").And.Contain("left out").And.NotContain("TEMP_BSA_FILES");
        job.Progress.DroppedCount.Should().Be(0);
    }

    [Fact]
    public async Task AnArchiveWhoseStateCannotBeReadIsASkipRowAndItsInputsAreCountedAsDropped()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/one.txt", "1"));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/two.txt", "2"));
        list.Directives.Add(new CreateBsa(P("mods/A/pack.bsa"), Xx64.From(1), 2, P("pack"),
            System.Text.Json.JsonDocument.Parse("{\"$type\":\"NotAnArchive\"}").RootElement, []));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (job, group) = await Install(loadout, modlist, Defaults);

        var skip = SkipsOf(group).Should().ContainSingle().Subject;
        skip.Kind.Should().Be(SkipKind.Transform);
        skip.Reason.Should().Contain("mods/A/pack.bsa").And.Contain("NotAnArchive");
        job.Progress.DroppedCount.Should().Be(2);
    }

    [Fact]
    public async Task AnArchiveThatNeedsAFileNoDirectiveWritesIsASkipRowNamingIt()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/absent.nif"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, Defaults);

        var skip = SkipsOf(group).Should().ContainSingle().Subject;
        skip.Kind.Should().Be(SkipKind.MemberNotFound);
        skip.Reason.Should().Contain("meshes/absent.nif");
    }

    [Fact]
    public async Task AFileFromAMemberOfABsaInAnArchiveIsCopiedOut()
    {
        var bsa = await BuildBsa();
        var archive = await AddZip("a.zip", new() { ["data/pack.bsa"] = bsa });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        // The member is spelt in a different case than the archive stores it.
        list.Directives.Add(new FromArchive(P("mods/A/first.nif"), Hash64(TestArchives.FirstMemberData), TestArchives.FirstMemberData.Length,
            new ArchiveHashPath(archive.XxHash64, [P("data/pack.bsa"), P("Meshes/FIRST.nif")])));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, Defaults);

        SkipsOf(group).Should().BeEmpty();
        (await InstalledBytes(group, "A", "Game/Data/first.nif")).Should().Equal(TestArchives.FirstMemberData);
    }

    [Fact]
    public async Task AMemberThatIsNotInTheBsaIsASkipRowNamingIt()
    {
        var bsa = await BuildBsa();
        var archive = await AddZip("a.zip", new() { ["pack.bsa"] = bsa });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(new FromArchive(P("mods/A/missing.nif"), Xx64.From(1), 1, new ArchiveHashPath(archive.XxHash64, [P("pack.bsa"), P("meshes/missing.nif")])));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, Defaults);

        var skip = SkipsOf(group).Should().ContainSingle().Subject;
        skip.Kind.Should().Be(SkipKind.MemberNotFound);
        skip.Reason.Should().Contain("meshes/missing.nif");
    }

    [Fact]
    public async Task AListWithEveryKindOfDirectiveInstallsWithoutSkipRows()
    {
        var archive = await AddZip("a.zip", new() { ["plain.bin"] = [1, 2], ["patched.bin"] = [3, 4], ["t.dds"] = Bc1Dds(64), ["pack.bsa"] = await BuildBsa() });
        var list = new ListBuilder();
        list.Archives.Add(archive);
        list.Directives.Add(list.Member("mods/A/plain.bin", archive, "plain.bin", [1, 2]));
        list.Directives.Add(list.Patched("mods/A/patched.bin", archive, "patched.bin", [3, 4], [3, 4, 5, 6]));
        list.Directives.Add(new TransformedTexture(P("mods/A/t.dds"), Xx64.From(7), 1, new ArchiveHashPath(archive.XxHash64, [P("t.dds")]), new ImageState(32, 32, 3, "BC7_UNORM")));
        list.Directives.Add(new FromArchive(P("mods/A/first.nif"), Hash64(TestArchives.FirstMemberData), TestArchives.FirstMemberData.Length,
            new ArchiveHashPath(archive.XxHash64, [P("pack.bsa"), TestArchives.FirstMemberPath])));
        list.Directives.Add(list.Inline("mods/A/inline.txt", "inline"));
        list.Directives.Add(list.Remapped("mods/A/remapped.ini", "path=%GAME_PATH%"));
        list.Directives.Add(list.Meta("downloads/a.zip.meta", "[General]"));
        list.Directives.Add(list.Merged("mods/M/merged.bin", [1, 2, 3, 4, 9], ("mods/A/plain.bin", [1, 2]), ("mods/A/patched.bin", [3, 4, 5, 6])));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/one.nif", "one"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/one.nif"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, Defaults);

        SkipsOf(group).Should().BeEmpty();
    }

    private async Task<byte[]> BuildBsa() => await TestArchives.Tes5Archive(TemporaryFileManager);

    [Fact]
    public async Task TheArchiveBuildShowsOnTheOwningFoldersRow()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/one.nif", "one"));
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/two.nif", "two"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/one.nif", "meshes/two.nif"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);
        var job = NewJob(loadout, modlist, Defaults);
        var states = new List<ModInstallRowState>();
        using var subscription = job.Progress.Mods.Connect().Subscribe(set =>
        {
            foreach (var change in set.Where(c => c.Key == "A" && c.Reason == DynamicData.ChangeReason.Add))
                change.Current.Changed.Subscribe(states.Add);
        });

        await Run(job);

        states.Select(s => s.Detail).Where(d => d is not null).Should().Contain(" · building pack.bsa (2 of 2)");
        states.Should().Contain(s => s.Detail != null && s.Detail.StartsWith(" · building "));
        states.Last().State.Should().Be(ModInstallState.Installed);
        states.Last().Detail.Should().BeNull();
    }
}

public class InstallModlistGameBsaTests(ITestOutputHelper helper) : InstallTestBase<InstallModlistGameBsaTests>(helper)
{
    private static readonly byte[] VanillaBsa = BuildVanillaBsa();

    private static byte[] BuildVanillaBsa()
    {
        using var temporary = new TemporaryFileManager(
            NexusMods.Paths.FileSystem.Shared,
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(TestScratch.Combine($"Wabbajack.Tests-{Guid.NewGuid()}")));
        return TestArchives.Tes5Archive(temporary).GetAwaiter().GetResult();
    }

    protected override Dictionary<RelativePath, byte[]> StubGameFiles => new()
    {
        [GameBsa] = VanillaBsa,
        [RelativePath.FromUnsanitizedInput("SkyrimSE.exe")] = StubExe,
    };

    [Fact]
    public async Task AFileFromAMemberOfAVanillaBsaInTheGameFolderIsCopiedOut()
    {
        var hash = Hash64(VanillaBsa);
        var vanilla = new ArchiveEntry(hash, VanillaBsa.Length, "Skyrim - Test.bsa", "", new GameFileSourceState("SkyrimSpecialEdition", GameBsa, hash, GameVersion));
        var list = new ListBuilder();
        list.Archives.Add(vanilla);
        list.Directives.Add(new FromArchive(P("mods/A/second.dds"), Hash64(TestArchives.SecondMemberData), TestArchives.SecondMemberData.Length,
            new ArchiveHashPath(hash, [TestArchives.SecondMemberPath])));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (_, group) = await Install(loadout, modlist, new InstallOptions(false, new HashSet<RelativePath>()));

        SkipsOf(group).Should().BeEmpty();
        (await InstalledBytes(group, "A", "Game/Data/second.dds")).Should().Equal(TestArchives.SecondMemberData);
    }
}

public class InstallModlistArchiveMismatchTests(ITestOutputHelper helper) : InstallTestBase<InstallModlistArchiveMismatchTests>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
        => base.AddServices(services).AddSingleton<IDirectiveTransforms, MismatchingArchiveTransforms>();

    [Fact]
    public async Task AnArchiveThatReadsBackWrongIsATransformSkipRowNamingTheEntry()
    {
        var list = new ListBuilder();
        list.Directives.Add(list.Inline("TEMP_BSA_FILES/pack/meshes/one.nif", "one"));
        list.Directives.Add(list.Bsa("mods/A/pack.bsa", "pack", "meshes/one.nif"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);

        var (job, group) = await Install(loadout, modlist, new InstallOptions(false, new HashSet<RelativePath>()));

        var skip = SkipsOf(group).Should().ContainSingle().Subject;
        skip.Kind.Should().Be(SkipKind.Transform);
        skip.To.Should().Be("mods/A/pack.bsa");
        skip.Reason.Should().Contain("meshes/one.nif");
        TreeOf(group).Should().NotContainKey("A");
        job.Progress.DroppedCount.Should().Be(1, "the input went into an archive that was not kept");
    }
}

public class InstallModlistBsaProgressTests(ITestOutputHelper helper) : InstallTestBase<InstallModlistBsaProgressTests>(helper)
{
    private static readonly InstallOptions Defaults = new(false, new HashSet<RelativePath>());
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private readonly GatedArchiveTransforms _transforms = new();

    protected override IServiceCollection AddServices(IServiceCollection services)
        => base.AddServices(services).AddSingleton<IDirectiveTransforms>(_transforms);

    [Fact]
    public async Task ArchivesBuiltAtTheSameTimeKeepReportingAfterTheOtherOneFinishes()
    {
        var list = new ListBuilder();
        foreach (var name in new[] { "a1", "a2", "a3", "b1", "b2" })
            list.Directives.Add(list.Inline($"TEMP_BSA_FILES/pack/meshes/{name}.nif", name));
        // Results are recorded in list order, so the small archive goes first to be an item of the phase once it ends.
        list.Directives.Add(list.Bsa("mods/B/small.bsa", "pack", "meshes/b1.nif", "meshes/b2.nif"));
        list.Directives.Add(list.Bsa("mods/A/big.bsa", "pack", "meshes/a1.nif", "meshes/a2.nif", "meshes/a3.nif"));
        var loadout = await CreateLoadout();
        var modlist = await AddModlist(list.ToList(), list.Blobs);
        var job = NewJob(loadout, modlist, Defaults, parallelism: 4);

        var install = Run(job);
        await Task.WhenAll(_transforms.Reached("meshes/a1.nif"), _transforms.Reached("meshes/b1.nif")).WaitAsync(Patience);

        job.Progress.Current.Archive.Should().NotBeNull("both archives are half built");
        job.Progress.Current.ArchiveItems.Should().BeApproximately(1.0 / 3 + 1.0 / 2, 1e-9, "the bar has to move while the archives are blocked");

        _transforms.Release("meshes/b1.nif");
        // The small archive is an item of the phase once it has ended; the big one is the only one left.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (job.Progress.DoneItems < job.Progress.TotalItems - 1 && waited.Elapsed < Patience) await Task.Delay(20);
        job.Progress.DoneItems.Should().Be(job.Progress.TotalItems - 1);

        job.Progress.Current.Archive.Should().NotBeNull("the archive still being built must stay visible once the other has ended");
        job.Progress.Current.Archive!.Name.Should().Be("big.bsa");
        job.Progress.Current.Archive.DoneFiles.Should().Be(1);

        _transforms.Release("meshes/a1.nif");
        await install.WaitAsync(Patience);
        job.Progress.Current.Archive.Should().BeNull();
    }
}
