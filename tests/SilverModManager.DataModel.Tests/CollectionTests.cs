using FluentAssertions;
using SilverModManager.Abstractions.Collections;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.DataModel.Tools;
using SilverModManager.Sdk.Games;
using SilverModManager.Collections;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Tests;

public class CollectionTests(ITestOutputHelper helper) : ANexusCollectionTest<CollectionTests>(helper)
{
    private const string SourceName = "Aesthetic Valley | Witchcore";
    private const string CloneName = "[Copy Of] Aesthetic Valley | Witchcore";

    [Fact]
    public async Task CanMakeNexusModsCollectionsEditable()
    {
        var loadout = await CreateLoadout();
        await AddNexusCollection(loadout, SourceName, collectionId: 1, revisionId: 11, childCount: 3, withBundledChild: true);
        await AddNexusCollection(loadout, "Other Collection", collectionId: 2, revisionId: 22, childCount: 2);

        var conn = Connection;
        var coll = FindCollection(SourceName);
        var other = FindCollection("Other Collection");
        var sourceChildren = ChildIds(coll.Id);
        sourceChildren.Should().HaveCount(4);

        var newId = await CollectionCreator.MakeEditableLocalCollection(LoadoutManager, conn, coll.AsCollectionGroup(), CloneName);
        var newColl = CollectionGroup.Load(conn.Db, newId);

        newColl.AsLoadoutItemGroup().AsLoadoutItem().Name.Should().Be(CloneName);
        newColl.IsReadOnly.Should().BeFalse();

        NexusCollectionLoadoutGroup.Collection.Contains(newColl).Should().BeFalse();
        NexusCollectionLoadoutGroup.Collection.Contains(coll).Should().BeTrue();

        NexusCollectionLoadoutGroup.Revision.Contains(newColl).Should().BeFalse();
        NexusCollectionLoadoutGroup.Revision.Contains(coll).Should().BeTrue();

        NexusCollectionLoadoutGroup.LibraryFile.Contains(newColl).Should().BeFalse();
        NexusCollectionLoadoutGroup.LibraryFile.Contains(coll).Should().BeTrue();

        conn.Query<EntityId>($"SELECT Id FROM mdb_NexusCollectionItemLoadoutGroup(Db => {conn}) WHERE Parent = {newColl.Id}")
            .Should()
            .HaveCount(0);

        conn.Query<EntityId>($"SELECT Id FROM mdb_LoadoutItemGroup(Db => {conn}) WHERE Parent = {newColl.Id}")
            .Should()
            .HaveCountGreaterThan(0);

        // The clone keeps every child, but none of them points at the Nexus collection any more.
        var cloneChildren = ChildIds(newColl.Id);
        cloneChildren.Should().HaveCount(sourceChildren.Count);
        foreach (var child in cloneChildren.Select(Item))
        {
            NexusCollectionItemLoadoutGroup.Download.Contains(child).Should().BeFalse();
            NexusCollectionItemLoadoutGroup.IsRequired.Contains(child).Should().BeFalse();
            NexusCollectionReplicatedLoadoutGroup.Replicated.Contains(child).Should().BeFalse();
            NexusCollectionBundledLoadoutGroup.BundleDownload.Contains(child).Should().BeFalse();
            NexusCollectionBundledLoadoutGroup.CollectionLibraryFile.Contains(child).Should().BeFalse();
        }

        // The bundled files were copied into a manually created archive that the clone links to.
        var bundledClone = LoadoutItem.Load(conn.Db, cloneChildren.Single(id => LoadoutItem.Load(conn.Db, id).Name.EndsWith("bundled")));
        LibraryLinkedLoadoutItem.LibraryItemId.Contains(bundledClone).Should().BeTrue();
        var linked = LibraryLinkedLoadoutItem.Load(conn.Db, bundledClone.Id);
        var archive = ManuallyCreatedArchive.Load(conn.Db, linked.LibraryItemId);
        archive.IsValid().Should().BeTrue();
        archive.Source.Should().Be(ManuallyCreatedArchive.CreationSource.CollectionBundled);

        // c.txt repeats a.txt's content and is deduplicated.
        var entries = archive.AsLibraryArchive().Children.ToArray();
        entries.Should().HaveCount(2);
        archive.AsLibraryArchive().AsLibraryFile().Size.Should().Be(entries.Aggregate(Size.Zero, (sum, e) => sum + e.AsLibraryFile().Size));
        archive.AsLibraryArchive().AsLibraryFile().Size.Should().Be(Size.FromLong("bundled content a".Length + "bundled content bb".Length));

        // The source and the unrelated collection are untouched. Reload them: a ReadOnly keeps the db it was loaded from.
        coll = FindCollection(SourceName);
        other = FindCollection("Other Collection");
        NexusCollectionLoadoutGroup.Collection.Contains(coll).Should().BeTrue();
        NexusCollectionLoadoutGroup.Revision.Contains(coll).Should().BeTrue();
        NexusCollectionLoadoutGroup.LibraryFile.Contains(coll).Should().BeTrue();
        ChildIds(coll.Id).Should().BeEquivalentTo(sourceChildren);
        foreach (var child in sourceChildren.Select(Item))
        {
            NexusCollectionItemLoadoutGroup.Download.Contains(child).Should().BeTrue();
            NexusCollectionItemLoadoutGroup.IsRequired.Contains(child).Should().BeTrue();
        }
        sourceChildren.Select(Item).Count(c => NexusCollectionReplicatedLoadoutGroup.Replicated.Contains(c)).Should().Be(1);
        sourceChildren.Select(Item).Count(c => NexusCollectionBundledLoadoutGroup.BundleDownload.Contains(c)).Should().Be(1);
        sourceChildren.Select(Item).Count(c => NexusCollectionBundledLoadoutGroup.CollectionLibraryFile.Contains(c)).Should().Be(1);

        var otherChildren = ChildIds(other.Id).Select(Item).ToList();
        otherChildren.Should().HaveCount(2);
        otherChildren.Should().OnlyContain(c => NexusCollectionItemLoadoutGroup.Download.Contains(c));
        NexusCollectionLoadoutGroup.Collection.Contains(other).Should().BeTrue();
        NexusCollectionLoadoutGroup.Revision.Contains(other).Should().BeTrue();
        NexusCollectionLoadoutGroup.LibraryFile.Contains(other).Should().BeTrue();
    }

