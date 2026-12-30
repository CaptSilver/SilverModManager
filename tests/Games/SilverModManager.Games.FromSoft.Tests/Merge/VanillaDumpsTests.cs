using SilverModManager.Sdk.Hashes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.Abstractions.Games.FileHashes;
using SilverModManager.Games.FromSoft.Build;
using SilverModManager.Games.FromSoft.Heal;
using SilverModManager.Games.FromSoft.Merge;
using SilverModManager.Games.FromSoft.Tests.Fixtures;
using SilverModManager.Games.FromSoft.Tests.Formats.Fixtures;
using NexusMods.Hashing.xxHash3;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.NexusModsApi;
using NexusMods.Paths;
using NSubstitute;

namespace SilverModManager.Games.FromSoft.Tests.Merge;

public class VanillaDumpsTests(ITestOutputHelper helper) : AVanillaDumpTest<VanillaDumpsTests>(helper)
{
    private VanillaDumps Dumps => ServiceProvider.GetRequiredService<VanillaDumps>();

    private static readonly byte[] Msg = "msg"u8.ToArray();
    private static readonly byte[] Talk = "talk"u8.ToArray();

    private Task<SilverModManager.Sdk.Library.LibraryArchive.ReadOnly> AddDump(string name, byte[] regulation)
        => AddArchive(name,
            ("Vanilla/regulation.bin", regulation),
            ("Vanilla/msg/x.msgbnd.dcx", Msg),
            ("Vanilla/m00.talkesdbnd.dcx", Talk));

    [Fact]
    public async Task AFolderHoldingARegulationTheBaselinesVouchForIsADumpWithItsSiblingsAsMembers()
    {
        var regulation = Regulation(OlderVersion, 0xB0);
        KeepBaseline(OlderVersion, regulation);
        await AddDump("Dump", regulation);

        var dump = Dumps.Find(Connection.Db, GameInstallation).Should().ContainSingle().Subject;

        dump.Root.Should().Be("Vanilla");
        dump.Version.Should().Be(OlderVersion);
        dump.ArchiveName.Should().Be("Dump.zip");
        dump.Members.Keys.Should().BeEquivalentTo("regulation.bin", "msg/x.msgbnd.dcx", "m00.talkesdbnd.dcx");
    }

    [Fact]
    public async Task AMemberIsReachableByItsPathAndOtherwiseByAFileNameUniqueInTheDump()
    {
        var regulation = Regulation(OlderVersion, 0xB0);
        KeepBaseline(OlderVersion, regulation);
        await AddDump("Dump", regulation);
        var dump = Dumps.Find(Connection.Db, GameInstallation).Single();

        Dumps.Member(dump, "msg/x.msgbnd.dcx").Should().Equal(Msg);
        Dumps.Member(dump, "script/talk/m00.talkesdbnd.dcx").Should().Equal(Talk, "erm's own declaration reaches the dump's flat copy by name");
        var act = () => Dumps.Member(dump, "script/talk/other.talkesdbnd.dcx");
        act.Should().Throw<MergeException>().Which.Message.Should().Contain("Dump.zip").And.Contain("other.talkesdbnd.dcx");
    }

    [Fact]
    public async Task APathsAnswerNamesTheWantedPathsSomeDumpOffers()
    {
        var regulation = Regulation(OlderVersion, 0xB0);
        KeepBaseline(OlderVersion, regulation);
        await AddDump("Dump", regulation);

        var offered = Dumps.Paths(Connection.Db, GameInstallation, ["msg/x.msgbnd.dcx", "script/talk/m00.talkesdbnd.dcx", "map/other.mapbnd.dcx"]);

        offered.Should().BeEquivalentTo("msg/x.msgbnd.dcx", "script/talk/m00.talkesdbnd.dcx");
    }

    [Fact]
    public async Task ADumpNothingVouchesForIsNotRecognisedAndTheReportNamesIt()
    {
        await AddDump("Dump", Regulation(OlderVersion, 0xB0));

        Dumps.Find(Connection.Db, GameInstallation).Should().BeEmpty();
        Dumps.Paths(Connection.Db, GameInstallation, ["msg/x.msgbnd.dcx"]).Should().BeEmpty();
        Dumps.Unconfirmed(Connection.Db, GameInstallation).Should().ContainSingle().Which.Describe("script/talk/m00.talkesdbnd.dcx")
            .Should().Be($"archive Dump.zip holds a regulation.bin of version {OlderVersion} the app cannot confirm as vanilla, so its copy of script/talk/m00.talkesdbnd.dcx was not used");
    }

