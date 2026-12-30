using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Collections.Types;
using SilverModManager.Abstractions.Collections.Json;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Library.Installers;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Games.FOMOD;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.NexusWebApi;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;

#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

namespace SilverModManager.Collections;
using CollectionMod = Mod;

[PublicAPI]
public class InstallCollectionDownloadJob : IJobDefinitionWithStart<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>
{
    public required ILogger Logger { get; init; }
    public required CollectionDownload.ReadOnly Item { get; init; }
    public required CollectionGroup.ReadOnly Group { get; init; }
    public required LoadoutId TargetLoadout { get; init; }
    public required CollectionMod CollectionMod { get; init; }
    public required NexusModsCollectionLibraryFile.ReadOnly SourceCollection { get; init; }
    private LibraryArchive.ReadOnly SourceCollectionArchive => SourceCollection.AsLibraryFile().ToLibraryArchive();

    public required IServiceProvider ServiceProvider { get; init; }
    public required IConnection Connection { get; init; }
    public required IFileStore FileStore { get; init; }
    public required ILibraryService LibraryService { get; init; }
    public required ILoadoutManager LoadoutManager { get; init; }

    public ILibraryItemInstaller? FallbackInstaller { get; init; }

    /// <summary>
    /// Installs the download with this installer instead of the ones the game offers: the review of a mod no installer claimed
    /// runs the manual installer here.
    /// </summary>
    public ILibraryItemInstaller? Installer { get; init; }
    public Optional<GamePath> FallbackCollectionInstallDirectory { get; init; }

    /// <summary>
    /// Never ask anyone: a mod that needs a person is recorded as a pending install and the job ends with
    /// <see cref="ReviewRequiredException"/> instead of opening an installer window.
    /// </summary>
    public bool Unattended { get; init; }

    /// <summary>
    /// Set when the download is installed on its own (from the collection page): the job then places it in the collection's
    /// order. A whole-collection install leaves it null and imports the order once, after all its downloads.
    /// </summary>
    public CollectionRoot? OrderManifest { get; init; }

    public static async ValueTask<InstallCollectionDownloadJob> Create(
        IServiceProvider serviceProvider,
        LoadoutId targetLoadout,
        CollectionDownload.ReadOnly download,
        CancellationToken cancellationToken,
        bool unattended = false,
        ILibraryItemInstaller? installer = null)
    {
        var connection = serviceProvider.GetRequiredService<IConnection>();

        var optionalCollectionGroup = CollectionDownloader.GetCollectionGroup(download.CollectionRevision, targetLoadout, connection.Db);
        if (!optionalCollectionGroup.HasValue) throw new InvalidOperationException("Collection must exist!");
        var collectionGroup = optionalCollectionGroup.Value.AsCollectionGroup();

        var sourceCollection = serviceProvider.GetRequiredService<CollectionDownloader>().GetLibraryFile(download.CollectionRevision);
        var nexusModsLibrary = serviceProvider.GetRequiredService<NexusModsLibrary>();

        var root = await nexusModsLibrary.ParseCollectionJsonFile(sourceCollection, cancellationToken);
        var collectionMod = root.Mods[download.ArrayIndex];

        return new InstallCollectionDownloadJob
        {
            Logger = serviceProvider.GetRequiredService<ILogger<InstallCollectionDownloadJob>>(),
            Item = download,
            CollectionMod = collectionMod,
            Group = collectionGroup,
            TargetLoadout = targetLoadout,
            SourceCollection = sourceCollection,
            OrderManifest = root,
            Unattended = unattended,
            Installer = installer,

            ServiceProvider = serviceProvider,
            Connection = connection,
            FileStore = serviceProvider.GetRequiredService<IFileStore>(),
            LibraryService = serviceProvider.GetRequiredService<ILibraryService>(),
            LoadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>(),
        };
    }

