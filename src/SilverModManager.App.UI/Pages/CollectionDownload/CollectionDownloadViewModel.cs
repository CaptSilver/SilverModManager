using System.Collections.ObjectModel;
using System.Reactive.Linq;
using Avalonia.Controls.Models.TreeDataGrid;
using Avalonia.Media.Imaging;
using DynamicData;
using DynamicData.Binding;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.App.UI.Controls;
using SilverModManager.App.UI.Controls.MarkdownRenderer;
using SilverModManager.App.UI.Controls.Navigation;
using SilverModManager.App.UI.Dialog.Enums;
using SilverModManager.App.UI.Extensions;
using SilverModManager.App.UI.Overlays;
using SilverModManager.App.UI.Pages.Collections;
using SilverModManager.App.UI.Pages.Collections.Update;
using SilverModManager.App.UI.Pages.LibraryPage;
using SilverModManager.App.UI.Pages.LoadoutPage;
using SilverModManager.App.UI.Pages.TextEdit;
using SilverModManager.App.UI.Resources;
using SilverModManager.App.UI.Windows;
using SilverModManager.App.UI.WorkspaceSystem;
using SilverModManager.Abstractions.Library.Installers;
using SilverModManager.Games.FOMOD;
using SilverModManager.Sdk.Errors;
using SilverModManager.Collections;
using SilverModManager.Sdk.Loadouts.Install;
using SilverModManager.UI.Sdk.Icons;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.Query;
using SilverModManager.Networking.NexusWebApi;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.UI.Sdk;
using SilverModManager.UI.Sdk.Dialog;
using OneOf;
using R3;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using Observable = System.Reactive.Linq.Observable;
using ReactiveCommand = R3.ReactiveCommand;

namespace SilverModManager.App.UI.Pages.CollectionDownload;

using CollectionDownloadEntity = SilverModManager.Abstractions.NexusModsLibrary.Models.CollectionDownload;

public sealed partial class CollectionDownloadViewModel : APageViewModel<ICollectionDownloadViewModel>, ICollectionDownloadViewModel
{
    private readonly CollectionRevisionMetadata.ReadOnly _revision;
    private readonly CollectionMetadata.ReadOnly _collection;

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger _logger;
    private readonly IOverlayController _overlayController;
    private readonly IWindowNotificationService _notificationService;
    private readonly LoadoutId _targetLoadout;

    public CollectionDownloadTreeDataGridAdapter TreeDataGridAdapter { get; }

