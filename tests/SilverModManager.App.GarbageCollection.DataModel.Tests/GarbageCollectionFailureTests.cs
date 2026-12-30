using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Archives.Nx.Headers;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Paths.Extensions.Nx.FileProviders;
using SilverModManager.Abstractions.Loadouts.Deployment;
using SilverModManager.App.GarbageCollection.Nx;
using SilverModManager.DataModel;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Settings;
using SilverModManager.StandardGameLocators.TestHelpers.StubbedGames;

namespace SilverModManager.App.GarbageCollection.DataModel.Tests;

public class GarbageCollectionFailureTests(IServiceProvider serviceProvider, ISettingsManager settingsManager) : AGameTest<StubbedGame>(serviceProvider)
{
    private readonly NxFileStore _fileStore = serviceProvider.GetRequiredService<NxFileStore>();
    private readonly DataModelSettings _dataModelSettings = settingsManager.Get<DataModelSettings>();
    private readonly ILooseStagingStore _stagingStore = serviceProvider.GetRequiredService<ILooseStagingStore>();
    private readonly IDeploymentPlanStore _plans = serviceProvider.GetRequiredService<IDeploymentPlanStore>();
    private readonly ILogger _logger = serviceProvider.GetRequiredService<ILogger<GarbageCollectionFailureTests>>();

    [Fact]
    public async Task WhenDeletingSecondOldArchiveThrows_ReloadsCachesSoLiveFilesReadAndCollectedHashesAreGone()
    {
        var (archive1, live1, dead1) = await CreateArchiveWithLiveAndDeadFileAsync("archive1");
        var (archive2, live2, dead2) = await CreateArchiveWithLiveAndDeadFileAsync("archive2");
        archive1.Should().NotBe(archive2);

        var ourArchives = new HashSet<AbsolutePath> { archive1, archive2 };
        var deadByArchive = new Dictionary<AbsolutePath, StoredFile>
        {
            [archive1] = dead1,
            [archive2] = dead2,
        };

        var deleteCount = 0;
        AbsolutePath deletedArchive = default;
        AbsolutePath failedArchive = default;

        var act = () => RunGarbageCollector.Do(
            _logger,
            _dataModelSettings.ArchiveLocations,
            _fileStore,
            Connection,
            _stagingStore,
            _plans,
            new HashSet<DeploymentBackendId>(),
            storeFor: null,
            mountingBackends: null,
            repackArchive: null,
            deleteArchive: path =>
            {
                if (!ourArchives.Contains(path))
                {
                    path.Delete();
                    return;
                }

                deleteCount++;
                if (deleteCount == 1)
                {
                    deletedArchive = path;
                    path.Delete();
                    return;
                }

                failedArchive = path;
                throw new IOException("Simulated failure deleting second old archive");
            });

        act.Should().Throw<IOException>().WithMessage("Simulated failure deleting second old archive");
        deleteCount.Should().Be(2);
        deletedArchive.FileExists.Should().BeFalse("the first old archive was deleted before the failure");
        failedArchive.FileExists.Should().BeTrue("deleting the second old archive threw before unlinking it");

        // Every live hash must still read cleanly even though the first old archive is gone.
        var ct = TestContext.Current.CancellationToken;
        (await _fileStore.Load(live1.Identity, ct)).Should().Equal(live1.Bytes);
        (await _fileStore.Load(live2.Identity, ct)).Should().Equal(live2.Bytes);

        // The collected hash from the deleted archive must no longer be reported as present.
        var collected = deadByArchive[deletedArchive];
        (await _fileStore.HaveFile(collected.Identity)).Should().BeFalse();

        // A follow-up collection clears the remaining old archive and duplicate copy.
        RunGarbageCollector.Do(
            _logger,
            _dataModelSettings.ArchiveLocations,
            _fileStore,
            Connection,
            _stagingStore,
            _plans,
            new HashSet<DeploymentBackendId>());

        (await _fileStore.Load(live1.Identity, ct)).Should().Equal(live1.Bytes);
        (await _fileStore.Load(live2.Identity, ct)).Should().Equal(live2.Bytes);
        (await _fileStore.HaveFile(dead1.Identity)).Should().BeFalse();
        (await _fileStore.HaveFile(dead2.Identity)).Should().BeFalse();
        CountArchivesContaining(live1.Identity).Should().Be(1);
        CountArchivesContaining(live2.Identity).Should().Be(1);
        CountArchivesContaining(dead1.Identity).Should().Be(0);
        CountArchivesContaining(dead2.Identity).Should().Be(0);
    }