    /// <summary>
    /// The job Review runs for a pending mod of <paramref name="kind"/>: attended, with the advanced manual installer for a mod
    /// no installer claimed, and also for a saved-choices mod in a game that has no FOMOD installer, where the player can still
    /// place the files. Any other mod goes through the game's own installers and its FOMOD window.
    /// </summary>
    public static ValueTask<InstallCollectionDownloadJob> CreateForReview(
        IServiceProvider serviceProvider,
        LoadoutId targetLoadout,
        CollectionDownload.ReadOnly download,
        ReviewKind kind,
        CancellationToken cancellationToken)
    {
        var connection = serviceProvider.GetRequiredService<IConnection>();
        var game = Loadout.Load(connection.Db, targetLoadout).InstallationInstance.GetGame();
        var needsManual = kind == ReviewKind.NoInstaller || !game.LibraryItemInstallers.OfType<FomodXmlInstaller>().Any();
        var installer = needsManual ? serviceProvider.GetRequiredKeyedService<ILibraryItemInstaller>("AdvancedManualInstaller_Direct") : null;
        return Create(serviceProvider, targetLoadout, download, cancellationToken, unattended: false, installer: installer);
    }

    /// <inheritdoc/>
    public async ValueTask<LoadoutItemGroup.ReadOnly> StartAsync(IJobContext<InstallCollectionDownloadJob> context)
    {
        // Read before the install: finishing it retracts the row, and the row carries the stamp of the version it replaces.
        var pending = PendingInstalls.Find(Connection.Db, Group.Id, CollectionDownloadId.From(Item.Id));

        var (group, patchedFiles) = await Install(context);

        using var tx = Connection.BeginTransaction();

        // The mod is in the collection now, so whatever waited for a person is done.
        PendingInstalls.Retract(tx, Connection.Db, Group.Id, CollectionDownloadId.From(Item.Id));

        // Patch files
        foreach (var patchedFile in patchedFiles)
        {
            if (!group.Children.TryGetFirst(x => LoadoutFile.Hash.TryGetValue(x, out var hash) && hash == patchedFile.OriginalFileHashes.XxHash3, out var fileToPatch))
            {
                Logger.LogWarning("Unable to find original file of patched file `{Path}` by hash `{OriginalHash}` in loadout group", patchedFile.FileName, patchedFile.OriginalFileHashes);
                continue;
            }

            tx.Add(fileToPatch.Id, LoadoutFile.Hash, patchedFile.PatchedFileHashes.XxHash3);
            tx.Add(fileToPatch.Id, LoadoutFile.Size, patchedFile.PatchedFileHashes.Size);
        }

        // Add missing data from the collection to the item. InstallBundledMod, InstallFomodWithPredefinedChoices,
        // and InstallReplicatedMod already stamp NexusCollectionItemLoadoutGroup with Item.Name in their own
        // transactions; only LoadoutManager.InstallItem returns a plain group missing those attributes.
        if (!group.TryGetAsNexusCollectionItemLoadoutGroup(out _))
        {
            tx.Add(group.Id, LoadoutItem.Name, CollectionMod.Source.LogicalFilename ?? CollectionMod.Name);
            tx.Add(group.Id, NexusCollectionItemLoadoutGroup.Download, Item);
            tx.Add(group.Id, NexusCollectionItemLoadoutGroup.IsRequired, Item.IsRequired);
        }

        var db = tx.IsEmpty ? group.Db : (await tx.Commit()).Db;
        if (OrderManifest is not { } root) return LoadoutItemGroup.Load(db, group.LoadoutItemGroupId);

        // The row and its stamp are gone, so the replacement must be finished even when placing the mod throws or is cancelled;
        // nothing else knows which old version this mod takes the place of. It only acts when the new version is installed.
        try
        {
            return await PlaceInOrder(root, group.LoadoutItemGroupId);
        }
        finally
        {
            // Installed on its own, so no whole-collection run is around to finish the update this mod was part of.
            if (PendingInstalls.ReplacementOf(Connection.Db, pending) is { } slot)
                await CollectionUpdater.FinishReplacement(ServiceProvider, Connection, TargetLoadout, Group.Id, slot);
        }
    }

