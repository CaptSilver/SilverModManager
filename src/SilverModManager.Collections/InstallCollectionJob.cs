using System.Collections.Concurrent;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Collections.Json;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Library.Installers;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Collections;

using ModAndDownload = (Mod Mod, CollectionDownload.ReadOnly Download);

/// <summary>
/// Job for installing a collection.
/// </summary>
public class InstallCollectionJob : IJobDefinitionWithStart<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly>
{ 
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
    /// <summary>
    /// The fallback installer needs the full game, not just its locator data.
    /// </summary>
    internal static IGame RequireGame(object game)
    {
        return game as IGame ?? throw new InvalidOperationException($"Game '{game.GetType().FullName}' is not an IGame, so a collection cannot be installed into it");
    }

    public required NexusModsCollectionLibraryFile.ReadOnly SourceCollection { get; init; }
    public required CollectionRevisionMetadata.ReadOnly RevisionMetadata { get; init; }
    public required CollectionDownload.ReadOnly[] Items { get; init; }
    public required Optional<NexusCollectionLoadoutGroup.ReadOnly> Group { get; init; }

    /// <summary>
    /// Leaves the group's enabled/disabled state as the user has it. An update sets this: a mod that fails to install keeps its
    /// old version in the loadout, so the collection stays usable and must not be switched off because of it.
    /// </summary>
    public bool PreserveEnabledState { get; init; }

    /// <summary>
    /// Replacements an earlier group of this collection carried on its pending rows. A reinstall removes that group and with it
    /// the rows, so the job stamps them again on whichever of these mods go pending, and finishes the ones that install.
    /// </summary>
    public IReadOnlyList<ReplacedSlot> CarriedReplacements { get; init; } = [];

    public required IServiceProvider ServiceProvider { get; init; }
    public required IFileStore FileStore { get; init; }
    public required ILibraryService LibraryService { get; init; }
    public required ILoadoutManager LoadoutManager { get; init; }
    public required IConnection Connection { get; init; }
    public required LoadoutId TargetLoadout { get; init; }
    public required NexusModsLibrary NexusModsLibrary { get; init; }
    public required ILogger Logger { get; init; }
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member

    private readonly ConcurrentQueue<FailedItem> _failedItems = new();
    private readonly ConcurrentQueue<PendingItem> _pendingItems = new();

    /// <summary>
    /// The mods that need a person to finish them, with why. Complete once the job has finished.
    /// </summary>
    public IReadOnlyList<PendingItem> PendingItems => _pendingItems.ToArray();

    /// <summary>
    /// The mods that could not be installed, with the reason. A failing mod doesn't stop the collection,
    /// so this is how a caller learns what was skipped. Complete once the job has finished.
    /// </summary>
    public IReadOnlyList<FailedItem> FailedItems => _failedItems.ToArray();

    /// <summary>
    /// How far the install is. Observe <see cref="CollectionInstallProgress.Changes"/> to follow it live.
    /// </summary>
    public CollectionInstallProgress Progress { get; } = new();

    /// <summary>
    /// A mod of the collection that failed to install.
    /// </summary>
    /// <param name="Download">The collection item that failed.</param>
    /// <param name="Name">Name of the mod in the collection.</param>
    /// <param name="Exception">What went wrong.</param>
    public record FailedItem(CollectionDownload.ReadOnly Download, string Name, Exception Exception)
    {
        /// <summary>
        /// The message of <see cref="Exception"/>, for showing to the user.
        /// </summary>
        public string Reason => Exception.Message;
    }

    /// <summary>
    /// A mod of the collection that waits for a person.
    /// </summary>
    /// <param name="Download">The collection item that waits.</param>
    /// <param name="Name">Name of the mod in the collection.</param>
    /// <param name="Kind">What kind of help the mod needs.</param>
    /// <param name="Reason">The installer's own explanation. May be empty.</param>
    public record PendingItem(CollectionDownload.ReadOnly Download, string Name, ReviewKind Kind, string Reason);