    public CollectionDownloadViewModel(
        IWindowManager windowManager,
        IServiceProvider serviceProvider,
        CollectionRevisionMetadata.ReadOnly revisionMetadata,
        LoadoutId targetLoadout,
        bool isEmbedded = false) : base(windowManager)
    {
        IsEmbedded = isEmbedded;
        _serviceProvider = serviceProvider;
        _overlayController = serviceProvider.GetRequiredService<IOverlayController>();
        _notificationService = serviceProvider.GetRequiredService<IWindowNotificationService>();

        var connection = serviceProvider.GetRequiredService<IConnection>();
        var mappingCache = serviceProvider.GetRequiredService<IGameDomainToGameIdMappingCache>();
        var osInterop = serviceProvider.GetRequiredService<IOSInterop>();
        var nexusModsLibrary = serviceProvider.GetRequiredService<NexusModsLibrary>();
        var collectionDownloader = serviceProvider.GetRequiredService<CollectionDownloader>();
        var loginManager = serviceProvider.GetRequiredService<ILoginManager>();
        var jobMonitor = serviceProvider.GetRequiredService<IJobMonitor>();
        var logger = serviceProvider.GetRequiredService<ILogger<CollectionDownloadViewModel>>();
        _logger = logger;

        var tileImagePipeline = ImagePipelines.GetCollectionTileImagePipeline(serviceProvider);
        var backgroundImagePipeline = ImagePipelines.GetCollectionBackgroundImagePipeline(serviceProvider);
        var userAvatarPipeline = ImagePipelines.GetUserAvatarPipeline(serviceProvider);

        _revision = revisionMetadata;
        _collection = revisionMetadata.Collection;
        _targetLoadout = targetLoadout;

        var libraryFile = collectionDownloader.GetLibraryFile(revisionMetadata);
        var collectionJsonFile = nexusModsLibrary.GetCollectionJsonFile(libraryFile);

        TabTitle = _collection.Name;
        TabIcon = IconValues.CollectionsOutline;

        TreeDataGridAdapter = new CollectionDownloadTreeDataGridAdapter(serviceProvider, revisionMetadata, targetLoadout);
        TreeDataGridAdapter.ViewHierarchical.Value = false;

        RequiredDownloadsCount = CollectionDownloader.CountItems(_revision, CollectionDownloader.ItemType.Required);
        OptionalDownloadsCount = CollectionDownloader.CountItems(_revision, CollectionDownloader.ItemType.Optional);

        // A refusal (Nexus Mods did not answer) becomes a toast here; the update flow reports it through its own dialog.
        async Task<bool> EnsureCanDownloadCollections(CancellationToken cancellationToken)
        {
            try
            {
                return await CollectionDownloadGate.EnsureCanDownloadCollections(loginManager, windowManager, osInterop, cancellationToken);
            }
            catch (UserFacingException e)
            {
                _notificationService.ShowToast(MarkdownText.Message(e), ToastNotificationVariant.Failure);
                return false;
            }
        }

        // A row's download is not behind the premium gate, so a signed-out click or an unanswered request has to say so here;
        // an exception out of this handler only reaches the log, and the click would look like it did nothing.
        async ValueTask DownloadNexusModsRow(CollectionDownloadNexusMods.ReadOnly download, CancellationToken cancellationToken)
        {
            try
            {
                await collectionDownloader.Download(download, _targetLoadout, cancellationToken);
            }
            catch (UserFacingException e)
            {
                _notificationService.ShowToast(MarkdownText.Message(e), ToastNotificationVariant.Failure);
            }
        }

        Task UpdateInstalled(NexusCollectionLoadoutGroup.ReadOnly installed, CollectionRevisionMetadata.ReadOnly revision, CancellationToken cancellationToken) =>
            CollectionUpdateFlow.Run(serviceProvider, windowManager, _notificationService, new NexusCollectionUpdate(serviceProvider, installed, revision.RevisionNumber), cancellationToken);

        CommandDownloadRequiredItems = _isDownloadingRequiredItems.CombineLatest(_canDownloadRequiredItems, static (isDownloading, canDownload) => !isDownloading && canDownload)
            .ToReactiveCommand<Unit>(
                executeAsync: async (_, cancellationToken) =>
                {
                    // This revision replaces an older installed one: downloading is the first half of that update, so finish it.
                    var installed = CollectionUpdater.GetInstalledGroup(_collection, targetLoadout, connection.Db);
                    if (installed.HasValue && CollectionUpdater.IsUpdateTo(installed.Value, revisionMetadata))
                    {
                        await UpdateInstalled(installed.Value, revisionMetadata, cancellationToken);
                        return;
                    }

                    if (!await EnsureCanDownloadCollections(cancellationToken)) return;
                    await collectionDownloader.DownloadItems(_revision, itemType: CollectionDownloader.ItemType.Required, db: connection.Db, target: targetLoadout,
                        cancellationToken: cancellationToken
                    );
                },
                awaitOperation: AwaitOperation.Drop,
                configureAwait: false
            );

        CommandDownloadOptionalItems = _isDownloadingOptionalItems.CombineLatest(_canDownloadOptionalItems, static (isDownloading, canDownload) => !isDownloading && canDownload)
            .ToReactiveCommand<Unit>(
                executeAsync: async (_, cancellationToken) =>
                {
                    if (!await EnsureCanDownloadCollections(cancellationToken)) return;

                    await collectionDownloader.DownloadItems(_revision, itemType: CollectionDownloader.ItemType.Optional, db: connection.Db, target: targetLoadout,
                        cancellationToken: cancellationToken
                    );
                },
                awaitOperation: AwaitOperation.Drop,
                configureAwait: false
            );

        CommandInstallOptionalItems = IsInstalling.CombineLatest(_canInstallOptionalItems, static (isInstalling, canInstall) => !isInstalling && canInstall).ToReactiveCommand<Unit>(
            executeAsync: async (_, _) =>
            {
                if (WillUpdateInstalledRevision.Value || IsOlderThanInstalledRevision.Value)
                {
                    _notificationService.ShowToast(Language.ToastNotification_Update_collection_first, ToastNotificationVariant.Failure);
                    return;
                }

                // Mods already waiting for review, or dismissed, are only brought back from the grid's per-item Install. Before the collection is installed nothing has a row, so every optional mod goes.
                var installedGroup = CollectionDownloader.GetCollectionGroup(revisionMetadata, targetLoadout, connection.Db);
                var optionalItems = PendingInstalls.OptionalItemsToInstall(connection.Db, revisionMetadata, installedGroup);
                if (optionalItems.Length == 0)
                {
                    _notificationService.ShowToast(Language.CollectionDownloadViewModel_Nothing_optional_to_install, ToastNotificationVariant.Neutral);
                    return;
                }

                await InstallCollectionJob.Create(
                    serviceProvider,
                    targetLoadout,
                    source: libraryFile,
                    revisionMetadata,
                    items: optionalItems
                );
            },
            awaitOperation: AwaitOperation.Drop,
            configureAwait: false
        );

        CommandInstallRequiredItems = IsInstalling.CombineLatest(_canInstallRequiredItems, IsOlderThanInstalledRevision, static (isInstalling, canInstall, isOlder) => !isInstalling && canInstall && !isOlder).ToReactiveCommand<Unit>(
            executeAsync: async (_, cancellationToken) =>
            {
                // Another revision of this collection is installed: this revision replaces it instead of becoming a second entry.
                var installed = CollectionUpdater.GetInstalledGroup(_collection, targetLoadout, connection.Db);
                if (installed.HasValue && installed.Value.Revision.Id != revisionMetadata.Id)
                {
                    if (CollectionUpdater.IsUpdateTo(installed.Value, revisionMetadata))
                    {
                        logger.LogDebug("Primary action on revision {To} of `{Slug}`: updating the installed revision {From}", revisionMetadata.RevisionNumber, _collection.Slug, installed.Value.Revision.RevisionNumber);
                        await UpdateInstalled(installed.Value, revisionMetadata, cancellationToken);
                    }
                    else
                    {
                        _notificationService.ShowToast(Language.CollectionDownloadViewModel_OlderThanInstalled, ToastNotificationVariant.Failure);
                    }

                    return;
                }

                var items = CollectionDownloader.GetItems(revisionMetadata, CollectionDownloader.ItemType.Required);
                logger.LogDebug("Primary action on revision {Revision} of `{Slug}`: installing its {Count} required mods ({State})", revisionMetadata.RevisionNumber, _collection.Slug, items.Length,
                    installed.HasValue ? "the collection is on this revision" : "the collection isn't installed");
                var group = await InstallCollectionJob.Create(
                    serviceProvider,
                    targetLoadout,
                    source: libraryFile,
                    revisionMetadata,
                    items: items
                );

                if (CollectionDownloader.IsFullyInstalled(items, group.AsCollectionGroup(), connection.Db))
                    _notificationService.ShowToast(Language.ToastNotification_Collection_installed, ToastNotificationVariant.Success);
            },
            awaitOperation: AwaitOperation.Drop,
            configureAwait: false
        );

        var collectionGroupNow = () => CollectionDownloader.GetCollectionGroup(revisionMetadata, targetLoadout, connection.Db).Convert(static group => group.AsCollectionGroup());

        // The archive check sits on the row's own button: a command shared by every row can't know which row it is for.
        CommandReviewPendingItem = IsInstalling.Select(static busy => !busy).ToReactiveCommand<PendingReviewRow>(
            executeAsync: async (row, cancellationToken) =>
            {
                if (row.IsArchiveMissing.Value) return;

                // A finishing job may have retracted the row since the click.
                if (!PendingInstalls.ShouldReview(connection.Db, row.Download, collectionGroupNow())) return;

                try
                {
                    var job = await InstallCollectionDownloadJob.CreateForReview(serviceProvider, targetLoadout, row.Download, row.Kind, cancellationToken);
                    await jobMonitor.Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(job);
                }
                catch (OperationCanceledException)
                {
                    // The player closed the installer; the row stays in the list.
                }
                catch (FomodInstallCancelledException)
                {
                }
                catch (UserFacingException e)
                {
                    _notificationService.ShowToast(MarkdownText.Message(e), ToastNotificationVariant.Failure);
                }
            },
            awaitOperation: AwaitOperation.Drop,
            configureAwait: false
        );

        CommandDismissPendingItem = IsInstalling.Select(static busy => !busy).ToReactiveCommand<PendingReviewRow>(
            executeAsync: async (row, _) => await PendingInstalls.Dismiss(connection, row.RowId),
            awaitOperation: AwaitOperation.Drop,
            configureAwait: false
        );

        CommandRetryPendingItems = IsInstalling.CombineLatest(_canRetryPendingItems, static (isInstalling, canRetry) => !isInstalling && canRetry).ToReactiveCommand<Unit>(
            executeAsync: async (_, _) =>
            {
                var group = collectionGroupNow();
                if (!group.HasValue) return;

                var items = PendingInstalls.RetryItems(connection.Db, group.Value.Id);
                if (items.Length == 0) return;

                try
                {
                    await InstallCollectionJob.Create(serviceProvider, targetLoadout, source: libraryFile, revisionMetadata, items: items);
                }
                catch (OperationCanceledException)
                {
                    // Whatever was recorded before the cancel stays in the list.
                }
                catch (UserFacingException e)
                {
                    _notificationService.ShowToast(MarkdownText.Message(e), ToastNotificationVariant.Failure);
                }
            },
            awaitOperation: AwaitOperation.Drop,
            configureAwait: false
        );

        CommandDeleteCollectionRevision = new ReactiveCommand(
            executeAsync: async (_, _) =>
            {
                var pageData = new PageData
                {
                    FactoryId = LibraryPageFactory.StaticId,
                    Context = new LibraryPageContext()
                    {
                        LoadoutId = targetLoadout,
                    },
                };

                var workspaceController = GetWorkspaceController();
                var behavior = new OpenPageBehavior.ReplaceTab(PanelId, TabId);
                workspaceController.OpenPage(WorkspaceId, pageData, behavior,
                    checkOtherPanels: false
                );

                await collectionDownloader.DeleteCollectionLoadoutGroup(_revision, cancellationToken: CancellationToken.None);
                await collectionDownloader.DeleteRevision(_revision);
                
                _notificationService.ShowToast(Language.ToastNotification_Collection_deleted);
            },
            awaitOperation: AwaitOperation.Drop,
            configureAwait: false,
            cancelOnCompleted: false
        );

        CommandDeleteAllDownloads = new ReactiveCommand(canExecuteSource: R3.Observable.Return(false), initialCanExecute: false);

        CommandViewOnNexusMods = new ReactiveCommand(execute: _ =>
        {
            var gameDomain = mappingCache[_collection.GameId];
            var uri = NexusModsUrlBuilder.GetCollectionUri(gameDomain, _collection.Slug, revisionMetadata.RevisionNumber);
            osInterop.OpenUri(uri);
        });

        CommandOpenJsonFile = new ReactiveCommand(
            execute: _ =>
            {
                var pageData = new PageData
                {
                    FactoryId = TextEditorPageFactory.StaticId,
                    Context = new TextEditorPageContext
                    {
                        FileId = collectionJsonFile.AsLibraryFile().LibraryFileId,
                        FilePath = collectionJsonFile.AsLibraryFile().FileName,
                        IsReadOnly = true,
                    },
                };

                var workspaceController = GetWorkspaceController();
                var behavior = new OpenPageBehavior.NewTab(PanelId);
                workspaceController.OpenPage(WorkspaceId, pageData, behavior);
            }
        );

        CommandViewCollection = IsInstalled.ToReactiveCommand<NavigationInformation>(info =>
            {
                var group = CollectionDownloader.GetCollectionGroup(_revision, _targetLoadout, connection.Db).Value;

                var pageData = new PageData
                {
                    FactoryId = CollectionLoadoutPageFactory.StaticId,
                    Context = new CollectionLoadoutPageContext
                    {
                        LoadoutId = _targetLoadout,
                        GroupId = group.AsCollectionGroup(),
                    },
                };

                var workspaceController = GetWorkspaceController();
                var behavior = workspaceController.GetOpenPageBehavior(pageData, info);
                workspaceController.OpenPage(WorkspaceId, pageData, behavior);
            }
        );

        IsDownloading = _isDownloadingRequiredItems.CombineLatest(_isDownloadingOptionalItems, static (a, b) => a || b).ToBindableReactiveProperty();
        IsUpdateAvailable = NewestRevisionNumber.Select(static optional => optional.HasValue).ToBindableReactiveProperty();

        CommandUpdateCollection = IsUpdateAvailable.ToReactiveCommand<Unit>(
            executeAsync: async (_, cancellationToken) =>
            {
                var newestRevisionNumber = NewestRevisionNumber.Value.Value;
                try
                {
                    logger.LogDebug("Updating collection `{Slug}` from revision {From} to {To}", _collection.Slug, _revision.RevisionNumber, newestRevisionNumber);
                    var revision = await collectionDownloader.GetOrAddRevision(_collection.Slug, newestRevisionNumber, targetLoadout, cancellationToken);
                    logger.LogDebug("Got revision {To} of collection `{Slug}` as {Id}; opening its page", newestRevisionNumber, _collection.Slug, revision.Id);

                    var pageData = new PageData
                    {
                        FactoryId = CollectionDownloadPageFactory.StaticId,
                        Context = new CollectionDownloadPageContext
                        {
                            TargetLoadout = targetLoadout,
                            CollectionRevisionMetadataId = revision,
                        },
                    };

                    var workspaceController = GetWorkspaceController();
                    workspaceController.OpenPage(WorkspaceId, pageData, new OpenPageBehavior.ReplaceTab(PanelId, TabId));

                    // The new revision's page shows the progress of the download and the update this press goes on to do.
                    var installed = CollectionUpdater.GetInstalledGroup(_collection, targetLoadout, connection.Db);
                    if (installed.HasValue && CollectionUpdater.IsUpdateTo(installed.Value, revision))
                    {
                        // Not the command's token: replacing the tab disposes this page, which would cancel the update half-way.
                        await UpdateInstalled(installed.Value, revision, CancellationToken.None);
                    }
                    else
                    {
                        logger.LogDebug("Not updating collection `{Slug}` to revision {To} from here: {Reason}", _collection.Slug, newestRevisionNumber,
                            !installed.HasValue ? "it isn't installed in this loadout" : "the installed revision isn't older");
                    }
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested && !TimeoutDetection.IsRealCancellation(e))
                {
                    // Not rethrown: the command has no error handler, so a throw would be swallowed along with the explanation.
                    logger.LogError(e, "Updating collection `{Slug}` to revision {To} failed", _collection.Slug, newestRevisionNumber);
                    _notificationService.ShowToast(
                        string.Format(Language.ToastNotification_Couldn_t_update_to_revision__0____1_, newestRevisionNumber, e.Message),
                        ToastNotificationVariant.Failure
                    );
                }
            }, awaitOperation: AwaitOperation.Drop, configureAwait: false
        );

        this.WhenActivated(disposables =>
            {
                TreeDataGridAdapter.Activate().AddTo(disposables);

                CollectionJobs.ObserveBusy(jobMonitor, _collection.Id, _targetLoadout)
                    .OnUI()
                    .Subscribe(isInstalling =>
                    {
                        _installJobRunning = isInstalling;
                        IsInstalling.Value = _installJobRunning || _updateRunning;
                    })
                    .AddTo(disposables);

                // A job that ends leaves the active set; its last snapshot and its rows stay on screen if it finished.
                // The rows travel with the snapshot so the two always belong to the same job.
                jobMonitor
                    .ObserveActiveJobs<InstallCollectionJob>()
                    .QueryWhenChanged(query => query.Items
                        .Select(static job => job.Definition)
                        .OfType<InstallCollectionJob>()
                        .FirstOrDefault(job => job.RevisionMetadata.Id == _revision.Id))
                    .DistinctUntilChanged()
                    .Select(static job => job is null
                        ? Observable.Return<(CollectionInstallProgress.Snapshot? Snapshot, IModInstallRows? Rows)>((null, null))
                        : job.Progress.Changes.Select(snapshot => (Snapshot: (CollectionInstallProgress.Snapshot?)snapshot, Rows: (IModInstallRows?)job.Progress.Mods)))
                    .Switch()
                    .OnUI()
                    .Subscribe(update =>
                    {
                        if (update.Snapshot is not null)
                        {
                            InstallProgress.Value = update.Snapshot;
                            InstallRows.Value = update.Rows;
                        }
                        else if (InstallProgress.Value is { IsFinished: false })
                        {
                            InstallProgress.Value = null;
                            InstallRows.Value = null;
                        }
                    })
                    .AddTo(disposables);

                jobMonitor
                    .HasActiveJob<DownloadCollectionJob>(job => job.RevisionMetadata.Id == _revision.Id && job.ItemType == CollectionDownloader.ItemType.Required)
                    .OnUI()
                    .Subscribe(isDownloading => _isDownloadingRequiredItems.OnNext(isDownloading))
                    .AddTo(disposables);

                jobMonitor
                    .HasActiveJob<DownloadCollectionJob>(job => job.RevisionMetadata.Id == _revision.Id && job.ItemType == CollectionDownloader.ItemType.Optional)
                    .OnUI()
                    .Subscribe(isDownloading => _isDownloadingOptionalItems.OnNext(isDownloading))
                    .AddTo(disposables);

                var numDownloadedRequiredItemsObservable = Observable
                    .Return(_revision)
                    .OffUi()
                    .SelectMany(revision => collectionDownloader.DownloadedItemCountObservable(revision, itemType: CollectionDownloader.ItemType.Required));

                var numDownloadedOptionalItemsObservable = Observable
                    .Return(_revision)
                    .OffUi()
                    .SelectMany(revision => collectionDownloader.DownloadedItemCountObservable(revision, itemType: CollectionDownloader.ItemType.Optional));

                loginManager.IsPremiumObservable
                    .Prepend(false)
                    .OnUI()
                    .Subscribe(isPremium => CanDownloadAutomatically = isPremium)
                    .AddTo(disposables);

                var collectionGroupObservable = collectionDownloader.GetCollectionGroupObservable(_revision, _targetLoadout);
                // A mod waiting for review counts as installed: the review list on this page is where it gets finished.
                var isCollectionInstalledObservable = collectionDownloader
                    .IsCollectionInstalledOrPendingObservable(_revision, collectionGroupObservable)
                    .Prepend(false);
                // Dismissing an optional mod is a decision, so a dismissed one is done for the "Install optional" button too.
                var hasInstalledAllOptionalItems = collectionDownloader
                    .IsCollectionInstalledOrPendingObservable(_revision, collectionGroupObservable, CollectionDownloader.ItemType.Optional, acceptDismissed: true)
                    .Prepend(false);
                var numPendingObservable = PendingInstalls.ObserveUndismissedCount(connection, collectionGroupObservable.OffUi());

                // The review list: the group's undismissed rows, each with a live check that its archive is still in the library.
                var rowSubscriptions = new Dictionary<EntityId, (PendingReviewRow Row, IDisposable Subscription)>();
                disposables.Add(Disposable.Create(() =>
                {
                    foreach (var (row, subscription) in rowSubscriptions.Values)
                    {
                        subscription.Dispose();
                        row.Dispose();
                    }

                    rowSubscriptions.Clear();
                    // The cache outlives an activation; a row left in it would come back on the next one even if it was retracted meanwhile.
                    _pendingRows.Clear();
                    _canRetryPendingItems.OnNext(false);
                }));
                _pendingRows.Connect().Bind(_pendingItems).Subscribe().AddTo(disposables);

                collectionGroupObservable
                    .OffUi()
                    .Select(group => group.HasValue ? PendingInstalls.Observe(connection, group.Value.Id) : Observable.Return(Array.Empty<NexusCollectionPendingInstall.ReadOnly>()))
                    .Switch()
                    .OnUI()
                    .Subscribe(rows =>
                    {
                        var live = rows.Where(static row => !PendingInstalls.IsDismissed(row)).ToArray();
                        var liveIds = live.Select(static row => row.Id).ToHashSet();

                        foreach (var gone in rowSubscriptions.Keys.Where(id => !liveIds.Contains(id)).ToArray())
                        {
                            var (row, subscription) = rowSubscriptions[gone];
                            subscription.Dispose();
                            _pendingRows.Remove(row);
                            row.Dispose();
                            rowSubscriptions.Remove(gone);
                        }

                        foreach (var added in live.Where(row => !rowSubscriptions.ContainsKey(row.Id)))
                        {
                            var item = new PendingReviewRow(added, added.Download);
                            var subscription = Observable.Return(added.Download)
                                .OffUi()
                                .SelectMany(download => collectionDownloader.GetStatusObservable(download, collectionGroupObservable))
                                .Select(static status => status.IsNotDownloaded())
                                .DistinctUntilChanged()
                                .OnUI()
                                .Subscribe(isMissing =>
                                {
                                    item.IsArchiveMissing.Value = isMissing;
                                    _canRetryPendingItems.OnNext(_pendingRows.Items.Any(static row => !row.IsArchiveMissing.Value));
                                });
                            rowSubscriptions[added.Id] = (item, subscription);
                            _pendingRows.AddOrUpdate(item);
                        }

                        PendingCount.Value = live.Length;
                        _canRetryPendingItems.OnNext(_pendingRows.Items.Any(static row => !row.IsArchiveMissing.Value));
                    })
                    .AddTo(disposables);

                // Installed under another revision of the collection: this page's primary action is then "Update".
                var installedAnyRevisionObservable = CollectionUpdater.ObserveInstalledGroup(connection, _collection, _targetLoadout);

                collectionGroupObservable
                    .CombineLatest(installedAnyRevisionObservable, (thisRevision, anyRevision) => anyRevision.HasValue && !thisRevision.HasValue
                        ? (CollectionUpdater.IsUpdateTo(anyRevision.Value, _revision) ? InstalledRevision.Older : InstalledRevision.Newer)
                        : InstalledRevision.None)
                    .DistinctUntilChanged()
                    .OnUI()
                    .Subscribe(installed =>
                    {
                        WillUpdateInstalledRevision.Value = installed == InstalledRevision.Older;
                        IsOlderThanInstalledRevision.Value = installed == InstalledRevision.Newer;
                    })
                    .AddTo(disposables);

                // From before the group is switched until the update is done, so no install can start in between.
                CollectionUpdater.ObserveIsUpdating(_collection, _targetLoadout)
                    .OnUI()
                    .Subscribe(isUpdating =>
                    {
                        _updateRunning = isUpdating;
                        IsInstalling.Value = _installJobRunning || _updateRunning;
                    })
                    .AddTo(disposables);

                numDownloadedRequiredItemsObservable.CombineLatest(isCollectionInstalledObservable, numPendingObservable)
                    .OnUI()
                    .Subscribe(tuple =>
                        {
                            var (numDownloadedRequiredItems, isCollectionInstalled, numPending) = tuple;
                            var hasDownloadedAllRequiredItems = numDownloadedRequiredItems == RequiredDownloadsCount;

                            CountDownloadedRequiredItems = numDownloadedRequiredItems;
                            _canInstallRequiredItems.OnNext(!isCollectionInstalled && hasDownloadedAllRequiredItems);
                            _canDownloadRequiredItems.OnNext(!hasDownloadedAllRequiredItems);

                            if (hasDownloadedAllRequiredItems)
                            {
                                if (isCollectionInstalled)
                                {
                                    if (!IsInstalled.Value)
                                    {
                                        IsInstalled.Value = true;
                                    }
                                    
                                    CollectionStatusText = InstalledStatusText(numPending);
                                }
                                else
                                {
                                    IsInstalled.Value = false;
                                    CollectionStatusText = Language.CollectionDownloadViewModel_Ready_to_install;
                                }
                            }
                            else
                            {
                                IsInstalled.Value = false;
                                CollectionStatusText = string.Format(Language.CollectionDownloadViewModel_Num_required_mods_downloaded, numDownloadedRequiredItems, RequiredDownloadsCount);
                            }
                        }
                    ).AddTo(disposables);

                numDownloadedOptionalItemsObservable
                    .CombineLatest(hasInstalledAllOptionalItems)
                    .OnUI()
                    .Subscribe(tuple =>
                        {
                            var (numDownloadedOptionalItems, hasInstalledAllOptionals) = tuple;
                            var hasDownloadedAllOptionalItems = numDownloadedOptionalItems == OptionalDownloadsCount;

                            CountDownloadedOptionalItems = numDownloadedOptionalItems;
                            HasInstalledAllOptionalItems.Value = hasInstalledAllOptionals;
                            _canInstallOptionalItems.OnNext(hasDownloadedAllOptionalItems && !hasInstalledAllOptionals);
                            _canDownloadOptionalItems.OnNext(!hasDownloadedAllOptionalItems);
                        }
                    ).AddTo(disposables);

                ImagePipelines.CreateObservable(_collection.Id, tileImagePipeline)
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe(this, static (bitmap, self) => self.TileImage = bitmap)
                    .AddTo(disposables);

                ImagePipelines.CreateObservable(_collection.Id, backgroundImagePipeline)
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe(this, static (bitmap, self) => self.BackgroundImage = bitmap)
                    .AddTo(disposables);

                ImagePipelines.CreateObservable(_collection.Author.Id, userAvatarPipeline)
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe(this, static (bitmap, self) => self.AuthorAvatar = bitmap)
                    .AddTo(disposables);

                TreeDataGridAdapter.MessageSubject.SubscribeAwait(
                    onNextAsync: (message, cancellationToken) =>
                    {
                        return message.Match(
                            f0: installMessage => InstallItem(installMessage.DownloadEntity, cancellationToken),
                            f1: downloadNexusMods => DownloadNexusModsRow(downloadNexusMods.DownloadEntity, cancellationToken),
                            f2: downloadExternal => collectionDownloader.Download(downloadExternal.DownloadEntity, _targetLoadout, cancellationToken),
                            f3: manualDownloadOpenModal => OpenManualDownloadModal(manualDownloadOpenModal.DownloadEntity)
                        );
                    },
                    awaitOperation: AwaitOperation.Parallel,
                    configureAwait: false
                ).AddTo(disposables);

                R3.Observable.Return(_revision)
                    .ObserveOnThreadPool()
                    .SelectAwait(async (revision, cancellationToken) =>
                    {
                        var result = await nexusModsLibrary.GetLastPublishedRevisionNumber(revision.Collection, cancellationToken);
                        // The loadout page offers the update from this number, so the installed group keeps it.
                        if (result.TryGetData(out var published) && published.HasValue
                            && CollectionUpdater.GetInstalledGroup(revision.Collection, targetLoadout, connection.Db) is { HasValue: true, Value: var installed })
                        {
                            await CollectionUpdater.RecordLatestPublishedRevision(connection, installed, published.Value);
                        }

                        return result;
                    })
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe(this, static (graphQlResult, self) =>
                        {
                            if (!graphQlResult.TryReadPublishedRevision(self._logger, self._collection.Slug, out var lastPublishedRevisionNumber)) return;

                            if (!lastPublishedRevisionNumber.HasValue)
                            {
                                self.IsUpdateAvailable.Value = false;
                                self.NewestRevisionNumber.Value = Optional<RevisionNumber>.None;
                            }
                            else
                            {
                                var isUpdateAvailable = lastPublishedRevisionNumber.Value > self._revision.RevisionNumber;

                                self.IsUpdateAvailable.Value = isUpdateAvailable;
                                self.NewestRevisionNumber.Value = isUpdateAvailable ? lastPublishedRevisionNumber : Optional<RevisionNumber>.None;
                            }

                            self.TabTitle = TabTitleOf(self._collection.Name, self._revision.RevisionNumber, self.NewestRevisionNumber.Value);
                        }
                    ).AddTo(disposables);

                R3.Observable.Return(collectionJsonFile)
                    .ObserveOnThreadPool()
                    .SelectAwait((jsonFile, cancellationToken) => nexusModsLibrary.ParseCollectionJsonFile(jsonFile, cancellationToken))
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe((this, serviceProvider), static (collectionRoot, state) =>
                        {
                            var (self, serviceProvider) = state;

                            var instructions = CollectionInstructions.From(collectionRoot, serviceProvider);

                            self.InstructionsRenderer = instructions.Collection;
                            self.RequiredModsInstructions = instructions.RequiredMods;
                            self.OptionalModsInstructions = instructions.OptionalMods;
                        }
                    ).AddTo(disposables);
            }
        );
    }