    /// <summary>Puts the one download in its listed slot of the collection's order, leaving the rest of the collection as the user has it.</summary>
    private async ValueTask<LoadoutItemGroup.ReadOnly> PlaceInOrder(CollectionRoot root, LoadoutItemGroupId installed)
    {
        var game = Loadout.Load(Connection.Db, TargetLoadout).InstallationInstance.GetGame();

        // The sort orders learn about the installed mod from a background subscription; seeding can only move rows that exist.
        await game.SortOrderManager.UpdateLoadOrders(TargetLoadout);

        // A fresh transaction: the install committed its own priority write, and SetGroupOrder must be the only writer in the one it joins.
        using var tx = Connection.BeginTransaction();
        CollectionOrderImport.Import(ServiceProvider, Connection.Db, TargetLoadout, game, root, Item.CollectionRevision,
            Group.AsLoadoutItemGroup().LoadoutItemGroupId, new HashSet<LoadoutItemGroupId> { installed }, tx);
        var result = await tx.Commit();
        return LoadoutItemGroup.Load(result.Db, installed);
    }

    private async ValueTask<(LoadoutItemGroup.ReadOnly, PatchedFile[])> Install(IJobContext<InstallCollectionDownloadJob> context)
    {
        if (Item.TryGetAsCollectionDownloadBundled(out var bundledDownload))
        {
            return (await InstallBundledMod(bundledDownload), []);
        }

        PatchedFile[] patchedFiles = [];

        // GetLibraryFile below would throw NotSupportedException for an archive that left the library.
        if (CollectionDownloader.GetStatus(Item, Connection.Db).IsNotDownloaded()) throw new CollectionArchiveMissingException(Item.Name);

        var libraryFile = GetLibraryFile(Item, Connection.Db);
        if (CollectionMod.Patches.Count > 0)
        {
            if (!libraryFile.TryGetAsLibraryArchive(out var libraryArchive)) throw new NotSupportedException("Expected library file to be an archive");
            patchedFiles = await PatchFiles(libraryArchive, cancellationToken: context.CancellationToken);
        }

        if (CollectionMod.Hashes.Length > 0)
        {
            return (await InstallReplicatedMod(patchedFiles), []);
        }

        try
        {
            // An installer handed in by Review replaces the game's installers, the FOMOD one with the saved choices included.
            if (CollectionMod.Choices is { Type: ChoicesType.fomod } choices && Installer is null)
            {
                return (await InstallFomodWithPredefinedChoices(choices, context.CancellationToken), patchedFiles);
            }

            var result = await LoadoutManager.InstallItem(
                libraryFile.AsLibraryItem(),
                TargetLoadout,
                parent: Group.AsLoadoutItemGroup().LoadoutItemGroupId,
                installer: Installer,
                // NOTE(erri120): https://github.com/Nexus-Mods/NexusMods.App/issues/2553
                // The advanced installer shouldn't appear when installing collections,
                // the decision was made that the app should behave similar to Vortex,
                // which installs unknown stuff into a "default folder"
                fallbackInstaller: FallbackInstaller,
                unattended: Unattended
            );

            var installedGroup = result.LoadoutItemGroup
                ?? throw new InvalidOperationException($"Installing '{Item.Name}' did not create a loadout group");
            return (installedGroup, patchedFiles);
        }
        catch (ReviewRequiredException e)
        {
            // Written in a transaction of its own: the rows must outlive a cancelled or failed collection install.
            Logger.LogInformation("`{DownloadName}` (index={Index}) needs a person: {Reason}", Item.Name, Item.ArrayIndex, e.Reason);
            await PendingInstalls.Record(Connection, Group.Id, Item, e.Kind, e.Reason);
            throw;
        }
    }

