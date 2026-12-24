using NexusMods.Paths;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Games.FOMOD;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Collections;

internal sealed record LocalCollectionInstallEntry(
    string? LibraryItemId,
    string? File,
    string? Name,
    FomodOption[]? FomodChoices);

internal sealed record LocalCollectionInstallOutcome(
    string Target,
    string? GroupId,
    string? GroupName,
    int FileCount,
    string? Error);

internal sealed class LocalCollectionInstaller(
    IConnection connection,
    ILibraryService libraryService,
    ILoadoutManager loadoutManager,
    IFileSystem fileSystem)
{
    public static async ValueTask<CollectionGroup.ReadOnly> CreateLocalCollectionAsync(
        IConnection connection,
        LoadoutId loadoutId,
        string name)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new LoadoutVerbRefusedException("Collection name cannot be empty.");

        var duplicate = FindCollectionsInLoadout(connection.Db, loadoutId)
            .FirstOrDefault(c => string.Equals(c.AsLoadoutItemGroup().AsLoadoutItem().Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (duplicate.IsValid())
            throw new LoadoutVerbRefusedException($"Collection '{trimmed}' already exists in loadout ({duplicate.Id}).");

        return await CollectionCreator.CreateNewCollectionGroup(connection, loadoutId, trimmed);
    }

    public static CollectionGroup.ReadOnly FindLocalCollection(IDb db, LoadoutId loadoutId, string nameOrId)
    {
        var collections = FindCollectionsInLoadout(db, loadoutId);

        var byName = collections
            .Where(c => string.Equals(c.AsLoadoutItemGroup().AsLoadoutItem().Name, nameOrId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        CollectionGroup.ReadOnly found = default;
        if (byName.Length == 1)
        {
            found = byName[0];
        }
        else if (byName.Length > 1)
        {
            var ids = string.Join(", ", byName.Select(c => c.Id.ToString()));
            throw new LoadoutVerbRefusedException($"{byName.Length} collections are called '{nameOrId}' ({ids}). Pass one of those ids instead of the name.");
        }
        else if (EntityId.TryParseFromHex(nameOrId, out var id))
        {
            var byId = collections.Where(c => c.Id == id).ToArray();
            if (byId.Length == 1) found = byId[0];
        }

        if (!found.IsValid())
            throw new LoadoutVerbRefusedException($"Collection '{nameOrId}' was not found in loadout.");

        if (found.IsReadOnly)
            throw new LoadoutVerbRefusedException($"Collection '{found.AsLoadoutItemGroup().AsLoadoutItem().Name}' is read-only and cannot be modified.");

        return found;
    }

    public static LibraryItem.ReadOnly ResolveLibraryItem(IDb db, string libraryItemId)
    {
        if (!EntityId.TryParseFromHex(libraryItemId, out var id))
            throw new LoadoutVerbRefusedException($"'{libraryItemId}' is not a valid library item id.");

        var item = LibraryItem.Load(db, id);
        if (!item.IsValid())
            throw new LoadoutVerbRefusedException($"Library item '{libraryItemId}' was not found.");

        return item;
    }

    public async Task<LoadoutItemGroup.ReadOnly> InstallOneAsync(
        LocalCollectionInstallEntry entry,
        Loadout.ReadOnly loadout,
        CollectionGroupId collectionId,
        bool unattended,
        CancellationToken token)
    {
        var hasLibraryId = !string.IsNullOrWhiteSpace(entry.LibraryItemId);
        var hasFile = !string.IsNullOrWhiteSpace(entry.File);
        if (hasLibraryId == hasFile)
            throw new LoadoutVerbRefusedException("Specify exactly one of LibraryItemId or File.");

        LibraryItem.ReadOnly libraryItem;
        if (hasLibraryId)
        {
            libraryItem = ResolveLibraryItem(connection.Db, entry.LibraryItemId!.Trim());
        }
        else
        {
            var path = fileSystem.FromUnsanitizedFullPath(entry.File!.Trim());
            var localFile = await libraryService.AddLocalFile(path, new LoadoutAcquisition(loadout.LoadoutId));
            libraryItem = localFile.AsLibraryFile().AsLibraryItem();
        }

        var nameOverride = string.IsNullOrWhiteSpace(entry.Name) ? null : entry.Name.Trim();
        var modName = nameOverride ?? libraryItem.Name;

        if (entry.FomodChoices is { Length: > 0 } choices)
        {
            if (!libraryItem.TryGetAsLibraryFile(out var libraryFile) || !libraryFile.TryGetAsLibraryArchive(out var libraryArchive))
                throw new LoadoutVerbRefusedException($"Library item '{libraryItem.Name}' is not an archive and cannot run a FOMOD installer.");

            var fomodInstaller = loadout.InstallationInstance.GetGame().LibraryItemInstallers.OfType<FomodXmlInstaller>().FirstOrDefault()
                ?? throw new LoadoutVerbRefusedException($"Game '{loadout.Installation.Name}' has no FOMOD installer.");

            var existingIds = CollectionGroup.Load(connection.Db, collectionId)
                .AsLoadoutItemGroup()
                .Children
                .Select(c => c.Id)
                .ToHashSet();

            await loadoutManager.InstallItemWrapper(loadout.LoadoutId, async tx =>
            {
                var loadoutItemGroup = new LoadoutItemGroup.New(tx, out var id)
                {
                    IsGroup = true,
                    LoadoutItem = new LoadoutItem.New(tx, id)
                    {
                        Name = modName,
                        LoadoutId = loadout.LoadoutId,
                        ParentId = LoadoutItemGroupId.From(collectionId.Value),
                    },
                };

                _ = new LibraryLinkedLoadoutItem.New(tx, id)
                {
                    LibraryItemId = libraryFile.AsLibraryItem(),
                    LoadoutItemGroup = loadoutItemGroup,
                };

                LibraryDestinations.Add(tx, libraryFile.Id, new LoadoutAcquisition(loadout.LoadoutId).Destination(connection.Db));

                var installResult = await fomodInstaller.ExecuteWithSavedChoicesAsync(
                    libraryArchive,
                    loadoutItemGroup,
                    tx,
                    loadout,
                    choices,
                    modName,
                    allowPrompt: !unattended,
                    token);

                if (installResult.IsNotSupported(out var reason))
                    throw new LoadoutVerbRefusedException($"FOMOD installer declined '{modName}': {reason}");

                return LoadoutItemGroupId.From(id.Value);
            });

            // LoadoutManager.InstallItemWrapper returns an un-remapped temp ID today, so resolve the committed group directly.
            return CollectionGroup.Load(connection.Db, collectionId)
                .AsLoadoutItemGroup()
                .Children
                .OfTypeLoadoutItemGroup()
                .Single(g => !existingIds.Contains(g.Id));
        }

        var result = await loadoutManager.InstallItem(
            libraryItem,
            loadout.LoadoutId,
            parent: LoadoutItemGroupId.From(collectionId.Value),
            unattended: unattended);

        var installed = result.LoadoutItemGroup
            ?? throw new InvalidOperationException($"Installing '{libraryItem.Name}' did not create a loadout group.");

        if (nameOverride is not null && !string.Equals(installed.AsLoadoutItem().Name, nameOverride, StringComparison.Ordinal))
        {
            using var tx = connection.BeginTransaction();
            tx.Add(installed.Id, LoadoutItem.Name, nameOverride);
            var committed = await tx.Commit();
            installed = LoadoutItemGroup.Load(committed.Db, installed.Id);
        }

        return installed;
    }

    public async Task<IReadOnlyList<LocalCollectionInstallOutcome>> InstallBatchAsync(
        IReadOnlyList<LocalCollectionInstallEntry> entries,
        Loadout.ReadOnly loadout,
        CollectionGroupId collectionId,
        bool unattended,
        bool continueOnError,
        Func<int, int, LocalCollectionInstallOutcome, Task>? onProgress,
        CancellationToken token)
    {
        var outcomes = new List<LocalCollectionInstallOutcome>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            var target = entry.LibraryItemId ?? entry.File ?? "<missing>";
            LocalCollectionInstallOutcome outcome;
            try
            {
                var currentLoadout = Loadout.Load(connection.Db, loadout.LoadoutId);
                var installed = await InstallOneAsync(entry, currentLoadout, collectionId, unattended, token);
                outcome = new LocalCollectionInstallOutcome(
                    target,
                    installed.Id.ToString(),
                    installed.AsLoadoutItem().Name,
                    installed.Children.Count,
                    Error: null);
            }
            catch (Exception ex) when (continueOnError && ex is not OperationCanceledException)
            {
                outcome = new LocalCollectionInstallOutcome(target, GroupId: null, GroupName: entry.Name, FileCount: 0, Error: ex.Message);
            }

            outcomes.Add(outcome);
            if (onProgress is not null)
                await onProgress(i + 1, entries.Count, outcome);
        }

        return outcomes;
    }

    private static CollectionGroup.ReadOnly[] FindCollectionsInLoadout(IDb db, LoadoutId loadoutId)
    {
        var list = new List<CollectionGroup.ReadOnly>();
        foreach (var group in LoadoutItem.FindByLoadout(db, loadoutId).OfTypeLoadoutItemGroup())
        {
            if (group.TryGetAsCollectionGroup(out var collection))
                list.Add(collection);
        }

        return [..list];
    }
}