    /// <summary>
    /// Factory.
    /// </summary>
    public static IJobTask<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly> Create(
        IServiceProvider provider,
        LoadoutId target,
        NexusModsCollectionLibraryFile.ReadOnly source,
        CollectionRevisionMetadata.ReadOnly revisionMetadata,
        CollectionDownload.ReadOnly[] items,
        bool preserveEnabledState = false,
        IReadOnlyList<ReplacedSlot>? carriedReplacements = null)
    {
        var connection = provider.GetRequiredService<IConnection>();
        var group = CollectionDownloader.GetCollectionGroup(revisionMetadata, target, connection.Db);

        var monitor = provider.GetRequiredService<IJobMonitor>();

        var job = new InstallCollectionJob
        {
            Group = group,
            Items = items,
            PreserveEnabledState = preserveEnabledState,
            CarriedReplacements = carriedReplacements ?? [],
            TargetLoadout = target,
            SourceCollection = source,
            RevisionMetadata = revisionMetadata,
            ServiceProvider = provider,
            Connection = connection,
            FileStore = provider.GetRequiredService<IFileStore>(),
            LibraryService = provider.GetRequiredService<ILibraryService>(),
            LoadoutManager = provider.GetRequiredService<ILoadoutManager>(),
            NexusModsLibrary = provider.GetRequiredService<NexusModsLibrary>(),
            Logger = provider.GetRequiredService<ILogger<InstallCollectionJob>>(),
        };

        return monitor.Begin<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly>(job);
    }