    private ValueTask OpenManualDownloadModal(CollectionDownloadExternal.ReadOnly downloadEntity)
    {
        _overlayController.Enqueue(new ManualDownloadRequiredOverlayViewModel(_serviceProvider, downloadEntity, _targetLoadout, IsEmbedded));
        return ValueTask.CompletedTask;
    }

    private async ValueTask InstallItem(CollectionDownloadEntity.ReadOnly download, CancellationToken cancellationToken)
    {
        if (WillUpdateInstalledRevision.Value || IsOlderThanInstalledRevision.Value)
        {
            _notificationService.ShowToast(Language.ToastNotification_Update_collection_first, ToastNotificationVariant.Failure);
            return;
        }

        if (IsInstalling.Value)
        {
            _notificationService.ShowToast(Language.ToastNotification_Collection_is_busy, ToastNotificationVariant.Failure);
            return;
        }

        var monitor = _serviceProvider.GetRequiredService<IJobMonitor>();

        var job = await InstallCollectionDownloadJob.Create(
            serviceProvider: _serviceProvider,
            targetLoadout: _targetLoadout,
            download: download,
            cancellationToken: cancellationToken,
            unattended: true
        );

        try
        {
            await monitor.Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(job);
        }
        catch (ReviewRequiredException)
        {
            // The job has recorded the mod as pending; the collection's review list is where the user sees it.
        }
    }