    [Fact]
    public async Task ACloneGivesEachChildOnePriorityRowAboveTheGroupsItWasCopiedFromInTheSourceOrder()
    {
        var loadout = await CreateLoadout();
        await AddNexusCollection(loadout, SourceName, collectionId: 1, revisionId: 11, childCount: 3);

        // Ranked in an order unlike their creation order, so the clone has to carry the ranking over.
        var sourceByName = ChildIds(FindCollection(SourceName).Id).ToDictionary(id => Item(id).Name);
        foreach (var index in new[] { 2, 0, 1 })
            await AddPriority(loadout, LoadoutItemGroupId.From(sourceByName[$"{SourceName} mod {index}"]));

        var newId = await CollectionCreator.MakeEditableLocalCollection(LoadoutManager, Connection, FindCollection(SourceName).AsCollectionGroup(), CloneName);

        var cloneByName = ChildIds(CollectionGroup.Load(Connection.Db, newId).Id).ToDictionary(id => Item(id).Name);
        var rows = LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).ToList();
        var cloneIds = cloneByName.Values.Select(LoadoutItemGroupId.From).ToHashSet();
        ulong PriorityOf(string name) => rows.Single(row => row.TargetId == LoadoutItemGroupId.From(cloneByName[name])).Priority.Value;

        cloneIds.Should().HaveCount(3);
        foreach (var id in cloneIds) rows.Count(row => row.TargetId == id).Should().Be(1);

        PriorityOf($"{SourceName} mod 2").Should().BeLessThan(PriorityOf($"{SourceName} mod 0"));
        PriorityOf($"{SourceName} mod 0").Should().BeLessThan(PriorityOf($"{SourceName} mod 1"));

        var lowestClone = rows.Where(row => cloneIds.Contains(row.TargetId)).Min(row => row.Priority.Value);
        rows.Where(row => !cloneIds.Contains(row.TargetId)).Should().NotBeEmpty()
            .And.OnlyContain(row => row.Priority.Value < lowestClone);
    }

    [Fact]
    public async Task ACloneLandsBelowAnExistingOutputGroupAndKeepsItsOrder()
    {
        var loadout = await CreateLoadout();
        await AddNexusCollection(loadout, SourceName, collectionId: 1, revisionId: 11, childCount: 3);
        var sourceByName = ChildIds(FindCollection(SourceName).Id).ToDictionary(id => Item(id).Name);
        foreach (var index in new[] { 1, 2, 0 })
            await AddPriority(loadout, LoadoutItemGroupId.From(sourceByName[$"{SourceName} mod {index}"]));

        var folder = TemporaryFileManager.CreateFolder().Path;
        File.WriteAllText((folder / "tool.txt").GetFullPath(), "what the tool wrote");
        var output = (await ServiceProvider.GetRequiredService<ToolOutputCapture>()
            .CaptureFolder(loadout, folder, new GamePath(LocationId.Game, "Data"), new ToolOutputGroup("Tool output", new GeneratedOutputId("some-output")), [])).Group;

        var newId = await CollectionCreator.MakeEditableLocalCollection(LoadoutManager, Connection, FindCollection(SourceName).AsCollectionGroup(), CloneName);

        var cloneByName = ChildIds(CollectionGroup.Load(Connection.Db, newId).Id).ToDictionary(id => Item(id).Name);
        var rows = LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).ToList();
        ulong PriorityOf(LoadoutItemGroupId group) => rows.Single(row => row.TargetId == group).Priority.Value;
        ulong CloneOf(int index) => PriorityOf(LoadoutItemGroupId.From(cloneByName[$"{SourceName} mod {index}"]));

        CloneOf(0).Should().BeLessThan(PriorityOf(output));
        CloneOf(1).Should().BeLessThan(CloneOf(2));
        CloneOf(2).Should().BeLessThan(CloneOf(0));
        CloneOf(1).Should().BeGreaterThan(PriorityOf(LoadoutItemGroupId.From(sourceByName[$"{SourceName} mod 0"])), "a clone still ranks above the groups it was copied from");
        PriorityOf(output).Should().BeGreaterThan(CloneOf(0));
    }

    private NexusCollectionLoadoutGroup.ReadOnly FindCollection(string name)
    {
        var db = Connection.Db;
        return Connection.Query<EntityId>($"SELECT Id FROM mdb_NexusCollectionLoadoutGroup(Db => {db})")
            .Select(id => NexusCollectionLoadoutGroup.Load(db, id))
            .Single(c => c.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().Name == name);
    }

    private LoadoutItem.ReadOnly Item(EntityId id) => LoadoutItem.Load(Connection.Db, id);

    private List<EntityId> ChildIds(EntityId parent)
    {
        var db = Connection.Db;
        return Connection.Query<EntityId>($"SELECT Id FROM mdb_LoadoutItemGroup(Db => {db}) WHERE Parent = {parent}").ToList();
    }
}
