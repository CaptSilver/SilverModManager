using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.DataModel.CommandLine.Verbs;
using SilverModManager.DataModel.Undo;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tests;

public class LoadoutGroupRemovalTests(ITestOutputHelper helper) : ANexusCollectionTest<LoadoutGroupRemovalTests>(helper)
{
    private UndoService UndoService => ServiceProvider.GetRequiredService<UndoService>();
    private ICollectionOwnership Ownership => ServiceProvider.GetRequiredService<ICollectionOwnership>();

    private async Task<(LoadoutId Loadout, CollectionGroupId Mods)> Seed()
    {
        var loadout = await CreateLoadout();
        return (loadout, DefaultCollection.Of(Connection.Db, loadout)!.Value);
    }

    private async Task<LoadoutItemGroupId> AddMod(LoadoutId loadout, string name, CollectionGroupId parent)
    {
        using var tx = Connection.BeginTransaction();
        var group = AddEmptyGroup(tx, loadout, name, LoadoutItemGroupId.From(parent.Value));
        var result = await tx.Commit();
        return LoadoutItemGroupId.From(result[group].Value);
    }

    private async Task<CollectionGroupId> AddCollection(LoadoutId loadout, string name, bool isReadOnly)
    {
        using var tx = Connection.BeginTransaction();
        _ = new CollectionGroup.New(tx, out var id)
        {
            IsReadOnly = isReadOnly,
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, id) { Name = name, LoadoutId = loadout },
            },
        };
        var result = await tx.Commit();
        return CollectionGroupId.From(result[id].Value);
    }

    [Fact]
    public async Task RemoveGroup_DeletesRegularModGroup()
    {
        var (loadout, mods) = await Seed();
        var mod = await AddMod(loadout, "Disposable Mod", mods);

        var removed = await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, Loadout.Load(Connection.Db, loadout), "Disposable Mod");

        removed.Name.Should().Be("Disposable Mod");
        removed.Id.Should().Be(mod.Value.ToString());
        LoadoutItemGroup.Load(Connection.Db, mod).IsValid().Should().BeFalse();
    }

    [Fact]
    public async Task RemoveGroup_WritesRestorePointBeforeDeleting()
    {
        var (loadout, mods) = await Seed();
        var mod = await AddMod(loadout, "Restorable Mod", mods);
        var revisionsBefore = UndoService.RevisionsFor(loadout).Count;

        await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, Loadout.Load(Connection.Db, loadout), "Restorable Mod");

        LoadoutItemGroup.Load(Connection.Db, mod).IsValid().Should().BeFalse();
        var revisionsAfter = UndoService.RevisionsFor(loadout);
        revisionsAfter.Count.Should().Be(revisionsBefore + 1);

        var restorePoint = revisionsAfter.OrderBy(r => r.Revision.TxEntity).Last().Revision;
        await UndoService.RevertTo(restorePoint);
        LoadoutItemGroup.Load(Connection.Db, mod).IsValid().Should().BeTrue("the restore point was written before deletion");
    }

    [Fact]
    public async Task RemoveGroup_RefusesSystemAndCollectionGroups()
    {
        var (loadoutId, mods) = await Seed();
        var loadout = Loadout.Load(Connection.Db, loadoutId);

        var overrides = LoadoutItem.FindByLoadout(Connection.Db, loadoutId).OfTypeLoadoutItemGroup().OfTypeLoadoutOverridesGroup().First();
        var overridesAct = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, loadout, overrides.Id.ToString());
        await overridesAct.Should().ThrowAsync<LoadoutVerbRefusedException>();
        LoadoutItemGroup.Load(Connection.Db, overrides.Id).IsValid().Should().BeTrue();

        var gameFiles = LoadoutItem.FindByLoadout(Connection.Db, loadoutId).OfTypeLoadoutItemGroup().OfTypeLoadoutGameFilesGroup().FirstOrDefault();
        if (gameFiles.IsValid())
        {
            var gameAct = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, loadout, gameFiles.Id.ToString());
            await gameAct.Should().ThrowAsync<LoadoutVerbRefusedException>();
            LoadoutItemGroup.Load(Connection.Db, gameFiles.Id).IsValid().Should().BeTrue();
        }

        var collectionAct = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, loadout, mods.ToString());
        await collectionAct.Should().ThrowAsync<LoadoutVerbRefusedException>();
        CollectionGroup.Load(Connection.Db, mods).IsValid().Should().BeTrue();
    }

    [Fact]
    public async Task RemoveGroup_RefusesGameInstalledGroup()
    {
        var (loadoutId, _) = await Seed();
        LoadoutItemGroupId gameInstalledId;
        using (var tx = Connection.BeginTransaction())
        {
            var group = ALoadoutSynchronizer.CreateGameInstalledGroup(tx, Loadout.Load(Connection.Db, loadoutId));
            var committed = await tx.Commit();
            gameInstalledId = LoadoutItemGroupId.From(committed[group].Value);
        }

        var act = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, Loadout.Load(Connection.Db, loadoutId), gameInstalledId.Value.ToString());

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
        LoadoutItemGroup.Load(Connection.Db, gameInstalledId).IsValid().Should().BeTrue();
    }

    [Fact]
    public async Task RemoveGroup_RefusesGameInstalledItemChild()
    {
        var (loadoutId, _) = await Seed();
        LoadoutItemGroupId childId;
        using (var tx = Connection.BeginTransaction())
        {
            var parent = ALoadoutSynchronizer.CreateGameInstalledGroup(tx, Loadout.Load(Connection.Db, loadoutId));
            _ = new GameInstalledItem.New(tx, out var itemId)
            {
                Source = "SkyrimCreation",
                SourceId = "cc_item_1",
                Confidence = "GameRecord",
                CanBeClaimed = false,
                DepotShipped = false,
                LoadoutItemGroup = new LoadoutItemGroup.New(tx, itemId)
                {
                    IsGroup = true,
                    LoadoutItem = new LoadoutItem.New(tx, itemId)
                    {
                        Name = "Creation DLC",
                        LoadoutId = loadoutId,
                        ParentId = LoadoutItemGroupId.From(parent.Value),
                    },
                },
            };
            var committed = await tx.Commit();
            childId = LoadoutItemGroupId.From(committed[itemId].Value);
        }

        var act = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, Loadout.Load(Connection.Db, loadoutId), "Creation DLC");

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
        LoadoutItemGroup.Load(Connection.Db, childId).IsValid().Should().BeTrue();
    }

    [Fact]
    public async Task RemoveGroup_RefusesRequiredNexusCollectionMod()
    {
        var (loadoutId, mods) = await Seed();
        var requiredMod = await AddMod(loadoutId, "Required Mod", mods);
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(requiredMod.Value, NexusCollectionItemLoadoutGroup.IsRequired, true);
            await tx.Commit();
        }

        var act = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, Loadout.Load(Connection.Db, loadoutId), "Required Mod");

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
        LoadoutItemGroup.Load(Connection.Db, requiredMod).IsValid().Should().BeTrue();
    }

    [Fact]
    public async Task RemoveGroup_RefusesModInsideReadOnlyCollection()
    {
        var (loadoutId, _) = await Seed();
        var readOnlyCollection = await AddCollection(loadoutId, "ReadOnly Collection", isReadOnly: true);
        var child = await AddMod(loadoutId, "ReadOnly Child", readOnlyCollection);

        var act = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Ownership, Loadout.Load(Connection.Db, loadoutId), "ReadOnly Child");

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
        LoadoutItemGroup.Load(Connection.Db, child).IsValid().Should().BeTrue();
    }

    [Fact]
    public async Task RemoveGroup_RefusesModInsideOwnershipLockedCollection()
    {
        var (loadoutId, _) = await Seed();
        var modlist = await AddCollection(loadoutId, "Wabbajack Modlist", isReadOnly: false);
        var child = await AddMod(loadoutId, "Modlist Mod", modlist);
        var ownership = new CollectionOwnership([new NamedLock("Wabbajack Modlist")]);

        var act = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, ownership, Loadout.Load(Connection.Db, loadoutId), "Modlist Mod");

        (await act.Should().ThrowAsync<LoadoutVerbRefusedException>())
            .Which.Message.Should().Contain("Wabbajack Modlist");
        LoadoutItemGroup.Load(Connection.Db, child).IsValid().Should().BeTrue();
    }

    private sealed class NamedLock(string collectionName) : ICollectionLock
    {
        public string? WhyLocked(CollectionGroup.ReadOnly collection) =>
            collection.AsLoadoutItemGroup().AsLoadoutItem().Name == collectionName
                ? $"{collectionName} is managed by Wabbajack"
                : null;
    }
}
