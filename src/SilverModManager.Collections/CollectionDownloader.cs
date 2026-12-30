using System.Diagnostics;
using System.Reactive.Linq;
using DynamicData;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Sdk.Settings;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.DatomIterators;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.MnemonicDB.Abstractions.Query;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using SilverModManager.Networking.NexusWebApi;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;
using OneOf;
using Reloaded.Memory.Extensions;
using SilverModManager.Sdk.Library;

namespace SilverModManager.Collections;

/// <summary>
/// Methods for collection downloads.
/// </summary>
[PublicAPI]
public class CollectionDownloader
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger _logger;
    private readonly IConnection _connection;
    private readonly ILoginManager _loginManager;
    private readonly TemporaryFileManager _temporaryFileManager;
    private readonly NexusModsLibrary _nexusModsLibrary;
    private readonly ILibraryService _libraryService;
    private readonly IOSInterop _osInterop;
    private readonly HttpClient _httpClient;
    private readonly IJobMonitor _jobMonitor;
    private readonly IGameDomainToGameIdMappingCache _mappingCache;

    /// <summary>
    /// Constructor.
    /// </summary>
    public CollectionDownloader(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetRequiredService<ILogger<CollectionDownloader>>();
        _connection = serviceProvider.GetRequiredService<IConnection>();
        _loginManager = serviceProvider.GetRequiredService<ILoginManager>();
        _temporaryFileManager = serviceProvider.GetRequiredService<TemporaryFileManager>();
        _nexusModsLibrary = serviceProvider.GetRequiredService<NexusModsLibrary>();
        _libraryService = serviceProvider.GetRequiredService<ILibraryService>();
        _osInterop = serviceProvider.GetRequiredService<IOSInterop>();
        _httpClient = serviceProvider.GetRequiredService<HttpClient>();
        _jobMonitor = serviceProvider.GetRequiredService<IJobMonitor>();
        _mappingCache = serviceProvider.GetRequiredService<IGameDomainToGameIdMappingCache>();
    }

    internal IDb CurrentDb => _connection.Db;

    /// <summary>
    /// Gets or adds a revision. The collection file, when it has to be downloaded, is for the game of <paramref name="target"/>.
    /// </summary>
    public async ValueTask<CollectionRevisionMetadata.ReadOnly> GetOrAddRevision(CollectionSlug slug, RevisionNumber revisionNumber, LoadoutId target, CancellationToken cancellationToken)
    {
        var revisions = CollectionRevisionMetadata
            .FindByRevisionNumber(_connection.Db, revisionNumber)
            .Where(r => r.Collection.Slug == slug);

        if (revisions.TryGetFirst(out var revision)) return revision;

        await using var destination = _temporaryFileManager.CreateFile();
        var downloadJob = _nexusModsLibrary.CreateCollectionDownloadJob(destination, slug, revisionNumber, CancellationToken.None);
        _logger.LogDebug("Downloading revision {Revision} of collection `{Slug}` to add it to the library", revisionNumber, slug);

        var libraryFile = await _libraryService.AddDownload(downloadJob, new CollectionAcquisition(target));
        _logger.LogDebug("Added revision {Revision} of collection `{Slug}` to the library as {File}", revisionNumber, slug, libraryFile.Id);

        if (!libraryFile.TryGetAsNexusModsCollectionLibraryFile(out var collectionFile))
            throw new InvalidOperationException("The library file is not a NexusModsCollectionLibraryFile");

        revision = await _nexusModsLibrary.GetOrAddCollectionRevision(collectionFile, slug, revisionNumber, cancellationToken);
        return revision;
    }

    record DirectDownloadResult(bool CanDownload, Optional<RelativePath> FileName = default)
    {
        public static readonly DirectDownloadResult Unable = new(CanDownload: false);
    };

    private async ValueTask<DirectDownloadResult> CanDirectDownload(
        CollectionDownloadExternal.ReadOnly download,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug("Testing if `{Uri}` can be downloaded directly", download.Uri);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, download.Uri);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken: cancellationToken);
            if (!response.IsSuccessStatusCode) return DirectDownloadResult.Unable;

            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is null || !contentType.StartsWith("application/"))
            {
                _logger.LogInformation("Download at `{Uri}` can't be downloaded automatically because Content-Type `{ContentType}` doesn't indicate a binary download", download.Uri, contentType);
                return DirectDownloadResult.Unable;
            }

            if (!response.Content.Headers.ContentLength.HasValue)
            {
                _logger.LogInformation("Download at `{Uri}` can't be downloaded automatically because the response doesn't have a Content-Length", download.Uri);
                return DirectDownloadResult.Unable;
            }

            var size = Size.FromLong(response.Content.Headers.ContentLength.Value);
            if (size != download.Size)
            {
                _logger.LogWarning("Download at `{Uri}` can't be downloaded automatically because the Content-Length `{ContentLength}` doesn't match the expected size `{ExpectedSize}`", download.Uri, size, download.Size);
                return DirectDownloadResult.Unable;
            }

            var contentDispositionFileName = response.Content.Headers.ContentDisposition?.FileName;
            var fileName = contentDispositionFileName is null ? Optional<RelativePath>.None : RelativePath.FromUnsanitizedInput(contentDispositionFileName);

            return new DirectDownloadResult(CanDownload: true, FileName: fileName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or OperationCanceledException || TimeoutDetection.HasTimeoutInChain(e))
        {
            _logger.LogWarning(e, "Transport or timeout error while checking if `{Uri}` can be downloaded directly", download.Uri);
            throw;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while checking if `{Uri}` can be downloaded directly", download.Uri);
            return DirectDownloadResult.Unable;
        }
    }

    /// <summary>
    /// Downloads an external file for the game of <paramref name="target"/>.
    /// </summary>
    public async ValueTask Download(CollectionDownloadExternal.ReadOnly download, LoadoutId target, CancellationToken cancellationToken)
    {
        var result = await CanDirectDownload(download, cancellationToken);
        if (result.CanDownload)
        {
            _logger.LogInformation("Downloading external file directly at `{Uri}` (`{Hash}`)", download.Uri, download.Md5);

            if (download.Rebase(_connection.Db).IsManualOnly)
            {
                using var tx = _connection.BeginTransaction();
                tx.Retract(download.Id, CollectionDownloadExternal.ManualOnly, Null.Instance);
                await tx.Commit();
            }

            var job = ExternalDownloadJob.Create(
                _serviceProvider,
                download.Uri,
                download.Md5,
                logicalFileName: download.AsCollectionDownload().Name,
                fileName: result.FileName
            );

            await _libraryService.AddDownload(job, new CollectionAcquisition(target));
        }
        else
        {
            _logger.LogInformation("Unable to direct download `{Uri}` (`{Hash}`)", download.Uri, download.Md5);
            if (download.Rebase(_connection.Db).IsManualOnly) return;

            using var tx = _connection.BeginTransaction();
            tx.Add(download.Id, CollectionDownloadExternal.ManualOnly, Null.Instance);
            await tx.Commit();
        }
    }

    /// <summary>
    /// Downloads a file from nexus mods for premium users or opens the download page in the browser. A download is for
    /// the game of <paramref name="target"/>.
    /// </summary>
    /// <exception cref="LoadoutVerbRefusedException">Nobody is signed in, or Nexus Mods did not answer.</exception>
    public async ValueTask Download(CollectionDownloadNexusMods.ReadOnly download, LoadoutId target, CancellationToken cancellationToken)
    {
        var account = await NexusAccountLookup.Current(_loginManager, cancellationToken);
        if (account is NexusAccountKind.SignedOut)
        {
            _logger.LogWarning("Not downloading a Nexus Mods file: not signed in");
            throw new LoadoutVerbRefusedException("Sign in to Nexus Mods to download this file.", "Sign in to Nexus Mods");
        }

        if (account is NexusAccountKind.Premium)
        {
            await using var tempPath = _temporaryFileManager.CreateFile();
            var job = await _nexusModsLibrary.CreateDownloadJob(tempPath, download.FileMetadata, cancellationToken: cancellationToken);
            await _libraryService.AddDownload(job, new CollectionAcquisition(target));
        }
        else
        {
            var domain = _mappingCache[download.FileUid.GameId];
            _osInterop.OpenUri(NexusModsUrlBuilder.GetFileDownloadUri(domain, download.ModUid.ModId, download.FileUid.FileId, useNxmLink: true));
        }
    }

    /// <summary>
    /// Returns an observable with the number of downloaded items.
    /// </summary>
    public IObservable<int> DownloadedItemCountObservable(CollectionRevisionMetadata.ReadOnly revisionMetadata, ItemType itemType)
    {
        return _connection
            .ObserveDatoms(CollectionDownload.CollectionRevision, revisionMetadata)
            .AsEntityIds()
            .Transform(datom => CollectionDownload.Load(_connection.Db, datom.E))
            .FilterImmutable(download => DownloadMatchesItemType(download, itemType))
            .TransformOnObservable(download => GetStatusObservable(download, Observable.Return(Optional<CollectionGroup.ReadOnly>.None)))
            .FilterImmutable(static status => status.IsDownloaded() && !status.IsBundled())
            .QueryWhenChanged(query => query.Count)
            .Prepend(0);
    }

    /// <summary>
    /// Counts the items.
    /// </summary>
    public static int CountItems(CollectionRevisionMetadata.ReadOnly revisionMetadata, ItemType itemType)
    {
        return revisionMetadata.Downloads
            .Where(download => DownloadMatchesItemType(download, itemType))
            .Count(download => download.IsCollectionDownloadNexusMods() || download.IsCollectionDownloadExternal());
    }

    /// <summary>
    /// Returns whether the item matches the given item type.
    /// </summary>
    internal static bool DownloadMatchesItemType(CollectionDownload.ReadOnly download, ItemType itemType)
    {
        if (download.IsOptional && itemType.HasFlagFast(ItemType.Optional)) return true;
        if (download.IsRequired && itemType.HasFlagFast(ItemType.Required)) return true;
        return false;
    }

    /// <summary>
    /// Checks whether the items in the collection were downloaded.
    /// </summary>
    public static bool IsFullyDownloaded(CollectionDownload.ReadOnly[] items, IDb db)
    {
        return items.All(download => GetStatus(download, db).IsDownloaded());
    }
    
    public static bool IsFullyInstalled(CollectionDownload.ReadOnly[] items, Optional<CollectionGroup.ReadOnly> collectionGroup, IDb db)
    {
        return items.All(download => GetStatus(download, collectionGroup, db).IsInstalled(out _));
    }

    [Flags, PublicAPI]
    public enum ItemType
    {
        Required = 1,
        Optional = 2,
    };

    /// <summary>
    /// Downloads everything in the revision, for the game of <paramref name="target"/>.
    /// </summary>
    public async ValueTask<DownloadCollectionResult> DownloadItems(
        CollectionRevisionMetadata.ReadOnly revisionMetadata,
        ItemType itemType,
        IDb db,
        LoadoutId target,
        CancellationToken cancellationToken = default)
    {
        var job = new DownloadCollectionJob
        {
            Downloader = this,
            Logger = _serviceProvider.GetRequiredService<ILogger<DownloadCollectionJob>>(),
            RevisionMetadata = revisionMetadata,
            Db = db,
            Target = target,
            ItemType = itemType,
            MaxDegreeOfParallelism = _serviceProvider.GetRequiredService<ISettingsManager>().Get<DownloadSettings>().MaxParallelDownloads,
        };

        return await _jobMonitor.Begin<DownloadCollectionJob, DownloadCollectionResult>(job);
    }

    /// <summary>
    /// Checks whether the collection is installed.
    /// </summary>
    public IObservable<bool> IsCollectionInstalledObservable(
        CollectionRevisionMetadata.ReadOnly revision, 
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable, 
        ItemType itemType = ItemType.Required)
    {
        var observables = revision.Downloads
            .Where(download => DownloadMatchesItemType(download, itemType))
            .Select(download => GetStatusObservable(download, groupObservable).Select(static status => status.IsInstalled(out _)))
            .ToArray();

        if (observables.Length == 0) return groupObservable.Select(static optional => optional.HasValue);
        return observables.CombineLatest(static list => list.All(static installed => installed));
    }

    /// <summary>
    /// Like <see cref="IsCollectionInstalledObservable"/>, but a mod that is waiting for review counts as done. Required
    /// rows are never dismissed, so <paramref name="acceptDismissed"/> only matters for <see cref="ItemType.Optional"/>:
    /// the "all optional mods done" test accepts a dismissed row, every other caller does not.
    /// </summary>
    public IObservable<bool> IsCollectionInstalledOrPendingObservable(
        CollectionRevisionMetadata.ReadOnly revision,
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable,
        ItemType itemType = ItemType.Required,
        bool acceptDismissed = false)
    {
        var downloads = revision.Downloads
            .Where(download => DownloadMatchesItemType(download, itemType))
            .ToArray();

        if (downloads.Length == 0) return groupObservable.Select(static optional => optional.HasValue);

        var installed = downloads
            .Select(download => GetStatusObservable(download, groupObservable).Select(static status => status.IsInstalled(out _)))
            .CombineLatest(static list => list.ToArray());
        var rows = groupObservable
            .Select(group => group.HasValue
                ? PendingInstalls.Observe(_connection, group.Value.Id)
                : Observable.Return(Array.Empty<NexusCollectionPendingInstall.ReadOnly>()))
            .Switch();

        return installed.CombineLatest(rows, (installedFlags, pendingRows) =>
        {
            var waiting = pendingRows
                .Where(row => acceptDismissed || !PendingInstalls.IsDismissed(row))
                .Select(static row => row.DownloadId)
                .ToHashSet();
            for (var i = 0; i < downloads.Length; i++)
            {
                if (!installedFlags[i] && !waiting.Contains(CollectionDownloadId.From(downloads[i].Id))) return false;
            }
            return true;
        });
    }

    /// <summary>
    /// Emits whether the left menu lists <paramref name="group"/> as an installed collection: every required mod of the
    /// revision it is on is installed in it or waiting for review.
    /// </summary>
    public IObservable<bool> IsListedAsInstalledObservable(NexusCollectionLoadoutGroup.ReadOnly group)
    {
        var groupObservable = Observable.Return(Optional<CollectionGroup.ReadOnly>.Create(group.AsCollectionGroup()));
        // An update switches the group to another revision in place; judged by the revision it had when first listed,
        // the group would read as missing the mods the update replaced.
        return _connection.ObserveDatoms(NexusCollectionLoadoutGroup.Revision)
            .QueryWhenChanged(_ => NexusCollectionLoadoutGroup.Load(_connection.Db, group.Id))
            .Prepend(NexusCollectionLoadoutGroup.Load(_connection.Db, group.Id))
            .Where(static current => current.IsValid())
            .Select(static current => current.Revision.Id)
            .DistinctUntilChanged()
            .Select(revision => IsCollectionInstalledOrPendingObservable(CollectionRevisionMetadata.Load(_connection.Db, revision), groupObservable))
            .Switch();
    }

    /// <summary>
    /// Emits whether the left menu offers <paramref name="revision"/> for install into <paramref name="loadout"/>: it isn't
    /// installed there, and it isn't an older revision of a collection the loadout has updated past.
    /// </summary>
    public IObservable<bool> IsOfferedForInstallObservable(CollectionRevisionMetadata.ReadOnly revision, LoadoutId loadout)
    {
        var groupObservable = GetCollectionGroupObservable(revision, loadout);
        var isNotInstalledObservable = IsCollectionInstalledOrPendingObservable(revision, groupObservable).Select(static isInstalled => !isInstalled);
        // An update leaves the old revision behind with nothing installed from it; listing it would show the
        // collection twice under one name.
        var isSupersededObservable = CollectionUpdater.ObserveIsSuperseded(_connection, revision, loadout);
        return isNotInstalledObservable.CombineLatest(isSupersededObservable, static (isNotInstalled, isSuperseded) => isNotInstalled && !isSuperseded);
    }

    /// <summary>
    /// Returns all missing downloads and Uris.
    /// </summary>
    public IReadOnlyList<(CollectionDownload.ReadOnly Download, Uri Uri)> GetMissingDownloadLinks(CollectionRevisionMetadata.ReadOnly revision, IDb db, ItemType itemType = ItemType.Required)
    {
        var results = new List<(CollectionDownload.ReadOnly Download, Uri Uri)>();
        var downloads = GetItems(revision, itemType).Where(download => GetStatus(download, db).IsNotDownloaded());

        foreach (var download in downloads)
        {
            if (download.TryGetAsCollectionDownloadNexusMods(out var nexusModsDownload))
            {
                var domain = _mappingCache[nexusModsDownload.FileUid.GameId];
                var uri = NexusModsUrlBuilder.GetFileDownloadUri(domain, nexusModsDownload.ModUid.ModId, nexusModsDownload.FileUid.FileId, useNxmLink: false);
                results.Add((download, uri));
            } else if (download.TryGetAsCollectionDownloadExternal(out var externalDownload))
            {
                results.Add((download, externalDownload.Uri));
            }
        }

        return results;
    }

    private static CollectionDownloadStatus GetStatus(CollectionDownloadBundled.ReadOnly download, Optional<CollectionGroup.ReadOnly> collectionGroup, IDb db)
    {
        if (!collectionGroup.HasValue) return new CollectionDownloadStatus.Bundled();

        var entityIds = db.Datoms(
            (NexusCollectionBundledLoadoutGroup.BundleDownload, download),
            (LoadoutItem.ParentId, collectionGroup.Value)
        );

        foreach (var entityId in entityIds)
        {
            var loadoutItem = LoadoutItem.Load(db, entityId);
            if (loadoutItem.IsValid()) return new CollectionDownloadStatus.Installed(loadoutItem);
        }

        return new CollectionDownloadStatus.Bundled();
    }

    private IObservable<CollectionDownloadStatus> GetStatusObservable(
        CollectionDownloadBundled.ReadOnly download,
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable)
    {
        return _connection
            .ObserveDatoms(NexusCollectionBundledLoadoutGroup.BundleDownload, download)
            .TransformImmutable(datom => LoadoutItem.Load(_connection.Db, datom.E))
            .FilterOnObservable(item =>
            {
                return groupObservable
                    .Select(optional => optional.Convert(static group => group.AsLoadoutItemGroup().AsLoadoutItem().LoadoutId))
                    .Select(loadoutId => loadoutId.HasValue && item.LoadoutId == loadoutId.Value);
            })
            .QueryWhenChanged(query => query.Items.FirstOrOptional(static _ => true))
            .Select(optional =>
            {
                if (!optional.HasValue) return (CollectionDownloadStatus) new CollectionDownloadStatus.Bundled();
                return new CollectionDownloadStatus.Installed(optional.Value);
            })
            .Prepend(new CollectionDownloadStatus.Bundled());
    }

    private static CollectionDownloadStatus GetStatus(CollectionDownloadNexusMods.ReadOnly download, Optional<CollectionGroup.ReadOnly> collectionGroup, IDb db)
    {
        var datoms = db.Datoms(NexusModsLibraryItem.FileMetadata, download.FileMetadata);
        if (datoms.Count == 0) return new CollectionDownloadStatus.NotDownloaded();

        var libraryItem = default(NexusModsLibraryItem.ReadOnly);
        foreach (var datom in datoms)
        {
            libraryItem = NexusModsLibraryItem.Load(db, datom.E);
            if (libraryItem.IsValid()) break;
        }

        if (!libraryItem.IsValid()) return new CollectionDownloadStatus.NotDownloaded();
        return GetStatus(libraryItem.AsLibraryItem(), collectionGroup, db);
    }

    private IObservable<CollectionDownloadStatus> GetStatusObservable(
        CollectionDownloadNexusMods.ReadOnly download,
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable)
    {
        return _connection
            .ObserveDatoms(NexusModsLibraryItem.FileMetadata, download.FileMetadata)
            .QueryWhenChanged(query => query.Items.FirstOrOptional(static _ => true))
            .DistinctUntilChanged(OptionalDatomComparer.Instance)
            .SelectMany(optional =>
            {
                if (!optional.HasValue) return Observable.Return<CollectionDownloadStatus>(new CollectionDownloadStatus.NotDownloaded());

                var libraryItem = LibraryItem.Load(_connection.Db, optional.Value.E);
                Debug.Assert(libraryItem.IsValid());

                return GetStatusObservable(libraryItem, groupObservable);
            });
    }

    private static CollectionDownloadStatus GetStatus(CollectionDownloadExternal.ReadOnly download, Optional<CollectionGroup.ReadOnly> collectionGroup, IDb db)
    {
        var datoms = db.Datoms(LibraryFile.Md5, download.Md5);
        if (datoms.Count == 0) return new CollectionDownloadStatus.NotDownloaded();

        foreach (var datom in datoms)
        {
            var libraryFile = DirectDownloadLibraryFile.Load(db, datom.E).AsLocalFile().AsLibraryFile();
            if (libraryFile.IsValid()) return GetStatus(libraryFile.AsLibraryItem(), collectionGroup, db);
        }

        return new CollectionDownloadStatus.NotDownloaded();
    }

    private IObservable<CollectionDownloadStatus> GetStatusObservable(
        CollectionDownloadExternal.ReadOnly download,
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable)
    {
        var observable = _connection.ObserveDatoms(SliceDescriptor.Create(LibraryFile.Md5, download.Md5, _connection.AttributeCache));

        return observable
            .QueryWhenChanged(query => query.Items.FirstOrOptional(static _ => true))
            .Prepend(Optional<Datom>.None)
            .DistinctUntilChanged(OptionalDatomComparer.Instance)
            .SelectMany(optional =>
            {
                if (!optional.HasValue) return Observable.Return<CollectionDownloadStatus>(new CollectionDownloadStatus.NotDownloaded());

                var libraryItem = LibraryItem.Load(_connection.Db, optional.Value.E);
                Debug.Assert(libraryItem.IsValid());

                return GetStatusObservable(libraryItem, groupObservable);
            });
    }

    private static CollectionDownloadStatus GetStatus(
        LibraryItem.ReadOnly libraryItem,
        Optional<CollectionGroup.ReadOnly> collectionGroup,
        IDb db)
    {
        if (!collectionGroup.HasValue) return new CollectionDownloadStatus.InLibrary(libraryItem);

        var entityIds = db.Datoms(
            (LibraryLinkedLoadoutItem.LibraryItem, libraryItem),
            (LoadoutItem.ParentId, collectionGroup.Value)
        );

        if (entityIds.Count == 0) return new CollectionDownloadStatus.InLibrary(libraryItem);

        foreach (var entityId in entityIds)
        {
            var loadoutItem = LoadoutItem.Load(db, entityId);
            if (!loadoutItem.IsValid()) continue;
            return new CollectionDownloadStatus.Installed(loadoutItem);
        }

        return new CollectionDownloadStatus.InLibrary(libraryItem);
    }

    private IObservable<CollectionDownloadStatus> GetStatusObservable(
        LibraryItem.ReadOnly libraryItem,
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable)
    {
        return _connection
            .ObserveDatoms(LibraryLinkedLoadoutItem.LibraryItemId, libraryItem.LibraryItemId)
            .TransformImmutable(datom => LibraryLinkedLoadoutItem.Load(_connection.Db, datom.E))
            .FilterOnObservable(item =>
            {
                return groupObservable
                    .Select(group =>
                    {
                        if (!group.HasValue) return false;
                        var itemLoadoutId = LoadoutItem.LoadoutId.Get(item);
                        var groupLoadoutId = LoadoutItem.LoadoutId.Get(group.Value);
                        var parentId = LoadoutItem.ParentId.Get(item);
                        var id = group.Value.Id;

                        return itemLoadoutId == groupLoadoutId && parentId == id;
                    });
            })
            .QueryWhenChanged(query =>
            {
                var optional = query.Items.FirstOrOptional(static x => true);

                CollectionDownloadStatus status = optional.HasValue
                    ? new CollectionDownloadStatus.Installed(optional.Value.AsLoadoutItemGroup().AsLoadoutItem())
                    : new CollectionDownloadStatus.InLibrary(libraryItem);

                return status;
            })
            .Prepend(new CollectionDownloadStatus.InLibrary(libraryItem));
    }

    /// <summary>
    /// Gets the status of a download as an observable.
    /// </summary>
    public IObservable<CollectionDownloadStatus> GetStatusObservable(
        CollectionDownload.ReadOnly download,
        IObservable<Optional<CollectionGroup.ReadOnly>> groupObservable)
    {
        if (download.TryGetAsCollectionDownloadBundled(out var bundled))
        {
            return GetStatusObservable(bundled, groupObservable).DistinctUntilChanged();
        }

        if (download.TryGetAsCollectionDownloadNexusMods(out var nexusModsDownload))
        {
            return GetStatusObservable(nexusModsDownload, groupObservable).DistinctUntilChanged();
        }

        if (download.TryGetAsCollectionDownloadExternal(out var externalDownload))
        {
            return GetStatusObservable(externalDownload, groupObservable).DistinctUntilChanged();
        }

        throw new NotSupportedException();
    }

    /// <summary>
    /// Gets the status of a download.
    /// </summary>
    public static CollectionDownloadStatus GetStatus(CollectionDownload.ReadOnly download, IDb db)
    {
        return GetStatus(download, new Optional<CollectionGroup.ReadOnly>(), db);
    }

    /// <summary>
    /// Gets the status of a download.
    /// </summary>
    public static CollectionDownloadStatus GetStatus(
        CollectionDownload.ReadOnly download,
        Optional<CollectionGroup.ReadOnly> collectionGroup,
        IDb db)
    {
        if (download.TryGetAsCollectionDownloadBundled(out var bundled))
        {
            return GetStatus(bundled, collectionGroup, db);
        }

        if (download.TryGetAsCollectionDownloadNexusMods(out var nexusModsDownload))
        {
            return GetStatus(nexusModsDownload, collectionGroup, db);
        }

        if (download.TryGetAsCollectionDownloadExternal(out var externalDownload))
        {
            return GetStatus(externalDownload, collectionGroup, db);
        }

        throw new NotSupportedException();
    }

    /// <summary>
    /// Deletes all associated collection loadout groups.
    /// </summary>
    public async ValueTask DeleteCollectionLoadoutGroup(CollectionRevisionMetadata.ReadOnly revision, CancellationToken cancellationToken)
    {
        var db = _connection.Db;
        using var tx = _connection.BeginTransaction();

        var groupDatoms = db.Datoms(NexusCollectionLoadoutGroup.Revision, revision);
        foreach (var datom in groupDatoms)
        {
            tx.Delete(datom.E, recursive: true);
        }

        await tx.Commit();
    }

    /// <summary>
    /// Returns all items of the desired type (required/optional).
    /// </summary>
    public static CollectionDownload.ReadOnly[] GetItems(CollectionRevisionMetadata.ReadOnly revision, ItemType itemType)
    {
        var res = new CollectionDownload.ReadOnly[revision.Downloads.Count];

        var i = 0;
        foreach (var download in revision.Downloads)
        {
            if (!DownloadMatchesItemType(download, itemType)) continue;
            res[i++] = download;
        }

        Array.Resize(ref res, newSize: i);
        return res;
    }

    /// <summary>
    /// Gets the library file for the collection.
    /// </summary>
    public NexusModsCollectionLibraryFile.ReadOnly GetLibraryFile(CollectionRevisionMetadata.ReadOnly revisionMetadata)
    {
        var datoms = _connection.Db.Datoms(
            (NexusModsCollectionLibraryFile.CollectionSlug, revisionMetadata.Collection.Slug),
            (NexusModsCollectionLibraryFile.CollectionRevisionNumber, revisionMetadata.RevisionNumber)
        );

        if (datoms.Count == 0) throw new Exception($"Unable to find collection file for revision `{revisionMetadata.Collection.Slug}` (`{revisionMetadata.RevisionNumber}`)");
        var source = NexusModsCollectionLibraryFile.Load(_connection.Db, datoms[0]);
        return source;
    }

    /// <summary>
    /// Returns the collection group associated with the revision or none.
    /// </summary>
    public static Optional<NexusCollectionLoadoutGroup.ReadOnly> GetCollectionGroup(
        CollectionRevisionMetadata.ReadOnly revisionMetadata,
        LoadoutId loadoutId,
        IDb db)
    {
        var entityIds = db.Datoms(
            (NexusCollectionLoadoutGroup.Revision, revisionMetadata),
            (LoadoutItem.Loadout, loadoutId)
        );

        if (entityIds.Count == 0) return Optional.None<NexusCollectionLoadoutGroup.ReadOnly>();
        foreach (var entityId in entityIds)
        {
            var group = NexusCollectionLoadoutGroup.Load(db, entityId);
            if (group.IsValid()) return group;
        }

        return new Optional<NexusCollectionLoadoutGroup.ReadOnly>();
    }

    /// <summary>
    /// Gets an observable stream containing the collection group associated with the revision.
    /// </summary>
    public IObservable<Optional<CollectionGroup.ReadOnly>> GetCollectionGroupObservable(CollectionRevisionMetadata.ReadOnly revision, LoadoutId targetLoadout)
    {
        // The whole attribute, not the datoms holding this revision: those don't report a group an update switches to
        // the revision in place, which left the revision's page and the left menu offering an installed collection.
        return _connection
            .ObserveDatoms(NexusCollectionLoadoutGroup.Revision)
            .QueryWhenChanged(_ => GetCollectionGroup(revision, targetLoadout, _connection.Db))
            .Prepend(GetCollectionGroup(revision, targetLoadout, _connection.Db))
            .Select(static group => group.Convert(static x => x.AsCollectionGroup()))
            .DistinctUntilChanged(static group => group.HasValue ? group.Value.Id : default);
    }

    /// <summary>
    /// Deletes a revision and all downloaded entities.
    /// </summary>
    public async ValueTask DeleteRevision(CollectionRevisionMetadataId revisionId)
    {
        var db = _connection.Db;
        using var tx = _connection.BeginTransaction();

        var downloadIds = db.Datoms(CollectionDownload.CollectionRevision, revisionId);
        foreach (var downloadId in downloadIds)
        {
            tx.Delete(downloadId.E, recursive: false);
        }

        tx.Delete(revisionId, recursive: false);

        await tx.Commit();
    }

    /// <summary>
    /// Deletes a collection, all revisions, and all download entities of all revisions.
    /// </summary>
    public async ValueTask DeleteCollection(CollectionMetadataId collectionMetadataId)
    {
        var db = _connection.Db;
        using var tx = _connection.BeginTransaction();

        var revisionIds = db.Datoms(CollectionRevisionMetadata.CollectionId, collectionMetadataId);
        foreach (var revisionId in revisionIds)
        {
            var downloadIds = db.Datoms(CollectionDownload.CollectionRevision, revisionId.E);
            foreach (var downloadId in downloadIds)
            {
                tx.Delete(downloadId.E, recursive: false);
            }

            tx.Delete(revisionId.E, recursive: false);
        }

        tx.Delete(collectionMetadataId, recursive: false);

        await tx.Commit();
    }

    /// <summary>
    /// Returns all collections for the given game.
    /// </summary>
    public static CollectionMetadata.ReadOnly[] GetCollections(IDb db, NexusModsGameId nexusModsGameId)
    {
        return CollectionMetadata.FindByGameId(db, nexusModsGameId).ToArray();
    }
}

