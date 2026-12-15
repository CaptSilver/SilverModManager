using SilverModManager.Sdk.Hashes;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.GC;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.DataModel;
using SilverModManager.Deployment.Staging;
using NSubstitute;
using SilverModManager.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Settings;
using SilverModManager.StandardGameLocators.TestHelpers.StubbedGames;

namespace SilverModManager.App.GarbageCollection.DataModel.Tests.FindUsedFiles;

public class StagingLivenessTests(IServiceProvider serviceProvider, ISettingsManager settingsManager) : AGameTest<StubbedGame>(serviceProvider)
{
    // Deleting a loadout resets the game through the plan, so the backend has to be registered. Its
    // UsesLooseStaging is false; the id is passed to the collector explicitly instead.
    private static readonly DeploymentBackendId StagingBackend = RecordingDeploymentBackend.BackendId;

    private readonly NxFileStore _fileStore = serviceProvider.GetRequiredService<NxFileStore>();
    private readonly ILooseStagingStore _staging = serviceProvider.GetRequiredService<ILooseStagingStore>();
    private readonly IDeploymentPlanStore _plans = serviceProvider.GetRequiredService<IDeploymentPlanStore>();
    private readonly DataModelSettings _dataModelSettings = settingsManager.Get<DataModelSettings>();
    private readonly ILogger _logger = serviceProvider.GetRequiredService<ILogger<StagingLivenessTests>>();

    [Fact]
    public async Task SweepKeepsFilesUnderStagingRootsOfValidLoadoutsOnly()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;

        using (var tx = Connection.BeginTransaction())
        {
            // Paths no other test in this class uses: the class shares one database, and another test's
            // loadout holding the same content would keep it live after this loadout is deleted.
            await AddModAsync(tx, ["mods/valid-only"], loadout, "Mods");
            await AddModAsync(tx, ["other/valid-only"], loadout, "Other");
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            await tx.Commit();
        }