    /// <summary>
    /// The tab's title: the collection's name, plus the revision number when a newer revision exists, so two revisions
    /// of one collection can be told apart in the tab strip.
    /// </summary>
    /// <summary>
    /// The status line of an installed collection: ready, or how many mods wait for review.
    /// </summary>
    public static string InstalledStatusText(int numPending) => numPending switch
    {
        <= 0 => Language.CollectionDownloadViewModel_CollectionDownloadViewModel_Ready_to_play___All_required_mods_installed,
        1 => Language.CollectionDownloadViewModel_Installed_one_mod_needs_review,
        _ => string.Format(Language.CollectionDownloadViewModel_Installed_mods_need_review, numPending),
    };

    public static string TabTitleOf(string collectionName, RevisionNumber revision, Optional<RevisionNumber> newestRevision) =>
        newestRevision.HasValue ? string.Format(Language.CollectionDownloadViewModel_TabTitleWithRevision, collectionName, revision) : collectionName;

    public BindableReactiveProperty<bool> IsInstalled { get; } = new(value: false);

    public BindableReactiveProperty<bool> WillUpdateInstalledRevision { get; } = new(value: false);

    public BindableReactiveProperty<bool> IsOlderThanInstalledRevision { get; } = new(value: false);

    public BindableReactiveProperty<bool> HasInstalledAllOptionalItems { get; } = new(value: false);