/// <summary>
/// Represents the current status of a download in a collection.
/// </summary>
[PublicAPI]
[DebuggerDisplay("{Value}")]
public readonly struct CollectionDownloadStatus : IEquatable<CollectionDownloadStatus>
{
    /// <summary>
    /// Value.
    /// </summary>
    public readonly OneOf<NotDownloaded, Bundled, InLibrary, Installed> Value;

    /// <summary>
    /// Constructor.
    /// </summary>
    public CollectionDownloadStatus(OneOf<NotDownloaded, Bundled, InLibrary, Installed> value)
    {
        Value = value;
    }

    /// <summary>
    /// Item hasn't been downloaded yet.
    /// </summary>
    public readonly struct NotDownloaded;

    /// <summary>
    /// For bundled downloads.
    /// </summary>
    public readonly struct Bundled;

    /// <summary>
    /// For items that have been downloaded and added to the library.
    /// </summary>
    public readonly struct InLibrary : IEquatable<InLibrary>
    {
        /// <summary>
        /// The library item.
        /// </summary>
        public readonly LibraryItem.ReadOnly LibraryItem;

        /// <summary>
        /// Constructor.
        /// </summary>
        public InLibrary(LibraryItem.ReadOnly libraryItem)
        {
            LibraryItem = libraryItem;
        }

        /// <inheritdoc/>
        public bool Equals(InLibrary other) => LibraryItem.LibraryItemId == other.LibraryItem.LibraryItemId;
        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is InLibrary other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => LibraryItem.Id.GetHashCode();
    }

    /// <summary>
    /// For items that have been installed.
    /// </summary>
    public readonly struct Installed : IEquatable<Installed>
    {
        /// <summary>
        /// The loadout item.
        /// </summary>
        public readonly LoadoutItem.ReadOnly LoadoutItem;

        /// <summary>
        /// Constructor.
        /// </summary>
        public Installed(LoadoutItem.ReadOnly loadoutItem)
        {
            LoadoutItem = loadoutItem;
        }

        /// <inheritdoc/>
        public bool Equals(Installed other) => LoadoutItem.LoadoutItemId == other.LoadoutItem.LoadoutItemId;
        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is Installed other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => LoadoutItem.Id.GetHashCode();
    }

    public bool IsNotDownloaded() => Value.IsT0;
    public bool IsDownloaded() => !IsNotDownloaded();
    public bool IsBundled() => Value.IsT1;

    public bool IsInLibrary(out LibraryItem.ReadOnly libraryItem)
    {
        if (!Value.TryPickT2(out var value, out _))
        {
            libraryItem = default(LibraryItem.ReadOnly);
            return false;
        }

        libraryItem = value.LibraryItem;
        return true;
    }

    public bool IsInstalled(out LoadoutItem.ReadOnly loadoutItem)
    {
        if (!Value.TryPickT3(out var value, out _))
        {
            loadoutItem = default(LoadoutItem.ReadOnly);
            return false;
        }

        loadoutItem = value.LoadoutItem;
        return true;
    }

    public static implicit operator CollectionDownloadStatus(NotDownloaded x) => new(x);
    public static implicit operator CollectionDownloadStatus(Bundled x) => new(x);
    public static implicit operator CollectionDownloadStatus(InLibrary x) => new(x);
    public static implicit operator CollectionDownloadStatus(Installed x) => new(x);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is CollectionDownloadStatus other && Equals(other);

    /// <inheritdoc/>
    public bool Equals(CollectionDownloadStatus other)
    {
        var (index, otherIndex) = (Value.Index, other.Value.Index);
        if (index != otherIndex) return false;

        if (IsNotDownloaded()) return true;
        if (IsBundled()) return true;

        if (Value.TryPickT2(out var inLibrary, out _))
        {
            return inLibrary.Equals(other.Value.AsT2);
        }

        if (Value.TryPickT3(out var installed, out _))
        {
            return installed.Equals(other.Value.AsT3);
        }

        throw new UnreachableException();
    }

    /// <inheritdoc/>
    public override int GetHashCode() => Value.GetHashCode();
}

file class DatomEntityIdEqualityComparer : IEqualityComparer<Datom>
{
    public static readonly IEqualityComparer<Datom> Instance = new DatomEntityIdEqualityComparer();

    public bool Equals(Datom x, Datom y)
    {
        return x.E == y.E;
    }

    public int GetHashCode(Datom obj)
    {
        return obj.E.GetHashCode();
    }
}

internal class OptionalDatomComparer : IEqualityComparer<Optional<Datom>>
{
    public static readonly IEqualityComparer<Optional<Datom>> Instance = new OptionalDatomComparer();

    public bool Equals(Optional<Datom> x, Optional<Datom> y)
    {
        var (a, b) = (x.HasValue, y.HasValue);
        return (a, b) switch
        {
            (false, false) => true,
            (false, true) => false,
            (true, false) => false,
            (true, true) => x.Value.E.Equals(y.Value.E),
        };
    }

    public int GetHashCode(Optional<Datom> datom)
    {
        return datom.GetHashCode();
    }
}