        var modsHash = Hash("mods/valid-only");
        var otherHash = Hash("other/valid-only");
        var orphanHash = Hash("orphan");
        await _fileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory("orphan", new MemoryStream(Encoding.UTF8.GetBytes("orphan"))), orphanHash, Size.FromLong(6))]);

        var otherInstallation = GameInstallMetadataId.From(EntityId.From(0xABCDEF));
        await _staging.Ensure(installation, modsHash);
        await _staging.Ensure(installation, otherHash);
        await _staging.Ensure(installation, orphanHash);
        await _staging.Ensure(otherInstallation, modsHash);

        RunGc();

        _staging.Contains(installation, modsHash).Should().BeTrue("it sits under a root routed to a staging backend");
        _staging.Contains(installation, otherHash).Should().BeFalse("its root is routed to the copy backend");
        _staging.Contains(installation, orphanHash).Should().BeFalse("no loadout holds it");
        _staging.Installations().Should().NotContain(otherInstallation, "that installation routes nothing to a staging backend");

        await DeleteLoadoutAsync(loadout.Id, GarbageCollectorRunMode.DoNotRun);
        RunGc();

        _staging.Contains(installation, modsHash).Should().BeFalse("the loadout that held it is gone");
    }

    [Fact]
    public async Task SweepKeepsFilesRecordedInDiskStateUnderStagingRoots()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        var deployed = Hash("deployed");
        var elsewhere = Hash("elsewhere");

        using (var tx = Connection.BeginTransaction())
        {
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            AddDiskState(tx, installation, new GamePath(LocationId.Game, "mods/deployed"), deployed);
            AddDiskState(tx, installation, new GamePath(LocationId.Game, "other/elsewhere"), elsewhere);
            await tx.Commit();
        }
        await _fileStore.BackupFiles([
            new ArchivedFileEntry(new MemoryStreamFactory("deployed", new MemoryStream(Encoding.UTF8.GetBytes("deployed"))), deployed, Size.FromLong(8)),
            new ArchivedFileEntry(new MemoryStreamFactory("elsewhere", new MemoryStream(Encoding.UTF8.GetBytes("elsewhere"))), elsewhere, Size.FromLong(9)),
        ]);
        await _staging.Ensure(installation, deployed);
        await _staging.Ensure(installation, elsewhere);

        RunGc();

        _staging.Contains(installation, deployed).Should().BeTrue("a deployed link would dangle without it");
        _staging.Contains(installation, elsewhere).Should().BeFalse("its path is routed to the copy backend");
    }

    [Fact]
    public async Task MarkingLive_SkipsASha1RowAndMarksEveryXxHash3Row()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        var legacy = Hash("legacy row");
        var migrated = Hash("migrated row");
        var unrelated = Hash("not named by any row");

        using (var tx = Connection.BeginTransaction())
        {
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            // A row written before identities carried their kind: the xxHash3 and nothing else.
            var old = tx.TempId(DiskStateEntry.EntryPartition);
            tx.Add(old, DiskStateEntry.Path, new GamePath(LocationId.Game, "mods/legacy").ToGamePathParentTuple(installation));
            tx.Add(old, DiskStateEntry.Game, installation);
            tx.Add(old, DiskStateEntry.XxHash3, legacy.XxHash3());
            tx.Add(old, DiskStateEntry.Size, Size.FromLong(1));
            tx.Add(old, DiskStateEntry.LastModified, DateTimeOffset.UnixEpoch);
            AddDiskState(tx, installation, new GamePath(LocationId.Game, "mods/migrated"), migrated);
            // A vanilla file the store vouched for: a SHA-1 identity, no xxHash3, no staged file.
            var vanilla = tx.TempId(DiskStateEntry.EntryPartition);
            tx.Add(vanilla, DiskStateEntry.Path, new GamePath(LocationId.Game, "mods/vanilla").ToGamePathParentTuple(installation));
            tx.Add(vanilla, DiskStateEntry.Game, installation);
            tx.Add(vanilla, DiskStateEntry.Identity, FileIdentity.Sha1(Sha1Hasher.Hash("vanilla"u8)));
            tx.Add(vanilla, DiskStateEntry.Size, Size.FromLong(7));
            tx.Add(vanilla, DiskStateEntry.LastModified, DateTimeOffset.UnixEpoch);
            await tx.Commit();
        }
        await _fileStore.BackupFiles([
            new ArchivedFileEntry(new MemoryStreamFactory("legacy", new MemoryStream(Encoding.UTF8.GetBytes("legacy row"))), legacy, Size.FromLong(10)),
            new ArchivedFileEntry(new MemoryStreamFactory("migrated", new MemoryStream(Encoding.UTF8.GetBytes("migrated row"))), migrated, Size.FromLong(12)),
            new ArchivedFileEntry(new MemoryStreamFactory("unrelated", new MemoryStream(Encoding.UTF8.GetBytes("not named by any row"))), unrelated, Size.FromLong(20)),
        ]);
        foreach (var hash in new[] { legacy, migrated, unrelated }) await _staging.Ensure(installation, hash);

        RunGc();

        _staging.Contains(installation, legacy).Should().BeTrue("a row without an identity is an xxHash3 row");
        _staging.Contains(installation, migrated).Should().BeTrue();
        _staging.Contains(installation, unrelated).Should().BeFalse("the SHA-1 row names nothing in the staging store");
    }

    [Fact]
    public async Task SweepKeepsFilesAMountManifestServesAndSweepsTheRest()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        var served = Hash("mount served");
        var servedReal = Hash("mount serves the real file");
        var hidden = Hash("mount hides this");
        var unnamed = Hash("no manifest row");
        var root = new GamePath(LocationId.Game, "mods");

        // The mod was removed from every loadout while the mount was up, so only the manifest still names the files.
        using (var tx = Connection.BeginTransaction())
        {
            _plans.Write(tx, Connection.Db, installation, root, StagingBackend, chosen: false);
            await tx.Commit();
        }
        await _fileStore.BackupFiles([
            new ArchivedFileEntry(new MemoryStreamFactory("served", new MemoryStream(Encoding.UTF8.GetBytes("mount served"))), served, Size.FromLong(12)),
            new ArchivedFileEntry(new MemoryStreamFactory("servedReal", new MemoryStream(Encoding.UTF8.GetBytes("mount serves the real file"))), servedReal, Size.FromLong(26)),
            new ArchivedFileEntry(new MemoryStreamFactory("hidden", new MemoryStream(Encoding.UTF8.GetBytes("mount hides this"))), hidden, Size.FromLong(16)),
            new ArchivedFileEntry(new MemoryStreamFactory("unnamed", new MemoryStream(Encoding.UTF8.GetBytes("no manifest row"))), unnamed, Size.FromLong(15)),
        ]);
        foreach (var hash in new[] { served, servedReal, hidden, unnamed }) await _staging.Ensure(installation, hash);

        var mounting = Substitute.For<IMountingDeploymentBackend>();
        mounting.Id.Returns(StagingBackend);
        mounting.Manifest(installation, Arg.Any<GamePath>(), Arg.Any<IDb>()).Returns(new MountManifestView(root,
        [
            new MountManifestRow(new GamePath(LocationId.Game, "mods/served"), served, Size.FromLong(12), null, false, null),
            new MountManifestRow(new GamePath(LocationId.Game, "mods/real"), servedReal, Size.FromLong(26), servedReal, false, DateTimeOffset.UnixEpoch),
            new MountManifestRow(new GamePath(LocationId.Game, "mods/hidden"), hidden, Size.FromLong(16), hidden, true, null),
        ]));

        RunGarbageCollector.Do(_logger, _dataModelSettings.ArchiveLocations, _fileStore, Connection, _staging, _plans,
            new HashSet<DeploymentBackendId> { StagingBackend }, null, new Dictionary<DeploymentBackendId, IMountingDeploymentBackend> { [StagingBackend] = mounting });

        _staging.Contains(installation, served).Should().BeTrue("the mount opens it from the store on every read");
        _staging.Contains(installation, servedReal).Should().BeFalse("the real file serves it, so no staged copy is read");
        _staging.Contains(installation, hidden).Should().BeFalse("a hidden row serves nothing");
        _staging.Contains(installation, unnamed).Should().BeFalse("no loadout, disk state or manifest row names it");
    }

    [Fact]
    public async Task Do_WaitsForAHoldWithoutHoldingTheArchiveLock()
    {
        var loadout = await CreateLoadout();
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["mods/x"], loadout, "Mods");
            await tx.Commit();
        }
        var hash = Hash("mods/x");
        var temp = serviceProvider.GetRequiredService<IFileSystem>().GetKnownPath(KnownPath.TempDirectory).Combine($"gc-extract-{Guid.NewGuid():N}");

        var hold = _staging.Hold();
        var gc = Task.Run(RunGc, TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        gc.IsCompleted.Should().BeFalse("the sweep has to wait for the hold");

        // An apply under a hold reads the archives; that must not queue behind the collector.
        var extract = Task.Run(() => _fileStore.ExtractFiles([(hash, temp)], TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        await extract.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        hold.Dispose();
        await gc.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Do_SweepsWithLivenessFromAfterTheHold()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["mods/x"], loadout, "Mods");
            await tx.Commit();
        }
        var hash = Hash("mods/x");
        await _staging.Ensure(installation, hash);

        var hold = _staging.Hold();
        var gc = Task.Run(RunGc, TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        // The apply commits its plan rows while it still holds the store.
        using (var tx = Connection.BeginTransaction())
        {
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            await tx.Commit();
        }
        hold.Dispose();
        await gc.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        _staging.Contains(installation, hash).Should().BeTrue("the plan row committed under the hold names a staging backend");
    }

    [Fact]
    public async Task SweepCoversTheStoreOnAnotherFilesystemAndSkipsOneThatIsNotMounted()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["mods/two-filesystems"], loadout, "Mods");
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            await tx.Commit();
        }
        var live = Hash("mods/two-filesystems");
        var dead = Hash("nobody holds this");
        await _fileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory("dead", new MemoryStream(Encoding.UTF8.GetBytes("nobody holds this"))), dead, Size.FromLong(17))]);

        // The "other filesystem" is a temp directory the locator says is a second device.
        var fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
        var temp = fileSystem.GetKnownPath(KnownPath.TempDirectory).Combine($"gc-two-filesystems-{Guid.NewGuid():N}");
        var mount = temp.Combine("mount");
        mount.CreateDirectory();
        try
        {
            var settings = NSubstitute.Substitute.For<ISettingsManager>();
            settings.Get<LooseStagingStoreSettings>().Returns(new LooseStagingStoreSettings
            {
                Location = new ConfigurablePath(null, temp.Combine("default").ToString()),
            });
            var staging = new LooseStagingStore(settings, _fileStore, fileSystem, new MountLocator(mount), serviceProvider.GetRequiredService<ILogger<LooseStagingStore>>());
            var other = staging.ForRoot(mount.Combine("game"));
            other.Should().NotBeSameAs(staging);

            foreach (var store in new[] { staging, other })
            {
                await store.Ensure(installation, live);
                await store.Ensure(installation, dead);
            }

            // Unmounted: the second store's folder is not there. Nothing in it may be touched.
            var away = temp.Combine("away");
            Directory.Move(other.Root.ToString(), away.ToString());
            RunGc(staging);
            Directory.Move(away.ToString(), other.Root.ToString());
            staging.Contains(installation, live).Should().BeTrue();
            staging.Contains(installation, dead).Should().BeFalse();
            other.Contains(installation, dead).Should().BeTrue("a store whose filesystem is away is not swept");

            RunGc(staging);

            other.Contains(installation, live).Should().BeTrue();
            other.Contains(installation, dead).Should().BeFalse();
        }
        finally
        {
            temp.DeleteDirectory(recursive: true);
        }
    }

    [Fact]
    public async Task SweepDropsCopiesInTheStoreOfTheFilesystemTheGameLeft()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["mods/moved-game"], loadout, "Mods");
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            await tx.Commit();
        }
        var hash = Hash("mods/moved-game");

        using var stores = await TwoFilesystems.Create(serviceProvider, _fileStore, installation, hash);

        // The game now lives on the second filesystem; the copies on the first are what it left behind.
        RunGc(stores.Default, (_, _, _) => stores.Second);

        stores.Second.Contains(installation, hash).Should().BeTrue("deployed files link from the store of the filesystem the game is on");
        stores.First.Contains(installation, hash).Should().BeFalse("nothing deployed links to it any more");
        stores.Default.Contains(installation, hash).Should().BeFalse("nothing deployed links to it any more");
    }

    [Fact]
    public async Task SweepKeepsCopiesInTheStoreAFolderStillLinksFrom()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["moved/on-second", "kept/on-first"], loadout, "Mods");
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "moved"), StagingBackend, chosen: false);
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "kept"), StagingBackend, chosen: false);
            await tx.Commit();
        }
        var onSecond = Hash("moved/on-second");
        var onFirst = Hash("kept/on-first");

        using var stores = await TwoFilesystems.Create(serviceProvider, _fileStore, installation, onSecond, onFirst);

        RunGc(stores.Default, (_, _, folder) => folder.Path.Path.StartsWith("moved", StringComparison.Ordinal) ? stores.Second : stores.First);

        stores.Second.Contains(installation, onSecond).Should().BeTrue();
        stores.First.Contains(installation, onFirst).Should().BeTrue("a root on that filesystem still links from it");
        stores.First.Contains(installation, onSecond).Should().BeFalse();
        stores.Second.Contains(installation, onFirst).Should().BeFalse();
        stores.Default.Contains(installation, onSecond).Should().BeFalse();
        stores.Default.Contains(installation, onFirst).Should().BeFalse();
    }

    [Fact]
    public async Task SweepKeepsDefaultStoreCopiesOfFilesTheLookupSendsThereLikeSymlinks()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["mods/symlinked"], loadout, "Mods");
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            await tx.Commit();
        }
        var hash = Hash("mods/symlinked");

        using var stores = await TwoFilesystems.Create(serviceProvider, _fileStore, installation, hash);

        RunGc(stores.Default, (_, _, _) => stores.Default);

        stores.Default.Contains(installation, hash).Should().BeTrue("symlinks point into the default store");
        stores.First.Contains(installation, hash).Should().BeFalse();
        stores.Second.Contains(installation, hash).Should().BeFalse();
    }

    [Fact]
    public async Task SweepKeepsFilesInEveryStoreWhenTheLookupCannotSayWhereTheyLink()
    {
        var loadout = await CreateLoadout();
        var installation = loadout.InstallationId;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, ["mods/unlocated"], loadout, "Mods");
            _plans.Write(tx, Connection.Db, installation, new GamePath(LocationId.Game, "mods"), StagingBackend, chosen: false);
            await tx.Commit();
        }
        var hash = Hash("mods/unlocated");

        using var stores = await TwoFilesystems.Create(serviceProvider, _fileStore, installation, hash);

        RunGc(stores.Default, (_, _, _) => null);

        stores.Default.Contains(installation, hash).Should().BeTrue();
        stores.First.Contains(installation, hash).Should().BeTrue();
        stores.Second.Contains(installation, hash).Should().BeTrue();
    }

    // A default store and two others, each on a made-up filesystem (a temp directory the locator calls another device).
    private sealed class TwoFilesystems : IDisposable
    {
        private AbsolutePath _temp;

        public required ILooseStagingStore Default { get; init; }
        public required ILooseStagingStore First { get; init; }
        public required ILooseStagingStore Second { get; init; }

        public static async Task<TwoFilesystems> Create(IServiceProvider serviceProvider, IFileStore fileStore, GameInstallMetadataId installation, params FileIdentity[] hashes)
        {
            var fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
            var temp = fileSystem.GetKnownPath(KnownPath.TempDirectory).Combine($"gc-moved-game-{Guid.NewGuid():N}");
            var (first, second) = (temp.Combine("first"), temp.Combine("second"));
            first.CreateDirectory();
            second.CreateDirectory();

            var settings = NSubstitute.Substitute.For<ISettingsManager>();
            settings.Get<LooseStagingStoreSettings>().Returns(new LooseStagingStoreSettings
            {
                Location = new ConfigurablePath(null, temp.Combine("default").ToString()),
            });
            var locator = new DevicesLocator([(first, 2UL), (second, 3UL)]);
            var staging = new LooseStagingStore(settings, fileStore, fileSystem, locator, serviceProvider.GetRequiredService<ILogger<LooseStagingStore>>());
            var stores = new TwoFilesystems
            {
                _temp = temp,
                Default = staging,
                First = staging.ForRoot(first.Combine("game")),
                Second = staging.ForRoot(second.Combine("game")),
            };
            stores.First.Should().NotBeSameAs(staging);
            stores.Second.Should().NotBeSameAs(stores.First);

            foreach (var store in new[] { stores.Default, stores.First, stores.Second })
            {
                foreach (var hash in hashes) await store.Ensure(installation, hash);
            }
            return stores;
        }

        public void Dispose() => _temp.DeleteDirectory(recursive: true);
    }

    private sealed class DevicesLocator((AbsolutePath Root, ulong Device)[] mounts) : IFilesystemLocator
    {
        private (AbsolutePath Root, ulong Device)? Find(AbsolutePath path)
        {
            foreach (var mount in mounts)
            {
                if (path == mount.Root || path.InFolder(mount.Root)) return mount;
            }
            return null;
        }

        public ulong? DeviceOf(AbsolutePath path) => Find(path)?.Device ?? 1UL;

        public AbsolutePath? RootOf(AbsolutePath path) => Find(path)?.Root;
    }

    private sealed class MountLocator(AbsolutePath mount) : IFilesystemLocator
    {
        public ulong? DeviceOf(AbsolutePath path) => path == mount || path.InFolder(mount) ? 2UL : 1UL;

        public AbsolutePath? RootOf(AbsolutePath path) => mount;
    }

    private static void AddDiskState(ITransaction tx, GameInstallMetadataId installation, GamePath path, FileIdentity identity)
    {
        _ = new DiskStateEntry.New(tx, tx.TempId(DiskStateEntry.EntryPartition))
        {
            Path = path.ToGamePathParentTuple(installation),
            Identity = identity,
            XxHash3 = identity.XxHash3(),
            Size = Size.FromLong(1),
            LastModified = DateTimeOffset.UnixEpoch.UtcDateTime,
            GameId = installation,
        };
    }

    private void RunGc() => RunGc(_staging);

    private void RunGc(ILooseStagingStore staging, StagingStoreLookup? storeFor = null) => RunGarbageCollector.Do(_logger, _dataModelSettings.ArchiveLocations, _fileStore, Connection, staging, _plans, new HashSet<DeploymentBackendId> { StagingBackend }, storeFor);

    private static FileIdentity Hash(string content) => FileIdentity.XxHash3(Encoding.UTF8.GetBytes(content).xxHash3());

    public class Startup
    {
        public void ConfigureServices(IServiceCollection services) => DIHelpers.ConfigureServices(services);
    }
}