    private readonly BehaviorSubject<bool> _canDownloadRequiredItems = new(initialValue: false);
    private readonly BehaviorSubject<bool> _canDownloadOptionalItems = new(initialValue: false);
    private readonly BehaviorSubject<bool> _isDownloadingRequiredItems = new(initialValue: false);
    private readonly BehaviorSubject<bool> _isDownloadingOptionalItems = new(initialValue: false);
    public BindableReactiveProperty<bool> IsDownloading { get; }

    private readonly BehaviorSubject<bool> _canInstallRequiredItems = new(initialValue: false);
    private readonly BehaviorSubject<bool> _canInstallOptionalItems = new(initialValue: false);
    private bool _installJobRunning;
    private bool _updateRunning;

    /// <summary>How the revision installed in the loadout relates to this page's revision.</summary>
    private enum InstalledRevision { None, Older, Newer }

    private readonly SourceCache<PendingReviewRow, EntityId> _pendingRows = new(static row => row.RowId);
    private readonly ObservableCollectionExtended<PendingReviewRow> _pendingItems = [];
    private readonly BehaviorSubject<bool> _canRetryPendingItems = new(initialValue: false);

    public ReadOnlyObservableCollection<PendingReviewRow> PendingItems => field ??= new ReadOnlyObservableCollection<PendingReviewRow>(_pendingItems);
    public BindableReactiveProperty<int> PendingCount { get; } = new(value: 0);

