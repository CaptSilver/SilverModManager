using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.DTOs;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.ModUpdates;
using SilverModManager.Networking.ModUpdates.Mixins;
using SilverModManager.Networking.ModUpdates.Traits;
using SilverModManager.Networking.NexusWebApi.Errors;
using SilverModManager.Networking.NexusWebApi.Extensions;
using SilverModManager.Sdk.NexusModsApi;

namespace SilverModManager.Networking.NexusWebApi;

/// <summary>
/// Utility class that encapsulates the logic for running the actual update check.
/// </summary>
public static class RunUpdateCheck
{
    // Each page costs two GraphQL requests; this many pages in flight keeps a burst small enough for the limiter's reserve to hold.
    private const int MaxConcurrentPages = 4;

    /// <summary>
    /// Identifies all mod pages whose information needs refreshed.
    /// </summary>
    public static async Task<PerFeedCacheUpdaterResult<PageMetadataMixin>> CheckForModPagesWhichNeedUpdating(IDb db, INexusApiClient apiClient, IGameDomainToGameIdMappingCache mappingCache, CancellationToken cancellationToken = default)
    {
        // Extract all GameDomain(s)
        var modPages = PageMetadataMixin.EnumerateDatabaseEntries(db).ToArray();
        var gameIds = modPages.Select(x => (x.GetModPageId().GameId)).Distinct().ToArray();
        
        // Note: The v1Timespan accounts for 1 month minus 5 minutes
        //  - We use 28 days because February is the shortest month at 28.
        //  - Serverside caches for 5 minutes, so we subtract that. 
        var v1Timespan = TimeSpan.FromDays(28).Subtract(TimeSpan.FromMinutes(5));
        var updater = new MultiFeedCacheUpdater<PageMetadataMixin>(modPages, v1Timespan);

        foreach (var gameId in gameIds)
        {
            // Note (sewer): We need to update to V2 stat.
            var gameDomain = mappingCache[gameId].Value;
            Response<ModUpdate[]> modUpdates;
            try
            {
                modUpdates = await apiClient.ModUpdatesAsync(gameDomain, PastTime.Month, cancellationToken);
            }
            catch (NexusRateLimitedException)
            {
                // The games fetched so far stay in the result; the rest are asked about on the next check.
                return updater.BuildFlattened(v1Timespan).WithResultStatus(CacheUpdaterResultStatus.RateLimited);
            }
            var updateResults = ModFeedItemUpdateMixin.FromUpdateResults(modUpdates.Data, gameId);
            updater.Update(updateResults);
        }
        
        return updater.BuildFlattened(v1Timespan);
    }

