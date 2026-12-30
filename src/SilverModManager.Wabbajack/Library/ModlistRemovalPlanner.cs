using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Extensions;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Library;
using SilverModManager.Wabbajack.Models;

namespace SilverModManager.Wabbajack.Library;

/// <summary>An archive the removal leaves in the library, and why.</summary>
public sealed record KeptArchive(string Name, string Reason);

/// <summary>What removing a modlist takes with it, worked out before anything is deleted.</summary>
/// <param name="Groups">The list's installs, one per loadout it was installed into.</param>
/// <param name="LoadoutNames">The loadouts those installs are in.</param>
/// <param name="UnfinishedUpdates">The loadouts whose install was updated away from this list and not yet finished: the file is that install's way back, and deleting it would delete the install along with it.</param>
/// <param name="OwnedArchives">Library files only this list uses: fetched for it, named by no other list and installed nowhere.</param>
public sealed record ModlistRemovalPlan(
    LibraryFileId Modlist,
    string Name,
    IReadOnlyList<CollectionGroupId> Groups,
    IReadOnlyList<string> LoadoutNames,
    IReadOnlyList<string> UnfinishedUpdates,
    IReadOnlyList<LibraryItemId> OwnedArchives,
    Size OwnedSize,
    IReadOnlyList<KeptArchive> Kept);

/// <summary>
/// Works out what removing a modlist from the library takes with it, and does the library's half of the removal: the
/// archives only that list uses, its archive rows and its file. Deleting the list's installs is the caller's, because
/// that needs the UI's workspace (see <c>WabbajackModlistRemover</c>); an update's finish has no installs to delete.
/// An archive stays when another list names it, or when the user installed it into a loadout.
/// </summary>
public sealed class ModlistRemovalPlanner(IServiceProvider provider)
{
    private readonly IConnection _connection = provider.GetRequiredService<IConnection>();

    /// <param name="modlist">The list to remove.</param>
    /// <param name="exceptGroup">An install whose own update is the reason for asking, so it is not counted as an unfinished update of this list.</param>
    public ModlistRemovalPlan Plan(LibraryFileId modlist, CollectionGroupId? exceptGroup = null)
    {
        var db = _connection.Db;
        var name = WabbajackModlistLibraryFile.Load(db, modlist.Value).Name;

        var groups = new List<CollectionGroupId>();
        var loadouts = new List<string>();
        foreach (var group in WabbajackModlistLoadoutGroup.FindByModlist(db, modlist.Value))
        {
            var item = group.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem();
            groups.Add(CollectionGroupId.From(group.Id));
            loadouts.Add(item.Loadout.Name);
        }

        // Deleting the file deletes every entity that points at it through a single-valued attribute, and a group's
        // PreviousModlist is one, so an install still holding this file as its way back would go with it.
        var updating = new List<string>();
        foreach (var group in WabbajackModlistLoadoutGroup.FindByPreviousModlist(db, modlist.Value))
        {
            if (exceptGroup is { } except && CollectionGroupId.From(group.Id) == except) continue;
            updating.Add(group.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().Loadout.Name);
        }

        var (owned, ownedSize, kept) = ClassifyArchives(db, modlist);
        return new ModlistRemovalPlan(modlist, name, groups, loadouts, updating, owned, ownedSize, kept);
    }

    private static (List<LibraryItemId> Owned, Size OwnedSize, List<KeptArchive> Kept) ClassifyArchives(IDb db, LibraryFileId modlist)
    {
        var owned = new List<LibraryItemId>();
        var ownedSize = Size.Zero;
        var kept = new List<KeptArchive>();
        foreach (var row in WabbajackModlistArchive.FindByModlist(db, modlist.Value))
        {
            foreach (var fetched in row.FetchedFiles)
            {
                var file = LibraryFile.Load(db, fetched.Id);
                if (!file.IsValid()) continue;
                // A member of one of the user's archives is not ours to delete, whatever linked it.
                if (LibraryArchiveLocator.IsArchiveMember(db, file.Id)) continue;

                var otherList = OtherListNaming(db, row, modlist);
                if (otherList is not null)
                    kept.Add(new KeptArchive(row.Name, $"used by {otherList}"));
                else if (IsLinkedOutsideTheList(db, fetched.Id, modlist))
                    kept.Add(new KeptArchive(row.Name, "installed in a loadout"));
                else
                {
                    owned.Add(LibraryItemId.From(file.Id));
                    ownedSize += file.Size;
                }
            }
        }
        return (owned, ownedSize, kept);
    }