    public BindableReactiveProperty<bool> IsInstalling { get; } = new(value: false);
    public BindableReactiveProperty<CollectionInstallProgress.Snapshot?> InstallProgress { get; } = new(value: null);
    public BindableReactiveProperty<IModInstallRows?> InstallRows { get; } = new(value: null);

    public BindableReactiveProperty<bool> IsUpdateAvailable { get; }
    public BindableReactiveProperty<Optional<RevisionNumber>> NewestRevisionNumber { get; } = new();

    public bool IsEmbedded { get; }

    public string Name => _collection.Name;
    public string Summary => _collection.Summary.ValueOr(string.Empty);
    public ulong EndorsementCount => _collection.Endorsements.ValueOr(0ul);
    public ulong TotalDownloads => _collection.TotalDownloads.ValueOr(0ul);
    public string Category => _collection.Category.Name;
    public Size TotalSize => _revision.TotalSize.ValueOr(Size.Zero);
    public Percent OverallRating => Percent.Create(_revision.Collection.RecentRating.ValueOr(0), maximum: 100);

    public string AuthorName => _collection.Author.Name;
    public bool IsAdult => _revision.IsAdult.ValueOr(false);
    public CollectionSlug Slug => _collection.Slug;
    public RevisionNumber RevisionNumber => _revision.RevisionNumber;

