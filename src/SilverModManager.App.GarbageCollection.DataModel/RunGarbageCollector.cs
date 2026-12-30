using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Loadouts.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.App.GarbageCollection.Nx;
using SilverModManager.App.GarbageCollection.Structs;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Threading;

namespace SilverModManager.App.GarbageCollection.DataModel;

/// <summary>
/// Utility class for running the garbage collector against the DataModel and
/// Nx archives.
/// </summary>
public static class RunGarbageCollector
{
    private static readonly AsyncFriendlyReaderWriterLock _gcLock = new();

    internal delegate AbsolutePath RepackArchiveDelegate(
        IProgress<double> progress,
        List<Hash> toArchive,
        List<Hash> toRemove,
        ArchiveReference<NxParsedHeaderState> archive);

    /// <summary/>
    /// <param name="logger"></param>
    /// <param name="archiveLocations">The archive locations, usually obtained from 'DataModelSettings'.</param>
    /// <param name="store">The <see cref="IFileStore"/> that requires locking for concurrent access.</param>
    /// <param name="connection">The MneumonicDB <see cref="IConnection"/> to the DataModel.</param>
    /// <param name="stagingStore">The loose staging store, swept of files no loadout or disk state needs.</param>
    /// <param name="plans">Reads which backend deploys each root of an installation.</param>
    /// <param name="stagingBackends">The backends that deploy from <paramref name="stagingStore"/>.</param>
    /// <param name="storeFor">Finds the staging store a folder's deployed files link from. Without it, a staged file is kept in every store.</param>
    /// <param name="mountingBackends">The backends that serve a root through a mount; the files their manifests name stay staged.</param>
    public static void Do(
        ILogger logger,
        Span<ConfigurablePath> archiveLocations,
        IFileStore store,
        IConnection connection,
        ILooseStagingStore stagingStore,
        IDeploymentPlanStore plans,
        IReadOnlySet<DeploymentBackendId> stagingBackends,
        StagingStoreLookup? storeFor = null,
        IReadOnlyDictionary<DeploymentBackendId, IMountingDeploymentBackend>? mountingBackends = null)
        => Do(logger, archiveLocations, store, connection, stagingStore, plans, stagingBackends, storeFor, mountingBackends,
            repackArchive: null, deleteArchive: null);

    internal static void Do(
        ILogger logger,
        Span<ConfigurablePath> archiveLocations,
        IFileStore store,
        IConnection connection,
        ILooseStagingStore stagingStore,
        IDeploymentPlanStore plans,
        IReadOnlySet<DeploymentBackendId> stagingBackends,
        StagingStoreLookup? storeFor,
        IReadOnlyDictionary<DeploymentBackendId, IMountingDeploymentBackend>? mountingBackends,
        RepackArchiveDelegate? repackArchive,
        Action<AbsolutePath>? deleteArchive)
    {
        // See 'SAFETY' comment below for explanation of 'gcLock'
        using var gcLock = _gcLock.WriteLock();
        var toUpdateInDataStore = new List<ToUpdateInDataStoreEntry>();
        var repack = repackArchive ?? DefaultRepack;
        var delete = deleteArchive ?? DeleteArchive;

        logger.LogInformation("Running garbage collector");
        using (store.WriteLock())
        {
            // Watches pins from before the archives are listed until the caches are reloaded; disposed with the lock.
            using var pins = FileStorePins.BeginCollection();
            var gc = new ArchiveGarbageCollector<NxParsedHeaderState, FileEntryWrapper>();
            DataStoreNxArchiveFinder.FindAllArchives(archiveLocations, gc);
            DataStoreReferenceMarker.MarkUsedFiles(connection, gc);

            // Anything a job pinned while the mark ran may be in no snapshot yet. Sealing also makes new pins wait
            // for the rewrite to finish.
            foreach (var identity in pins.Seal())
                gc.AddReferencedFile(identity);
            // Reload caches even if repacking or deleting an old archive throws partway through; otherwise the
            // store index can keep pointing at an already-deleted archive and report collected hashes as present.
            try
            {
                gc.CollectGarbage(new Progress<double>(), (progress, toArchive, toRemove, archive) =>
                {
                    logger.LogInformation("Repacking archive {From} files to {To}", toRemove.Count, toArchive.Count);
                    var newArchivePath = repack(progress, toArchive, toRemove, archive);
                    toUpdateInDataStore.Add(new ToUpdateInDataStoreEntry(toRemove, archive.FilePath, newArchivePath));
                });

                // Note(sewer):
                // SAFETY: There is a small risk here that we experience a power outage, or crash when deleting these
                // store paths. In such a case, there may be multiple copies of a file in the store with a given hash.
                // This is not a problem, since the DataStore will only ever use one of them.
                // This is accounted for in `ReloadCaches`.
                foreach (var entry in toUpdateInDataStore)
                {
                    // Delete original archive. At this point, all hashes in here have been repacked
                    // and are no longer in use.
                    delete(entry.OldFilePath);
                }
            }
            finally
            {
                store.ReloadCaches();
            }
        }

        // Outside the archive lock on purpose: an apply holds the staging store and then reads the
        // archives to extract, so sweeping (which waits for that hold) while holding the archive write
        // lock would leave each side waiting for the other. 'gcLock' still keeps runs apart. Liveness is
        // read inside Sweep, after the holds are gone, so it includes what the apply just committed.
        var swept = stagingStore.Sweep(() => StagingReferenceMarker.LiveHashes(connection.Db, plans, stagingBackends, storeFor, mountingBackends));
        if (swept > 0)
            logger.LogInformation("Removed {Count} unused files from the loose staging store", swept);
    }

    private static AbsolutePath DefaultRepack(
        IProgress<double> progress,
        List<Hash> toArchive,
        List<Hash> toRemove,
        ArchiveReference<NxParsedHeaderState> archive)
    {
        NxRepacker.RepackArchive(progress, toArchive, toRemove, archive, false, out var newArchivePath);
        return newArchivePath;
    }

    private static void DeleteArchive(AbsolutePath path) => path.Delete();

    private record struct ToUpdateInDataStoreEntry(List<Hash> ToRemove, AbsolutePath OldFilePath, AbsolutePath NewFilePath);
}