    private Task<LoadoutItemGroup.ReadOnly> InstallBundledMod(CollectionDownloadBundled.ReadOnly download) => LoadoutManager.InstallItemWrapper(TargetLoadout, tx =>
    {
        // Bundled mods are found inside the collection archive, so we'll have to find the files that are prefixed with the mod's source file expression.
        var prefixPath = RelativePath.FromUnsanitizedInput("bundled").Join(download.BundledPath);
        var prefixFiles = SourceCollectionArchive.Children.Where(f => f.Path.InFolder(prefixPath)).ToArray();

        var modGroup = new NexusCollectionBundledLoadoutGroup.New(tx, out var id)
        {
            CollectionLibraryFileId = SourceCollection,
            BundleDownloadId = download,
            NexusCollectionItemLoadoutGroup = new NexusCollectionItemLoadoutGroup.New(tx, id)
            {
                IsRequired = download.AsCollectionDownload().IsRequired,
                DownloadId = download.AsCollectionDownload(),
                LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
                {
                    IsGroup = true,
                    LoadoutItem = new LoadoutItem.New(tx, id)
                    {
                        Name = download.AsCollectionDownload().Name,
                        LoadoutId = TargetLoadout,
                        ParentId = Group.Id,
                    },
                },
            },
        };

        // NOTE(erri120): for details see https://github.com/Nexus-Mods/NexusMods.App/issues/2630#issuecomment-2653787872
        var parentPath = FallbackCollectionInstallDirectory.ValueOr(() => new GamePath(LocationId.Game, ""));

        foreach (var file in prefixFiles)
        {
            // Remove the prefix path from the file path
            var fixedPath = file.Path.RelativeTo(prefixPath);

            // Fill out the rest of the file information
            _ = new LoadoutFile.New(tx, out var fileId)
            {
                Hash = file.AsLibraryFile().Hash,
                Size = file.AsLibraryFile().Size,
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, fileId)
                {
                    TargetPath = (fileId, parentPath.LocationId, parentPath.Path.Join(fixedPath)),
                    LoadoutItem = new LoadoutItem.New(tx, fileId)
                    {
                        Name = file.Path,
                        LoadoutId = TargetLoadout,
                        ParentId = modGroup.Id,
                    },
                },
            };
        }

        return Task.FromResult(LoadoutItemGroupId.From(id.Value));
    });

    /// <summary>
    /// This is how we should get a fomod installer. We don't want to get it from DI or new it up, because
    /// the game may set custom target folders or other settings. So we'll have to get the game instance
    /// and find the installer that matches the type 
    /// </summary>
    private FomodXmlInstaller GetFomodXmlInstaller(CancellationToken cancellationToken)
    {
        var loadout = Loadout.Load(Connection.Db, TargetLoadout);
        var game = loadout.InstallationInstance.GetGame();
        var installer = game.LibraryItemInstallers.OfType<FomodXmlInstaller>().FirstOrDefault();
        
        if (installer is not null) return installer;

        // A game without a FOMOD installer cannot apply saved choices: an unattended install records the mod as pending, an attended one fails.
        if (Unattended) throw new ReviewRequiredException(ReviewKind.NeedsChoices, CollectionMod.Name, "the game has no FOMOD installer");
        throw new InvalidOperationException("FomodXmlInstaller not found");
    }

    /// <summary>Keeps the link invariant for the installs that write the link themselves instead of going through the install job.</summary>
    private void AddTargetGame(ITransaction tx, LibraryFile.ReadOnly libraryFile)
        => LibraryDestinations.Add(tx, libraryFile.Id, new LoadoutAcquisition(TargetLoadout).Destination(Connection.Db));

    /// <summary>
    /// Install a fomod with predefined choices.
    /// </summary>
    private Task<LoadoutItemGroup.ReadOnly> InstallFomodWithPredefinedChoices(Choices choices, CancellationToken cancellationToken) => LoadoutManager.InstallItemWrapper(TargetLoadout, async tx =>
    {
        var libraryFile = GetLibraryFile(Item, Connection.Db);
        if (!libraryFile.TryGetAsLibraryArchive(out var libraryArchive)) throw new NotSupportedException();

        var fomodInstaller = GetFomodXmlInstaller(cancellationToken);

        var loadoutItemGroup = new LoadoutItemGroup.New(tx, out var id)
        {
            IsGroup = true,
            LoadoutItem = new LoadoutItem.New(tx, id)
            {
                Name = Item.Name,
                LoadoutId = TargetLoadout,
                ParentId = Group.Id,
            },
        };

        var nexusCollectionItemLoadoutGroup = new NexusCollectionItemLoadoutGroup.New(tx, id)
        {
            DownloadId = Item,
            IsRequired = Item.IsRequired,
            LoadoutItemGroup = loadoutItemGroup,
        };
        
        _ = new LibraryLinkedLoadoutItem.New(tx, id)
        {
            LibraryItemId = libraryFile.AsLibraryItem(),
            LoadoutItemGroup = nexusCollectionItemLoadoutGroup.GetLoadoutItemGroup(tx),
        };
        AddTargetGame(tx, libraryFile);

        var loadout = new Loadout.ReadOnly(Connection.Db, TargetLoadout);

        var options = choices.Options;
        await fomodInstaller.ExecuteWithSavedChoicesAsync(libraryArchive, loadoutItemGroup, tx, loadout, options, CollectionMod.Name, allowPrompt: !Unattended, cancellationToken);

        return loadoutItemGroup;
    });

    /// <summary>
    /// This sort of install is a bit strange. The Hashes field contains pairs of MD5 hashes and paths. The paths are
    /// the target locations of the mod files. The MD5 hashes are the hashes of the files. So it's a fromHash->toPath
    /// situation. We don't store the MD5 hashes in the database, so we'll have to calculate them on the fly.
    /// </summary>
    /// <param name="patchedFiles"></param>
    private Task<LoadoutItemGroup.ReadOnly> InstallReplicatedMod(PatchedFile[] patchedFiles) => LoadoutManager.InstallItemWrapper(TargetLoadout, async tx =>
    {
        // So collections hash everything by MD5, so we'll have to collect MD5 information for the files in the archive.
        // We don't do this during indexing into the library because this is the only case where we need MD5 hashes.
        ConcurrentDictionary<Md5Value, HashMapping> hashes = new();

        var libraryFile = GetLibraryFile(Item, Connection.Db);
        if (!libraryFile.TryGetAsLibraryArchive(out var libraryArchive))
            throw new NotImplementedException();

        await Parallel.ForEachAsync(libraryArchive.Children, new ParallelOptions { MaxDegreeOfParallelism = HashingLimits.FileReaders }, async (child, token) =>
        {
            await using var stream = await FileStore.GetFileStream(child.AsLibraryFile().Identity, token);
            var md5 = await Md5Hasher.HashAsync(stream, cancellationToken: token);

            var file = child.AsLibraryFile();
            hashes[md5] = new HashMapping()
            {
                Identity = file.Identity,
                Size = file.Size,
            };
        });

        foreach (var patchedFile in patchedFiles)
        {
            if (!hashes.ContainsKey(patchedFile.OriginalFileHashes.Md5))
            {
                Logger.LogWarning("Archive doesn't contain a file matching the MD5 hash {MD5Hash} of a file to patch", patchedFile.OriginalFileHashes.Md5);
                continue;
            }

            var hashMapping = new HashMapping
            {
                Identity = FileIdentity.XxHash3(patchedFile.PatchedFileHashes.XxHash3),
                Size = patchedFile.PatchedFileHashes.Size,
            };

            hashes[patchedFile.PatchedFileHashes.Md5] = hashMapping;
        }

        var group = new NexusCollectionReplicatedLoadoutGroup.New(tx, out var id)
        {
            IsReplicated = true,
            NexusCollectionItemLoadoutGroup = new NexusCollectionItemLoadoutGroup.New(tx, id)
            {
                DownloadId = Item,
                IsRequired = Item.IsRequired,
                LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
                {
                    IsGroup = true,
                    LoadoutItem = new LoadoutItem.New(tx, id)
                    {
                        Name = Item.Name,
                        LoadoutId = TargetLoadout,
                        ParentId = Group.Id,
                    },
                },
            },
        };

        _ = new LibraryLinkedLoadoutItem.New(tx, id)
        {
            LibraryItemId = libraryFile.AsLibraryItem(),
            LoadoutItemGroup = group.GetNexusCollectionItemLoadoutGroup(tx).GetLoadoutItemGroup(tx),
        };
        AddTargetGame(tx, libraryFile);

        // Now we map the files to their locations based on the hashes
        foreach (var pair in CollectionMod.Hashes)
        {
            // Vortex lists every file it installed, and the library leaves source files no game loads out of the archive.
            if (NeverLoadedFiles.IsNeverLoaded(pair.Path)) continue;

            // Try and find the hash we are looking for
            if (!hashes.TryGetValue(pair.MD5, out var libraryItem))
                throw new InvalidOperationException("The hash was not found in the archive.");

            // Map the file to the specific path
            _ = new LoadoutFile.New(tx, out var fileId)
            {
                Hash = libraryItem.Identity.XxHash3(),
                Size = libraryItem.Size,
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, fileId)
                {
                    TargetPath = (fileId, LocationId.Game, pair.Path),
                    LoadoutItem = new LoadoutItem.New(tx, fileId)
                    {
                        Name = pair.Path,
                        LoadoutId = TargetLoadout,
                        ParentId = group.Id,
                    },
                },
            };
        }

        return group.Id;
    });

    private async ValueTask<PatchedFile[]> PatchFiles(LibraryArchive.ReadOnly srcArchive, CancellationToken cancellationToken)
    {
        var srcFiles = srcArchive.Children.ToFrozenDictionary(static x => x.Path, static x => x.AsLibraryFile());
        var collectionFiles = SourceCollectionArchive.Children.ToFrozenDictionary(static x => x.Path, static x => x.AsLibraryFile());

        // A patched source file would not be in the library's archive either (see InstallReplicatedMod).
        var patches = CollectionMod.Patches.Where(patch => !NeverLoadedFiles.IsNeverLoaded(patch.Key)).ToArray();
        var results = new ValueTuple<PatchedFile, MemoryStream>[patches.Length];

        await Parallel.ForAsync(fromInclusive: 0, toExclusive: patches.Length, parallelOptions: new ParallelOptions { MaxDegreeOfParallelism = HashingLimits.FileReaders, CancellationToken = cancellationToken }, async (i, innerCancellationToken) =>
        {
            var patch = patches[i];
            var result = await PatchFile(patch.Key, patch.Value, srcFiles, collectionFiles, cancellationToken: innerCancellationToken);
            results[i] = result;
        });

        var archivedFileEntries = results.Select(static tuple => new ArchivedFileEntry(
            streamFactory: new MemoryStreamFactory(name: tuple.Item1.FileName, stream: tuple.Item2),
            identity: FileIdentity.XxHash3(tuple.Item1.PatchedFileHashes.XxHash3),
            size: tuple.Item1.PatchedFileHashes.Size
        )).ToArray();

        await FileStore.BackupFiles(archivedFileEntries, deduplicate: true, token: cancellationToken);

        if (ApplicationConstants.IsDebug)
        {
            foreach (var result in results)
            {
                var (patchedFile, _) = result;
                var identity = FileIdentity.XxHash3(patchedFile.PatchedFileHashes.XxHash3);
                var hasFile = await FileStore.HaveFile(identity);
                Debug.Assert(hasFile, "expected the file store to have the file it just backed up...");
            }
        }

        return results.Select(static x => x.Item1).ToArray();
    }

    private record struct PatchedFile(RelativePath FileName, MultiHash PatchedFileHashes, MultiHash OriginalFileHashes);

    private async ValueTask<(PatchedFile, MemoryStream)> PatchFile(
        RelativePath srcPath,
        Crc32Value expectedHash,
        FrozenDictionary<RelativePath, LibraryFile.ReadOnly> srcFiles,
        FrozenDictionary<RelativePath, LibraryFile.ReadOnly> collectionFiles,
        CancellationToken cancellationToken)
    {
        if (!srcFiles.TryGetValue(srcPath, out var srcFile)) throw new KeyNotFoundException($"Collection download archive doesn't contain file `{srcPath}`");

        var patchName = RelativePath.FromUnsanitizedInput($"patches/{CollectionMod.Name}/{srcPath}.diff");
        if (!collectionFiles.TryGetValue(patchName, out var patchFile)) throw new KeyNotFoundException($"Collection archive doesn't contain file `{patchName}`");

        var patchedFileStream = new MemoryStream(capacity: (int)srcFile.Size.Value);
        var (originalFileHashes, patchedFileHashes) = await PatchFile(fileToPatch: srcFile, patchDataFile: patchFile, expectedHash: expectedHash, outputStream: patchedFileStream, cancellationToken: cancellationToken);

        var patchedFile = new PatchedFile(
            FileName: srcPath,
            PatchedFileHashes: patchedFileHashes,
            OriginalFileHashes: originalFileHashes
        );

        Debug.Assert(Size.FromLong(patchedFileStream.Length) == patchedFileHashes.Size.Value);
        Logger.LogDebug("Patching result: `{PatchedFile}`", patchedFile);

        patchedFileStream.Position = 0;
        return (patchedFile, patchedFileStream);
    }

    private async ValueTask<(MultiHash OriginalFileHashes, MultiHash PatchedFileHashes)> PatchFile(LibraryFile.ReadOnly fileToPatch, LibraryFile.ReadOnly patchDataFile, Crc32Value expectedHash, Stream outputStream, CancellationToken cancellationToken)
    {
        await using var inputStream = await FileStore.GetFileStream(fileToPatch.Identity, token: cancellationToken);

        var originalFileHashes = await MultiHasher.HashStream(inputStream, cancellationToken: cancellationToken);
        if (originalFileHashes.Crc32 != expectedHash.Value) throw new InvalidOperationException("The source file's CRC32 hash does not match the expected hash.");

        inputStream.Position = 0;

        var patchData = await FileStore.Load(patchDataFile.Identity, token: cancellationToken);
        PatchFile(inputStream, patchData, outputStream);

        outputStream.Position = 0;
        var patchedFileHashes = await MultiHasher.HashStream(outputStream, cancellationToken: cancellationToken);

        return (originalFileHashes, patchedFileHashes);
    }

    private static void PatchFile(Stream inputStream, byte[] patchData, Stream outputStream)
    {
        // NOTE(erri120): This patching library is kinda ass, the API isn't async, they create this memory stream multiple times, and generally allocate a bunch of memory.
        // I wouldn't be surprised if this line will show up in memory and performance diagnosers.
        BsDiff.BinaryPatch.Apply(inputStream, openPatchStream: () => new MemoryStream(patchData, writable: false), outputStream);
    }

    private LibraryFile.ReadOnly GetLibraryFile(CollectionDownload.ReadOnly download, IDb db)
    {
        var status = CollectionDownloader.GetStatus(download, Group, db);
        if (status.IsInLibrary(out var libraryItem)) return GetLibraryFile(libraryItem, download);

        if (status.IsInstalled(out var loadoutItem))
        {
            var libraryLinkedLoadoutItem = LibraryLinkedLoadoutItem.Load(loadoutItem.Db, loadoutItem.Id);
            if (!libraryLinkedLoadoutItem.IsValid()) throw new NotSupportedException($"Expected loadout item `{loadoutItem.Name}` for download `{download.Name}` (index={download.ArrayIndex}) to be linked to a library item");
            return GetLibraryFile(libraryLinkedLoadoutItem.LibraryItem, download);
        }

        throw new NotSupportedException($"Status for download `{download.Name}` (index={download.ArrayIndex}) is {status.Value.Index}");
    }

    private static LibraryFile.ReadOnly GetLibraryFile(LibraryItem.ReadOnly libraryItem, CollectionDownload.ReadOnly download)
    {
        if (!libraryItem.TryGetAsLibraryFile(out var libraryFile))
            throw new NotSupportedException($"Expected library item `{libraryItem.Name}` for download `{download.Name}` (index={download.ArrayIndex}) to be a library file");
        return libraryFile;
    }
}