    /// <summary>
    /// Installs the collection.
    /// </summary>
    public async ValueTask<NexusCollectionLoadoutGroup.ReadOnly> StartAsync(IJobContext<InstallCollectionJob> context)
    {
        Logger.LogInformation("Starting installation of `{CollectionName}/{RevisionNumber}`", RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
        _failedItems.Clear();
        _pendingItems.Clear();

        var g = Group.Convert(static x => x.AsCollectionGroup());
        var items = Items
            .Where(item => !CollectionDownloader.GetStatus(item, g, Connection.Db).IsInstalled(out _))
            .ToArray();

        var skipCount = Items.Length - items.Length;
        if (skipCount > 0) Logger.LogInformation("Skipping `{Count}` already installed items for `{CollectionName}/{RevisionNumber}`", skipCount, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
        Logger.LogDebug("Installing {ToInstall} of the {Given} mods given for `{CollectionName}/{RevisionNumber}` into {Group}", items.Length, Items.Length,
            RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber, Group.HasValue ? $"the existing collection {Group.Value.Id}" : "a new collection");

        var toInstall = items.Select(static item => item.ArrayIndex).ToHashSet();
        Progress.Begin(
            total: items.Length,
            alreadyInstalled: skipCount,
            mods: Items.Select(item => (item.ArrayIndex, item.Name, AlreadyInstalled: !toInstall.Contains(item.ArrayIndex))));

        var missing = items
            .Where(item => !CollectionDownloader.GetStatus(item, Connection.Db).IsDownloaded())
            .Select(static item => item.Name)
            .ToArray();
        if (missing.Length > 0)
            throw new LoadoutVerbRefusedException(
                $"The collection cannot be installed because these items have not been downloaded: {string.Join(", ", missing)}.",
                "Missing collection downloads");

        var root = await NexusModsLibrary.ParseCollectionJsonFile(SourceCollection, context.CancellationToken);
        var modsAndDownloads = GatherDownloads(items, root);

        NexusCollectionLoadoutGroup.ReadOnly collectionGroup;
        if (Group.HasValue)
        {
            collectionGroup = Group.Value;
        }
        else
        {
            using var tx = Connection.BeginTransaction() ;
            var group = new NexusCollectionLoadoutGroup.New(tx, out var id)
            {
                CollectionId = RevisionMetadata.Collection,
                RevisionId = RevisionMetadata,
                LibraryFileId = SourceCollection,
                CollectionGroup = new CollectionGroup.New(tx, id)
                {
                    IsReadOnly = true,
                    LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
                    {
                        IsGroup = true,
                        LoadoutItem = new LoadoutItem.New(tx, id)
                        {
                            Name = RevisionMetadata.Collection.Name,
                            LoadoutId = TargetLoadout,
                            IsDisabled = true,
                        },
                    },
                },
            };

            var groupResult = await tx.Commit();
            collectionGroup = groupResult.Remap(group);
        }

        var containerId = collectionGroup.AsCollectionGroup().AsLoadoutItemGroup().LoadoutItemGroupId;
        var installedBefore = CollectionOrderImport.Children(Connection.Db, containerId);

        var loadout = Loadout.Load(Connection.Db, TargetLoadout);
        var game = RequireGame(loadout.InstallationInstance.Game);
        var fallbackInstaller = FallbackCollectionDownloadInstaller.Create(ServiceProvider, loadout, game);

        // Read before the installs retract the rows: a stamp says which older version a mod takes the place of.
        var db = Connection.Db;
        var replacements = PendingInstalls.For(db, collectionGroup.Id)
            .Select(row => PendingInstalls.ReplacementOf(db, row))
            .OfType<ReplacedSlot>()
            .Concat(CarriedReplacements)
            .ToArray();

        // Each mod's install retracts its pending row and with it the stamp, so a cancel or a failure in any step from here on
        // must still finish the replacements of the mods that did install. It only acts on slots whose new version is installed.
        try
        {
            await Parallel.ForEachAsync(modsAndDownloads, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = context.CancellationToken }, async (modAndDownload, _) =>
            {
                try
                {
                    Logger.LogDebug("Installing `{DownloadName}` (index={Index}) into `{CollectionName}/{RevisionNumber}`", modAndDownload.Mod.Name, modAndDownload.Download.ArrayIndex, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
                    Progress.ModStarted(modAndDownload.Download.ArrayIndex);
                    await InstallMod(modAndDownload, collectionGroup, fallbackInstaller, game.GetFallbackCollectionInstallDirectory(loadout.InstallationInstance));
                    Progress.ModInstalled(modAndDownload.Download.ArrayIndex);
                }
                catch (ReviewRequiredException e)
                {
                    Logger.LogDebug("`{DownloadName}` (index={Index}) of `{CollectionName}/{RevisionNumber}` needs a person: {Reason}", modAndDownload.Mod.Name, modAndDownload.Download.ArrayIndex, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber, e.Reason);
                    var pending = new PendingItem(modAndDownload.Download, modAndDownload.Mod.Name, e.Kind, e.Reason);
                    _pendingItems.Enqueue(pending);
                    Progress.ModNeedsReview(modAndDownload.Download.ArrayIndex, pending.Kind, pending.Reason);
                }
                catch (Exception e)
                {
                    Logger.LogFailure(e, "Failed to install `{DownloadName}` (index={Index}) into `{CollectionName}/{RevisionNumber}`", modAndDownload.Mod.Name, modAndDownload.Download.ArrayIndex, RevisionMetadata.Collection.Name, RevisionMetadata.RevisionNumber);
                    var failed = new FailedItem(modAndDownload.Download, modAndDownload.Mod.Name, e);
                    _failedItems.Enqueue(failed);
                    Progress.ModFailed(modAndDownload.Download.ArrayIndex, failed.Reason);
                }
            });

            var allRequiredItems = CollectionDownloader.GetItems(RevisionMetadata, CollectionDownloader.ItemType.Required);
            // A mod waiting for a person does not keep the collection off: it is a decision for the user, not a missing install.
            var pendingDownloads = PendingInstalls.For(Connection.Db, collectionGroup.Id).Select(static row => row.Download.Id).ToHashSet();
            var allRequiredItemsSatisfied = allRequiredItems.All(item => pendingDownloads.Contains(item.Id) || CollectionDownloader
                .GetStatus(item, collectionGroup.AsCollectionGroup(), db: Connection.Db)
                .IsInstalled(out _));
            {
                await LoadoutManager.ApplyCollectionDownloadRules(collectionGroup);

                // The sort orders learn about the installed mods from a background subscription; the order below can only seed rows that exist.
                await game.SortOrderManager.UpdateLoadOrders(TargetLoadout);

                using var tx = Connection.BeginTransaction();

                // A run over mods an earlier run installed ("install optional mods") must keep what the user did with those.
                IReadOnlySet<LoadoutItemGroupId>? newGroups = installedBefore.Count == 0
                    ? null
                    : CollectionOrderImport.Children(Connection.Db, containerId).Except(installedBefore).ToHashSet();

                // ApplyCollectionDownloadRules above has already committed its own priority write; SetGroupOrder must be the only priority writer in the transaction it joins.
                CollectionOrderImport.Import(ServiceProvider, Connection.Db, TargetLoadout, game, root, RevisionMetadata, containerId, newGroups, tx);

                if (PreserveEnabledState)
                {
                    // Nothing to do: the state is the user's.
                }
                else if (allRequiredItemsSatisfied)
                {
                    // A group enabled by an earlier run no longer has the marker; retracting it again retracts a datom that doesn't exist.
                    var isDisabled = LoadoutItem.Load(Connection.Db, collectionGroup.Id).IsDisabled;
                    if (isDisabled) tx.Retract(collectionGroup.Id, LoadoutItem.Disabled, Null.Instance);
                }
                else
                {
                    tx.Add(collectionGroup.Id, LoadoutItem.Disabled, Null.Instance);
                }

                var result = await tx.Commit();
                collectionGroup = NexusCollectionLoadoutGroup.Load(result.Db, collectionGroup.Id);
            }

            var leftDisabled = PreserveEnabledState ? LoadoutItem.Load(Connection.Db, collectionGroup.Id).IsDisabled : !allRequiredItemsSatisfied;
            Progress.Finish(leftDisabled: leftDisabled);

            return collectionGroup;
        }
        finally
        {
            await PendingInstalls.StampReplacements(Connection, collectionGroup.Id, CarriedReplacements);
            await CollectionUpdater.FinishReplacements(ServiceProvider, Connection, TargetLoadout, collectionGroup.Id, replacements);
        }
    }

    private IJobTask<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly> InstallMod(
        ModAndDownload modAndDownload,
        NexusCollectionLoadoutGroup.ReadOnly collectionGroup,
        ILibraryItemInstaller? fallbackInstaller,
        Optional<GamePath> fallbackCollectionInstallDirectory)
    {
        var monitor = ServiceProvider.GetRequiredService<IJobMonitor>();

        var job = new InstallCollectionDownloadJob
        {
            Logger = ServiceProvider.GetRequiredService<ILogger<InstallCollectionJob>>(),
            Item = modAndDownload.Download,
            CollectionMod = modAndDownload.Mod,
            Group = collectionGroup.AsCollectionGroup(),
            TargetLoadout = TargetLoadout,
            SourceCollection = SourceCollection,

            ServiceProvider = ServiceProvider,
            Connection = Connection,
            FileStore = FileStore,
            LibraryService = LibraryService,
            LoadoutManager = LoadoutManager,

            FallbackInstaller = fallbackInstaller,
            FallbackCollectionInstallDirectory = fallbackCollectionInstallDirectory,
            Unattended = true,
        };

        return monitor.Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(job);
    }

    private static List<ModAndDownload> GatherDownloads(CollectionDownload.ReadOnly[] items, CollectionRoot root)
    {
        var map = items.ToDictionary(static download => download.ArrayIndex, static download => download);
        var list = new List<ModAndDownload>();

        foreach (var kv in map)
        {
            var (index, download) = kv;
            var mod = root.Mods[index];

            list.Add((mod, download));
        }

        return list;
    }
}