    [Reactive] public partial IMarkdownRendererViewModel? InstructionsRenderer { get; set; }
    [Reactive] public partial ModInstructions[] RequiredModsInstructions { get; set; } = [];
    [Reactive] public partial ModInstructions[] OptionalModsInstructions { get; set; } = [];

    public int RequiredDownloadsCount { get; }
    public int OptionalDownloadsCount { get; }
    [Reactive] public partial int CountDownloadedOptionalItems { get; private set; }
    [Reactive] public partial int CountDownloadedRequiredItems { get; private set; }

    [Reactive] public partial Bitmap? TileImage { get; private set; }
    [Reactive] public partial Bitmap? BackgroundImage { get; private set; }
    [Reactive] public partial Bitmap? AuthorAvatar { get; private set; }
    [Reactive] public partial string CollectionStatusText { get; private set; } = "";

    [Reactive] public partial bool CanDownloadAutomatically { get; private set; }

    public ReactiveCommand<NavigationInformation> CommandViewCollection { get; }
    public ReactiveCommand<Unit> CommandDownloadRequiredItems { get; }
    public ReactiveCommand<Unit> CommandInstallRequiredItems { get; }
    public ReactiveCommand<Unit> CommandDownloadOptionalItems { get; }
    public ReactiveCommand<Unit> CommandInstallOptionalItems { get; }
    public ReactiveCommand<Unit> CommandUpdateCollection { get; }
    public ReactiveCommand<PendingReviewRow> CommandReviewPendingItem { get; }
    public ReactiveCommand<PendingReviewRow> CommandDismissPendingItem { get; }
    public ReactiveCommand<Unit> CommandRetryPendingItems { get; }