    [Fact]
    public async Task WhenSecondRepackThrows_LiveFilesStillReadAndNextCollectionDeduplicatesToOneArchiveEach()
    {
        var (archive1, live1, dead1) = await CreateArchiveWithLiveAndDeadFileAsync("repack1");
        var (archive2, live2, dead2) = await CreateArchiveWithLiveAndDeadFileAsync("repack2");
        archive1.Should().NotBe(archive2);

        var ourArchives = new HashSet<AbsolutePath> { archive1, archive2 };
        var repackCount = 0;

        var act = () => RunGarbageCollector.Do(
            _logger,
            _dataModelSettings.ArchiveLocations,
            _fileStore,
            Connection,
            _stagingStore,
            _plans,
            new HashSet<DeploymentBackendId>(),
            storeFor: null,
            mountingBackends: null,
            repackArchive: (progress, toArchive, toRemove, archive) =>
            {
                if (ourArchives.Contains(archive.FilePath))
                {
                    repackCount++;
                    if (repackCount == 2)
                        throw new IOException("Simulated failure repacking second archive");
                }

                NxRepacker.RepackArchive(progress, toArchive, toRemove, archive, false, out var newArchivePath);
                return newArchivePath;
            },
            deleteArchive: null);

        act.Should().Throw<IOException>().WithMessage("Simulated failure repacking second archive");
        repackCount.Should().Be(2);
        archive1.FileExists.Should().BeTrue("no old archive is deleted before all repacks finish");
        archive2.FileExists.Should().BeTrue("no old archive is deleted before all repacks finish");

        // Every live hash must still read cleanly after the failed repack.
        var ct = TestContext.Current.CancellationToken;
        (await _fileStore.Load(live1.Identity, ct)).Should().Equal(live1.Bytes);
        (await _fileStore.Load(live2.Identity, ct)).Should().Equal(live2.Bytes);

        // One archive was repacked before the throw, so its live hash temporarily sits in two archives.
        (CountArchivesContaining(live1.Identity) + CountArchivesContaining(live2.Identity)).Should().Be(3);

        // A subsequent GC run cleans up the duplicate and finishes collecting both archives.
        RunGarbageCollector.Do(
            _logger,
            _dataModelSettings.ArchiveLocations,
            _fileStore,
            Connection,
            _stagingStore,
            _plans,
            new HashSet<DeploymentBackendId>());

        (await _fileStore.Load(live1.Identity, ct)).Should().Equal(live1.Bytes);
        (await _fileStore.Load(live2.Identity, ct)).Should().Equal(live2.Bytes);
        (await _fileStore.HaveFile(dead1.Identity)).Should().BeFalse();
        (await _fileStore.HaveFile(dead2.Identity)).Should().BeFalse();
        CountArchivesContaining(live1.Identity).Should().Be(1);
        CountArchivesContaining(live2.Identity).Should().Be(1);
        CountArchivesContaining(dead1.Identity).Should().Be(0);
        CountArchivesContaining(dead2.Identity).Should().Be(0);
    }

    private async Task<(AbsolutePath ArchivePath, StoredFile Live, StoredFile Dead)> CreateArchiveWithLiveAndDeadFileAsync(string label)
    {
        var live = MakeFile($"{label}-live.txt", $"live-{label}-{Guid.NewGuid()}");
        var dead = MakeFile($"{label}-dead.txt", $"dead-{label}-{Guid.NewGuid()}");

        await _fileStore.BackupFiles(
        [
            new ArchivedFileEntry(new MemoryStreamFactory(live.Name, new MemoryStream(live.Bytes)), live.Identity, Size.FromLong(live.Bytes.Length)),
            new ArchivedFileEntry(new MemoryStreamFactory(dead.Name, new MemoryStream(dead.Bytes)), dead.Identity, Size.FromLong(dead.Bytes.Length)),
        ], token: TestContext.Current.CancellationToken);

        using (var tx = Connection.BeginTransaction())
        {
            _ = new LibraryFile.New(tx, out var id)
            {
                FileName = live.Name,
                Hash = live.Identity.XxHash3(),
                Size = Size.FromLong(live.Bytes.Length),
                LibraryItem = new LibraryItem.New(tx, id) { Name = live.Name },
            };
            await tx.Commit();
        }

        _fileStore.TryGetLocation(live.Identity, out var archivePath, out _).Should().BeTrue();
        return (archivePath, live, dead);
    }

    private int CountArchivesContaining(FileIdentity identity)
    {
        var targetHash = identity.XxHash3();
        var count = 0;
        foreach (var location in _dataModelSettings.ArchiveLocations)
        {
            var folder = location.ToPath(FileSystem);
            foreach (var archivePath in folder.EnumerateFiles("*.nx"))
            {
                var header = HeaderParser.ParseHeader(new FromAbsolutePathProvider { FilePath = archivePath });
                if (header.Entries.Any(e => Hash.From(e.Hash) == targetHash))
                    count++;
            }
        }

        return count;
    }

    private static StoredFile MakeFile(string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new StoredFile(name, bytes, FileIdentity.XxHash3(bytes.AsSpan().xxHash3()));
    }

    private sealed record StoredFile(string Name, byte[] Bytes, FileIdentity Identity);

    public class Startup
    {
        // https://github.com/pengweiqhca/Xunit.DependencyInjection?tab=readme-ov-file#3-closest-startup
        // Gives this test class its own isolated file store and database instead of sharing the assembly-wide Startup.
        public void ConfigureServices(IServiceCollection services) => DIHelpers.ConfigureServices(services);
    }
}