    /// <summary>
    /// Updates the metadata for mod pages returned from the <see cref="CheckForModPagesWhichNeedUpdating"/> API call.
    /// </summary>
    /// <param name="rateLimiter">When it reports background requests blocked, no further page is started.</param>
    /// <returns>
    /// True when the run stopped because Nexus Mods is limiting requests. The pages that finished are kept, the others
    /// are not stamped and stay due for the next check.
    /// </returns>
    public static async Task<bool> UpdateModFilesForOutdatedPages(
        IDb db,
        ITransaction tx,
        ILogger logger,
        IGraphQlClient graphQlClient,
        PerFeedCacheUpdaterResult<PageMetadataMixin> result,
        CancellationToken cancellationToken,
        NexusRateLimiter? rateLimiter = null)
    {
        // Note(sewer): Undetermined items may be removed items from the site; or
        // caused by programmer error, so we should log these whenever possible,
        // but they should not cause a critical error; in case it's simply the result
        // of mod removal such as DMCA takedown.
        
        // Note(sewer): The semaphore below limits the maximum number of requests to the Nexus API
        // (UpdateModPage) that can be in transit at any time. i.e., We will process max
        // 'semaphoreCount' requests at a time. The number specified in the constructor
        // is the maximum number of requests that can be in transit at any given time.
        // The limiter stops new pages once the Nexus budget is down to its reserve, so this
        // only bounds how much a burst can overshoot that check.
        //
        // When this code is important is if the user doesn't use the App for a long time,
        // i.e. past the cache expiry time. Currently, that's 28 days. Past that point,
        // when checking for an update, all the mod pages will need refreshing; 
        // which will kick in this rate limiter. Otherwise, outside of that, concurrent
        // requests here are very unlikely.
        using var semaphore = new SemaphoreSlim(MaxConcurrentPages);
        var tasks = new List<Task>();
        var stoppedByRateLimit = false;

        // Helper function to process a single mixin with error handling
        async Task ProcessMixin(SemaphoreSlim sema, PageMetadataMixin mixin, bool isUndetermined)
        {
            var isTaken = false;
            try
            {
                isTaken = await sema.WaitAsync(Timeout.Infinite, cancellationToken);
                if (rateLimiter?.BackgroundBlocked == true)
                {
                    stoppedByRateLimit = true;
                    return;
                }

                await UpdateModPage(db, tx,
                    logger,
                    graphQlClient,
                    mixin,
                    cancellationToken
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller commits the shared transaction once this returns, so a cancelled refresh must
                // surface; swallowing it would commit pages whose file lists were never brought up to date.
                throw;
            }
            catch (Exception e) when (e is NexusRateLimitedException || e.InnerException is NexusRateLimitedException)
            {
                // Not a failure of this page: Nexus asked to be left alone, and the page stays due.
                stoppedByRateLimit = true;
            }
            catch (Exception e)
            {
                if (isUndetermined)
                {
                    var id = mixin.GetModPageId();
                    logger.LogError(e, "Failed to update metadata for Mod (GameID: {Page}, ModId: {ModId})", id.GameId, id.ModId);
                }
                else
                {
                    // Rethrow for non-undetermined items as these should be truly exceptional
                    throw;
                }
            }
            finally
            {
                if (isTaken)
                    sema.Release();
            }
        }

        // Process undetermined items
        foreach (var mixin in result.UndeterminedItems)
        {
            tasks.Add(ProcessMixin(semaphore, mixin, true));
        }

        // Process out of date items
        foreach (var mixin in result.OutOfDateItems)
        {
            tasks.Add(ProcessMixin(semaphore, mixin, false));
        }

        // Wait for all tasks to complete
        await Task.WhenAll(tasks);
        return stoppedByRateLimit;
    }

    private static async Task UpdateModPage(
        IDb db,
        ITransaction tx,
        ILogger logger,
        IGraphQlClient graphQlClient,
        PageMetadataMixin mixin,
        CancellationToken cancellationToken = default)
    {
        var uid = mixin.GetModPageId();

        // A page Nexus no longer serves (removed, hidden, taken down) is skipped and stays due for the next check;
        // throwing would fail every other page's refresh along with it.
        var modResult = await graphQlClient.QueryMod(uid.ModId, uid.GameId, cancellationToken);
        if (!modResult.TryGetData(out var mod))
        {
            logger.LogWarning("Skipping update of Mod (GameID: {GameId}, ModId: {ModId}): Nexus Mods did not return the page ({Errors})", uid.GameId, uid.ModId, DescribeErrors(modResult));
            return;
        }

        var modFilesResult = await graphQlClient.QueryModFiles(uid.ModId, uid.GameId, cancellationToken: cancellationToken);
        if (!modFilesResult.TryGetData(out var modFiles))
        {
            logger.LogWarning("Skipping update of Mod (GameID: {GameId}, ModId: {ModId}): Nexus Mods did not return its files ({Errors})", uid.GameId, uid.ModId, DescribeErrors(modFilesResult));
            return;
        }

        // Stamp the page as refreshed only now that its files are in hand.
        mod.Resolve(db, tx, setFilesTimestamp: true);

        var pageEntityId = mixin.GetModPageEntityId();
        foreach (var modFile in modFiles)
        {
            modFile.Resolve(db, tx, pageEntityId);
        }
    }

    private static string DescribeErrors(IGraphQlResult result)
        => string.Join("; ", result.Errors.Select(e => e.Value.Message));

    /// <summary>
    /// Returns all files which have a 'newer' date than the current one.
    /// </summary>
    /// <remarks>
    ///     The returned items are returned in descending order, from newest to oldest.
    /// </remarks>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetNewerFilesForExistingFile(IDb db, FileUid fileUid)
    {
        var metadata = NexusModsFileMetadata.FindByUid(db, fileUid).First();
        return GetNewerFilesForExistingFile(metadata);
    } 
    
    /// <summary>
    /// Returns all files which have a 'newer' date than the current one.
    /// </summary>
    /// <remarks>
    ///     The returned items are returned in descending order, from newest to oldest.
    /// </remarks>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetNewerFilesForExistingFile(NexusModsFileMetadata.ReadOnly file, bool frozen = false) 
        => GetNewerFilesForExistingFile(new ModFileMetadataMixin(file), frozen).Select(x => ((ModFileMetadataMixin)x).Metadata);

    /// <summary>
    /// Returns all files which have a 'newer' date than the current one and are the same variant of the mod
    /// (see <see cref="VariantKey"/>), so a sibling download on the same page is never an update.
    /// </summary>
    /// <param name="file">The file to look for updates of.</param>
    /// <param name="frozen">The file is pinned and must not move, so nothing counts as an update.</param>
    /// <remarks>
    ///     The returned items are returned in descending order, from newest to oldest.
    /// </remarks>
    public static IEnumerable<IAmAModFile> GetNewerFilesForExistingFile(IAmAModFile file, bool frozen = false)
    {
        if (frozen) return [];

        // Get all other files from the same mod page
        return file.OtherFilesInSameModPage
            .Where(otherFile =>
                // Must be uploaded later
                // Note(sewer):
                //
                //     In future we might check version too, but this may
                //     be a bit unreliable in cases where versions have
                //     a suffix and non-suffix variants. So these items would
                //     need to be put into a different group/pool to match from.
                //
                //     Because, when mapped to SemVer, the suffix would be
                //     interpreted as a pre-release, and an item without a suffix
                //     may be assumed as a more recent version.
                otherFile.UploadedAt > file.UploadedAt &&
                IsSameVariant(file, otherFile)
            )
            .OrderByDescending(x => x.UploadedAt);
    }

    /// <summary>
    /// Whether two files of one mod page are the same variant. The variant key handles the machine-written
    /// parts of Nexus file names (timestamps, tokens, epochs); the fuzzy name stays as a second way to match
    /// because it also folds underscores into spaces and strips version text wherever it sits in the name.
    /// </summary>
    private static bool IsSameVariant(IAmAModFile a, IAmAModFile b)
        => VariantKey.Of(a.Name, a.Version) == VariantKey.Of(b.Name, b.Version)
           || FuzzySearch.NormalizeFileName(a.Name, a.Version)
               .Equals(FuzzySearch.NormalizeFileName(b.Name, b.Version), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns all file versions of a given file, including:
    /// - Current (itself) 
    /// - All older versions
    /// - All newer versions
    /// 
    /// Matching by <see cref="VariantKey"/>.
    /// </summary>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetAllVersionsForExistingFile(NexusModsFileMetadata.ReadOnly file)
    {
        var mixin = new ModFileMetadataMixin(file);
        // Collect matching versions, include current file, then sort by upload date
        return mixin.OtherFilesInSameModPage
            .Where(f => IsSameVariant(mixin, f))
            .Select(f => ((ModFileMetadataMixin)f).Metadata)
            .Append(file)
            .OrderBy(f => f.UploadedAt);
    }

    /// <summary>
    /// Returns all file versions for a file identified by UID; including itself.
    /// </summary>
    public static IEnumerable<NexusModsFileMetadata.ReadOnly> GetAllVersionsForExistingFile(IDb db, FileUid fileUid)
    {
        var metadata = NexusModsFileMetadata.FindByUid(db, fileUid).First();
        return GetAllVersionsForExistingFile(metadata);
    }
}