    /// <summary>
    /// Whether some link to <paramref name="file"/> belongs to something other than this list's own install: a user mod,
    /// a Nexus collection or another list. The list's own mod groups link the archives they were built from, and those
    /// links go with the list, so they do not keep an archive.
    /// </summary>
    private static bool IsLinkedOutsideTheList(IDb db, EntityId file, LibraryFileId modlist)
    {
        foreach (var link in LibraryLinkedLoadoutItem.FindByLibraryItem(db, file))
        {
            if (CollectionOwnership.TryNearestCollection(db, link.AsLoadoutItem(), out var collection)
                && collection.TryGetAsWabbajackModlistLoadoutGroup(out var list)
                && list.ModlistId.Value == modlist.Value) continue;
            return true;
        }
        return false;
    }

    private static string? OtherListNaming(IDb db, WabbajackModlistArchive.ReadOnly row, LibraryFileId modlist)
    {
        foreach (var other in WabbajackModlistArchive.FindByIdentity(db, row.Identity))
        {
            if (other.ModlistId.Value == modlist.Value) continue;
            return WabbajackModlistLibraryFile.Load(db, other.ModlistId.Value) is { } list && list.IsValid() ? list.Name : "another modlist";
        }
        return null;
    }

    /// <summary>
    /// Passes the row's fetched file to the rows of other lists that name the same archive, so the file does not turn
    /// into a top-level Mods entry while one of them still needs it.
    /// </summary>
    private void HandOver(ITransaction tx, WabbajackModlistArchive.ReadOnly row)
    {
        foreach (var other in WabbajackModlistArchive.FindByIdentity(_connection.Db, row.Identity))
        {
            if (other.ModlistId.Value == row.ModlistId.Value || other.FetchedFiles.Any()) continue;
            foreach (var fetched in row.FetchedFiles) tx.Add(other.Id, WabbajackModlistArchive.FetchedFiles, fetched.Id);
        }
    }

    /// <summary>
    /// Refuses a removal of a list that an install in some loadout is still updating away from: the install's restore
    /// point and the file it reverts to would go with it.
    /// </summary>
    /// <exception cref="ModlistRemovalRefusedException">An update away from the list is not finished.</exception>
    public static void EnsureNoUnfinishedUpdates(ModlistRemovalPlan plan)
    {
        if (plan.UnfinishedUpdates.Count == 0) return;
        throw new ModlistRemovalRefusedException(
            $"{plan.Name} is the version {string.Join(", ", plan.UnfinishedUpdates)} was updated from, and that update is not finished. Finish or undo the update before removing the list.");
    }

    /// <summary>
    /// Removes the chosen archives, then the list's archive rows and the list's file. The list's installs are not
    /// touched; a caller that wants them gone deletes them first.
    /// </summary>
    /// <exception cref="ModlistRemovalRefusedException">An update away from the list is not finished.</exception>
    public async Task RemoveFromLibrary(ModlistRemovalPlan plan, bool deleteArchives)
    {
        EnsureNoUnfinishedUpdates(plan);
        var library = provider.GetRequiredService<ILibraryService>();
        var db = _connection.Db;
        if (deleteArchives && plan.OwnedArchives.Count > 0)
        {
            // Re-evaluate ownership against the current db so archives claimed by another list or a loadout while
            // a confirmation dialog was open are kept; intersecting with the plan avoids deleting unconfirmed items.
            var (stillOwned, _, _) = ClassifyArchives(db, plan.Modlist);
            var stillOwnedSet = stillOwned.ToHashSet();
            var archives = plan.OwnedArchives
                .Where(stillOwnedSet.Contains)
                .Distinct()
                .Select(id => LibraryItem.Load(db, id.Value))
                .Where(item => item.IsValid())
                .ToArray();
            if (archives.Length > 0) await library.RemoveLibraryItems(archives);
        }

        using (var tx = _connection.BeginTransaction())
        {
            foreach (var row in WabbajackModlistArchive.FindByModlist(_connection.Db, plan.Modlist.Value))
            {
                HandOver(tx, row);
                tx.Delete(row.Id, recursive: false);
            }
            await tx.Commit();
        }

        var list = LibraryItem.Load(_connection.Db, plan.Modlist.Value);
        if (list.IsValid()) await library.RemoveLibraryItems([list]);
    }
}

/// <summary>A removal the app refuses because it would take an install's way back with it.</summary>
public sealed class ModlistRemovalRefusedException(string message) : UserFacingException(message)
{
    public override string Title => "The modlist was not removed";
}
