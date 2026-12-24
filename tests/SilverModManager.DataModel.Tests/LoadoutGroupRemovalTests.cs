using FluentAssertions;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.DataModel.CommandLine.Verbs;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tests;

public class LoadoutGroupRemovalTests(ITestOutputHelper helper) : ANexusCollectionTest<LoadoutGroupRemovalTests>(helper)
{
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

    [Fact]
    public async Task RemoveGroup_DeletesRegularModGroup()
    {
        var (loadout, mods) = await Seed();
        var mod = await AddMod(loadout, "Disposable Mod", mods);

        var removed = await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, Loadout.Load(Connection.Db, loadout), "Disposable Mod");

        removed.Name.Should().Be("Disposable Mod");
        removed.Id.Should().Be(mod.Value.ToString());
        LoadoutItemGroup.Load(Connection.Db, mod).IsValid().Should().BeFalse();
    }

    [Fact]
    public async Task RemoveGroup_RefusesSystemAndCollectionGroups()
    {
        var (loadoutId, mods) = await Seed();
        var loadout = Loadout.Load(Connection.Db, loadoutId);

        var overrides = LoadoutItem.FindByLoadout(Connection.Db, loadoutId).OfTypeLoadoutItemGroup().OfTypeLoadoutOverridesGroup().First();
        var overridesAct = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, loadout, overrides.Id.ToString());
        await overridesAct.Should().ThrowAsync<LoadoutVerbRefusedException>();
        LoadoutItemGroup.Load(Connection.Db, overrides.Id).IsValid().Should().BeTrue();

        var gameFiles = LoadoutItem.FindByLoadout(Connection.Db, loadoutId).OfTypeLoadoutItemGroup().OfTypeLoadoutGameFilesGroup().FirstOrDefault();
        if (gameFiles.IsValid())
        {
            var gameAct = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, loadout, gameFiles.Id.ToString());
            await gameAct.Should().ThrowAsync<LoadoutVerbRefusedException>();
            LoadoutItemGroup.Load(Connection.Db, gameFiles.Id).IsValid().Should().BeTrue();
        }

        var collectionAct = async () => await LoadoutGroupRemoval.RemoveAsync(LoadoutManager, loadout, mods.ToString());
        await collectionAct.Should().ThrowAsync<LoadoutVerbRefusedException>();
        CollectionGroup.Load(Connection.Db, mods).IsValid().Should().BeTrue();
    }
}