    [Fact]
    public async Task AnUnconfirmedDumpSaysWhichPathsItHoldsACopyOf()
    {
        await AddDump("Dump", Regulation(OlderVersion, 0xB0));

        var dump = Dumps.Unconfirmed(Connection.Db, GameInstallation).Should().ContainSingle().Subject;

        dump.HoldsCopyOf("script/talk/m00.talkesdbnd.dcx").Should().BeTrue();
        dump.HoldsCopyOf("msg/x.msgbnd.dcx").Should().BeTrue();
        dump.HoldsCopyOf("script/talk/m10.talkesdbnd.dcx").Should().BeFalse();
    }

    [Fact]
    public async Task AnUnconfirmedDumpWithAKrakenCompressedRegulationIsSkipped()
    {
        var krakenRegulation = DcxFixture.KrakenRegulation(
            [(1, "a.param", Enumerable.Repeat((byte)0xB0, 16).ToArray())],
            OlderVersion,
            Formats);
        await AddDump("KrakDump", krakenRegulation);

        Dumps.Unconfirmed(Connection.Db, GameInstallation)
            .Should().BeEmpty("unconfirmed dump scans must refuse KRAK before invoking the native Kraken decoder");
    }

    [Fact]
    public async Task ADumpIsNamedByItsLibraryItemNotByTheNameItsFileIsStoredUnder()
    {
        var regulation = Regulation(OlderVersion, 0xB0);
        KeepBaseline(OlderVersion, regulation);
        var vouched = await AddDump("Dump", regulation);
        await RenameLibraryItem(vouched, "Vanilla regulation dump");
        await RenameLibraryItem(await AddArchive("Third", ("Vanilla/regulation.bin", Regulation("11611000", 0xB2))), "Unvouched dump");

        Dumps.Find(Connection.Db, GameInstallation).Should().ContainSingle().Which.ArchiveName.Should().Be("Vanilla regulation dump");
        Dumps.Unconfirmed(Connection.Db, GameInstallation).Select(d => d.ArchiveName).Should().Contain("Unvouched dump");
    }

    [Fact]
    public async Task AModsOwnRegulationAtTheTopOfItsArchiveIsNotADump()
    {
        KeepBaseline(OlderVersion, Regulation(OlderVersion, 0xB0));
        await AddArchive("Mod", ("regulation.bin", Regulation(OlderVersion, 7)), ("msg/x.msgbnd.dcx", Msg));

        Dumps.Find(Connection.Db, GameInstallation).Should().BeEmpty();
        Dumps.Paths(Connection.Db, GameInstallation, ["msg/x.msgbnd.dcx"]).Should().BeEmpty();
        Dumps.Unconfirmed(Connection.Db, GameInstallation).Should().BeEmpty("every mod ships a regulation, and only a folder called Vanilla is taken for a dump");
    }

    [Fact]
    public async Task ADumpOfTheInstalledRegulationIsVouchedForByTheLiveBuild()
    {
        await AddDump("Dump", EldenRingInstall.RegulationFile);

        var dump = Dumps.Find(Connection.Db, GameInstallation).Should().ContainSingle().Subject;

        dump.Version.Should().Be(GameVersion);
    }

    [Fact]
    public async Task EveryFolderHoldingAVouchedRegulationIsItsOwnDump()
    {
        var regulation = Regulation(OlderVersion, 0xB0);
        KeepBaseline(OlderVersion, regulation);
        await AddArchive("Two", ("a/regulation.bin", regulation), ("b/regulation.bin", regulation), ("b/x.dcx", Msg));

        Dumps.Find(Connection.Db, GameInstallation).Select(d => d.Root).Should().Equal("a", "b");
    }

    private (VouchedRegulations Vouched, IFileHashesService Service) Vouching(Action<IFileHashesService> arrange, IFileIdentityResolver? resolver = null)
    {
        var service = Substitute.For<IFileHashesService>();
        service.Databases.Returns(Array.Empty<SilverModManager.MnemonicDB.Abstractions.IDb>());
        arrange(service);
        var baselines = ServiceProvider.GetRequiredService<RegulationBaselines>();
        return (new VouchedRegulations(service, baselines, new InstalledBuilds(), resolver ?? new OwnKeyResolver(), NullLogger<VouchedRegulations>.Instance), service);
    }

    // A resolver with no recorded rows: an xxHash3 identity is its own store key and nothing else resolves.
    private sealed class OwnKeyResolver : IFileIdentityResolver
    {
        public bool TryConvert(FileIdentity identity, Size size, HashKind kind, out FileIdentity converted)
        {
            converted = identity;
            return identity.Kind == kind;
        }

        public IdentityMatch Resolve(FileIdentity left, FileIdentity right, Size size) => left.MatchSameKind(right);