    public ReactiveCommand<Unit> CommandViewOnNexusMods { get; }
    public ReactiveCommand<Unit> CommandOpenJsonFile { get; }
    public ReactiveCommand<Unit> CommandDeleteAllDownloads { get; }
    public ReactiveCommand<Unit> CommandDeleteCollectionRevision { get; }
}

public readonly record struct InstallMessage(CollectionDownloadEntity.ReadOnly DownloadEntity);

public readonly record struct DownloadNexusModsMessage(CollectionDownloadNexusMods.ReadOnly DownloadEntity);

public readonly record struct DownloadExternalMessage(CollectionDownloadExternal.ReadOnly DownloadEntity);

public readonly record struct ManualDownloadOpenModal(CollectionDownloadExternal.ReadOnly DownloadEntity);

public class CollectionDownloadTreeDataGridAdapter :
    TreeDataGridAdapter<CompositeItemModel<EntityId>, EntityId>,
    ITreeDataGirdMessageAdapter<OneOf<InstallMessage, DownloadNexusModsMessage, DownloadExternalMessage, ManualDownloadOpenModal>>
{
    private readonly CollectionRevisionMetadata.ReadOnly _revisionMetadata;
    private readonly LoadoutId _targetLoadout;
    private readonly IServiceProvider _serviceProvider;

    public R3.ReactiveProperty<CollectionDownloadsFilter> Filter { get; } = new(value: CollectionDownloadsFilter.OnlyRequired);

    public Subject<OneOf<InstallMessage, DownloadNexusModsMessage, DownloadExternalMessage, ManualDownloadOpenModal>> MessageSubject { get; } = new();

    public CollectionDownloadTreeDataGridAdapter(
        IServiceProvider serviceProvider,
        CollectionRevisionMetadata.ReadOnly revisionMetadata,
        LoadoutId targetLoadout) : base(serviceProvider)
    {
        _revisionMetadata = revisionMetadata;
        _targetLoadout = targetLoadout;
        _serviceProvider = serviceProvider;
    }

    protected override IObservable<IChangeSet<CompositeItemModel<EntityId>, EntityId>> GetRootsObservable(bool viewHierarchical)
    {
        // Resolved here, not in the constructor, so a design-time adapter that never lists rows needs no data provider.
        return _serviceProvider.GetRequiredService<CollectionDataProvider>().ObserveCollectionItems(_revisionMetadata, Filter.AsSystemObservable(), _targetLoadout);
    }

    protected override void BeforeModelActivationHook(CompositeItemModel<EntityId> model)
    {
        base.BeforeModelActivationHook(model);

        model.SubscribeToComponentAndTrack<CollectionComponents.InstallAction, CollectionDownloadTreeDataGridAdapter>(
            key: CollectionColumns.Actions.InstallComponentKey,
            state: this,
            factory: static (self, _, component) => component.CommandInstall.Subscribe(self, static (downloadEntity, self) => { self.MessageSubject.OnNext(new InstallMessage(downloadEntity)); })
        );

        model.SubscribeToComponentAndTrack<CollectionComponents.NexusModsDownloadAction, CollectionDownloadTreeDataGridAdapter>(
            key: CollectionColumns.Actions.NexusModsDownloadComponentKey,
            state: this,
            factory: static (self, _, component) =>
                component.CommandDownload.Subscribe(self, static (downloadEntity, self) => { self.MessageSubject.OnNext(new DownloadNexusModsMessage(downloadEntity)); })
        );

        model.SubscribeToComponentAndTrack<CollectionComponents.ExternalDownloadAction, CollectionDownloadTreeDataGridAdapter>(
            key: CollectionColumns.Actions.ExternalDownloadComponentKey,
            state: this,
            factory: static (self, _, component) =>
                component.CommandDownload.Subscribe(self, static (downloadEntity, self) => { self.MessageSubject.OnNext(new DownloadExternalMessage(downloadEntity)); })
        );

        model.SubscribeToComponentAndTrack<CollectionComponents.ManualDownloadAction, CollectionDownloadTreeDataGridAdapter>(
            key: CollectionColumns.Actions.ManualDownloadComponentKey,
            state: this,
            factory: static (self, _, component) =>
                component.CommandOpenModal.Subscribe(self, static (downloadEntity, self) => { self.MessageSubject.OnNext(new ManualDownloadOpenModal(downloadEntity)); })
        );
    }

    protected override IColumn<CompositeItemModel<EntityId>>[] CreateColumns(bool viewHierarchical)
    {
        var nameColumn = ColumnCreator.Create<EntityId, SharedColumns.Name>();

        return
        [
            viewHierarchical ? ITreeDataGridItemModel<CompositeItemModel<EntityId>, EntityId>.CreateExpanderColumn(nameColumn) : nameColumn,
            ColumnCreator.Create<EntityId, LibraryColumns.ItemVersion>(),
            ColumnCreator.Create<EntityId, SharedColumns.ItemSize>(),
            ColumnCreator.Create<EntityId, CollectionColumns.Actions>(),
        ];
    }

    private bool _isDisposed;

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_isDisposed)
        {
            MessageSubject.Dispose();
            _isDisposed = true;
        }

        base.Dispose(disposing);
    }
}