        public IEnumerable<FileIdentity> StoreKeyCandidates(FileIdentity identity, Size size)
            => identity.Kind == HashKind.XxHash3 ? [identity] : [];

        public IFileIdentityResolver Scoped() => this;
    }

    // A recorded relation joining one identity to an xxHash3.
    private sealed class JoiningResolver(FileIdentity from, FileIdentity to) : IFileIdentityResolver
    {
        public bool TryConvert(FileIdentity identity, Size size, HashKind kind, out FileIdentity converted)
        {
            converted = identity.Equals(from) ? to : identity;
            return converted.Kind == kind;
        }

        public IdentityMatch Resolve(FileIdentity left, FileIdentity right, Size size) => left.MatchSameKind(right);

        public IEnumerable<FileIdentity> StoreKeyCandidates(FileIdentity identity, Size size)
            => identity.Equals(from) ? [to] : identity.Kind == HashKind.XxHash3 ? [identity] : [];

        public IFileIdentityResolver Scoped() => this;
    }

    private static GameFileRecord Record(string path, ulong hash) => new()
    {
        Path = new GamePath(LocationId.Game, path),
        Size = Size.From(1),
        Identity = FileIdentity.XxHash3(Hash.From(hash)),
    };

    private void Knows(IFileHashesService service, params (string Version, GameFileRecord[] Files)[] builds)
    {
        service.GetKnownVanityVersions(GameInstallation.Game.NexusModsGameId.Value).Returns(builds.Select(b => VanityVersion.From(b.Version)).ToArray());
        foreach (var (version, files) in builds)
        {
            var ids = new[] { LocatorId.From("depot-" + version) };
            service.TryGetLocatorIdsForVanityVersion(GameInstallation.LocatorResult.Store, VanityVersion.From(version), out Arg.Any<LocatorId[]>())
                .Returns(call => { call[2] = ids; return true; });
            service.GetGameFiles(new LocatorIdsWithGameStore(GameInstallation.LocatorResult.Store, ids)).Returns(files);
        }
    }

    [Fact]
    public void TheHashDatabaseVouchesForTheRegulationOfEveryBuildItKnowsAndNothingElse()
    {
        var (vouched, _) = Vouching(service =>
        {
            Knows(service,
                ("1.0.0", [Record("Game/regulation.bin", 0xA1), Record("Game/eldenring.exe", 0xA2)]),
                ("1.1.0", [Record("Game/regulation.bin", 0xB1)]));
        });

        var hashes = vouched.Hashes(GameInstallation);

        hashes.Should().Contain([FileIdentity.XxHash3(Hash.From(0xA1UL)), FileIdentity.XxHash3(Hash.From(0xB1UL))]);
        hashes.Should().NotContain(FileIdentity.XxHash3(Hash.From(0xA2UL)), "only the regulation's path counts");
    }

    [Fact]
    public void ARecordKnownOnlyBySha1VouchesForTheXxHash3ARelationJoinsItTo()
    {
        var sha1Record = new GameFileRecord
        {
            Path = new GamePath(LocationId.Game, "Game/regulation.bin"),
            Size = Size.From(1),
            Identity = FileIdentity.Sha1(Sha1Value.From(new byte[20])),
        };
        var resolver = new JoiningResolver(sha1Record.Identity, FileIdentity.XxHash3(Hash.From(0xC1UL)));
        var (vouched, _) = Vouching(service => Knows(service, ("1.0.0", [sha1Record])), resolver);

        vouched.Hashes(GameInstallation).Should().Contain(FileIdentity.XxHash3(Hash.From(0xC1UL)));
    }

    [Fact]
    public void ADatabaseThatDoesNotCoverTheGameAddsNothing()
    {
        var (vouched, _) = Vouching(service => service.GetKnownVanityVersions(GameInstallation.Game.NexusModsGameId.Value).Returns(Array.Empty<VanityVersion>()));

        var hashes = vouched.Hashes(GameInstallation);

        hashes.Should().BeEquivalentTo([FileIdentity.XxHash3(EldenRingInstall.RegulationFile.xxHash3())], "only the live install vouches");
    }

    [Fact]
    public void TheDatabaseIsWalkedOnceUntilItsSetOfDatabasesChanges()
    {
        var (vouched, service) = Vouching(s => Knows(s, ("1.0.0", [Record("Game/regulation.bin", 0xA1)])));

        vouched.Hashes(GameInstallation);
        vouched.Hashes(GameInstallation);
        service.ReceivedWithAnyArgs(1).GetKnownVanityVersions(default);

        service.Databases.Returns([Connection.Db]);
        vouched.Hashes(GameInstallation);
        service.ReceivedWithAnyArgs(2).GetKnownVanityVersions(default);
    }
}
