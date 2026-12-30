using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.Attributes;
using SilverModManager.MnemonicDB.Abstractions.BuiltInEntities;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.Query;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using Xunit;

namespace SilverModManager.MnemonicDB.Tests;

public sealed class MnemonicDbMigrationTests : IDisposable
{
    private readonly string _folder = MakeFolder();

    private static string MakeFolder()
    {
        var path = TestScratch.Combine("mdb-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private AbsolutePath DbPath(string name)
    {
        var path = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_folder, name));
        path.CreateDirectory();
        return path;
    }

    private static ServiceProvider BuildProvider(AbsolutePath path, params IAttribute[] attributes)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddMnemonicDBStorage()
            .AddRocksDbBackend()
            .AddDatomStoreSettings(new DatomStoreSettings { Path = path })
            .AddSingleton<IConnection, Connection>();

        foreach (var attribute in attributes)
            services.AddSingleton(attribute);

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Bootstrap_WhenAttributeValueTypeChanges_ThrowsNamingAttributeAndTypes()
    {
        var dbPath = DbPath("type-change");
        var originalAttr = new Int64Attribute("MigrationTest", "Counter");

        await using (var initial = BuildProvider(dbPath, originalAttr))
        {
            var conn = initial.GetRequiredService<IConnection>();
            using var tx = conn.BeginTransaction();
            var id = tx.TempId();
            tx.Add(id, originalAttr, 42L);
            await tx.Commit();
        }

        var changedAttr = new StringAttribute("MigrationTest", "Counter");
        await using var reopened = BuildProvider(dbPath, changedAttr);

        var open = () => reopened.GetRequiredService<IConnection>();
        var thrown = open.Should().Throw<Exception>().Which;
        var message = thrown.ToString();

        message.Should().Contain(changedAttr.Id.ToString());
        message.Should().Contain(ValueTag.Int64.ToString());
        message.Should().Contain(ValueTag.Utf8.ToString());
    }

    [Fact]
    public async Task SimpleMigration_WhenLaterAttributeFailsTypeValidation_LeavesEarlierAttributeIndexUnchanged()
    {
        var dbPath = DbPath("atomic-validation");
        var attrA = new StringAttribute("MigrationTest", "AttrA") { IsIndexed = false };
        var attrB = new Int64Attribute("MigrationTest", "AttrB") { IsIndexed = false };

        await using (var initial = BuildProvider(dbPath, attrA, attrB))
        {
            var conn = initial.GetRequiredService<IConnection>();
            using var tx = conn.BeginTransaction();
            var id = tx.TempId();
            tx.Add(id, attrA, "hello");
            tx.Add(id, attrB, 7L);
            await tx.Commit();
        }

        // AttrA sorts before AttrB. Reopening with AttrA indexed and AttrB changed to String
        // must fail before committing AttrA's index flag or AVET rows.
        var attrAIndexed = new StringAttribute("MigrationTest", "AttrA") { IsIndexed = true };
        var attrBWrongType = new StringAttribute("MigrationTest", "AttrB") { IsIndexed = false };

        await using (var broken = BuildProvider(dbPath, attrAIndexed, attrBWrongType))
        {
            var open = () => broken.GetRequiredService<IConnection>();
            open.Should().Throw<Exception>();
        }

        await using (var verified = BuildProvider(dbPath, attrA, attrB))
        {
            var conn = verified.GetRequiredService<IConnection>();
            var aidA = conn.AttributeCache.GetAttributeId(attrA.Id);

            conn.AttributeCache.IsIndexed(aidA).Should().BeFalse(
                "a failed migration on a later attribute must not persist an earlier attribute's index flag");

            var indexedDatoms = conn.Db.Get(EntityId.From(aidA.Value))
                .Where(d => d.A == conn.AttributeCache.GetAttributeId(AttributeDefinition.Indexed.Id))
                .ToArray();
            indexedDatoms.Should().ContainSingle();
            AttributeDefinition.Indexed.ReadValue(indexedDatoms[0].ValueSpan, indexedDatoms[0].Prefix.ValueTag, conn.AttributeResolver)
                .Should().Be(IndexedFlags.None);

            var avetCurrentRows = conn.Db.Datoms(SliceDescriptor.Create(IndexType.AVETCurrent))
                .Where(d => d.A == aidA)
                .ToArray();
            avetCurrentRows.Should().BeEmpty("no AVETCurrent rows should have been committed when migration failed");

            var avetHistoryRows = conn.Db.Datoms(SliceDescriptor.Create(IndexType.AVETHistory))
                .Where(d => d.A == aidA)
                .ToArray();
            avetHistoryRows.Should().BeEmpty("no AVETHistory rows should have been committed when migration failed");
        }
    }

    [Fact]
    public async Task AddIndex_AsOfAvetLookupAfterIndexing_ReturnsEachDatomOnce()
    {
        var dbPath = DbPath("add-index-asof");
        var unindexedTag = new StringAttribute("MigrationTest", "Tag") { IsIndexed = false };

        EntityId e1;
        EntityId e2;
        TxId txInitial;
        TxId txAfterUpdate;

        await using (var initial = BuildProvider(dbPath, unindexedTag))
        {
            var conn = initial.GetRequiredService<IConnection>();

            using (var tx = conn.BeginTransaction())
            {
                var tmp1 = tx.TempId();
                var tmp2 = tx.TempId();
                tx.Add(tmp1, unindexedTag, "alpha");
                tx.Add(tmp2, unindexedTag, "beta");
                var res = await tx.Commit();
                e1 = res[tmp1];
                e2 = res[tmp2];
                txInitial = res.Db.BasisTxId;
            }

            using (var tx = conn.BeginTransaction())
            {
                tx.Add(e2, unindexedTag, "gamma");
                var res = await tx.Commit();
                txAfterUpdate = res.Db.BasisTxId;
            }
        }

        var indexedTag = new StringAttribute("MigrationTest", "Tag") { IsIndexed = true };
        await using var reopened = BuildProvider(dbPath, indexedTag);
        var connection = reopened.GetRequiredService<IConnection>();

        // Commit one more transaction so AsOf(txAfterUpdate) and AsOf(txAfterIndex) exercise AsOfSnapshot
        // rather than taking the Connection.AsOf shortcut for BasisTxId == txId.
        var txAfterIndex = connection.Db.BasisTxId;
        using (var tx = connection.BeginTransaction())
        {
            var tmp3 = tx.TempId();
            tx.Add(tmp3, indexedTag, "delta");
            await tx.Commit();
        }

        var asOfUpdateAlpha = connection.AsOf(txAfterUpdate).Datoms(indexedTag, "alpha");
        asOfUpdateAlpha.Should().ContainSingle("a live datom must not be duplicated into AVETHistory by AddIndex");
        asOfUpdateAlpha[0].E.Should().Be(e1);

        var asOfIndexAlpha = connection.AsOf(txAfterIndex).Datoms(indexedTag, "alpha");
        asOfIndexAlpha.Should().ContainSingle();
        asOfIndexAlpha[0].E.Should().Be(e1);

        var asOfUpdateGamma = connection.AsOf(txAfterUpdate).Datoms(indexedTag, "gamma");
        asOfUpdateGamma.Should().ContainSingle();
        asOfUpdateGamma[0].E.Should().Be(e2);

        var asOfUpdateBeta = connection.AsOf(txAfterUpdate).Datoms(indexedTag, "beta");
        asOfUpdateBeta.Should().BeEmpty("beta was replaced before txAfterUpdate");

        var asOfInitialBeta = connection.AsOf(txInitial).Datoms(indexedTag, "beta");
        asOfInitialBeta.Should().ContainSingle("historical values retracted before indexing should still be queryable as-of");
        asOfInitialBeta[0].E.Should().Be(e2);

        connection.Db.Datoms(indexedTag, "delta").Should().ContainSingle(
            "commits after migration must continue flowing into Connection.Db and AVETCurrent");
    }

    [Fact]
    public async Task RemoveIndex_ClearsAvetCurrentAndHistoryAndUpdatesCache()
    {
        var dbPath = DbPath("remove-index");
        var indexedTag = new StringAttribute("MigrationTest", "RemovableTag") { IsIndexed = true };

        EntityId entity;
        await using (var initial = BuildProvider(dbPath, indexedTag))
        {
            var conn = initial.GetRequiredService<IConnection>();
            using (var tx = conn.BeginTransaction())
            {
                var tmp = tx.TempId();
                tx.Add(tmp, indexedTag, "v1");
                var res = await tx.Commit();
                entity = res[tmp];
            }

            using (var tx = conn.BeginTransaction())
            {
                tx.Add(entity, indexedTag, "v2");
                await tx.Commit();
            }
        }

        var unindexedTag = new StringAttribute("MigrationTest", "RemovableTag") { IsIndexed = false };
        await using var reopened = BuildProvider(dbPath, unindexedTag);
        var connection = reopened.GetRequiredService<IConnection>();
        var aid = connection.AttributeCache.GetAttributeId(unindexedTag.Id);

        connection.AttributeCache.IsIndexed(aid).Should().BeFalse();
        connection.Db.Datoms(SliceDescriptor.Create(IndexType.AVETCurrent))
            .Where(d => d.A == aid)
            .Should().BeEmpty();
        connection.Db.Datoms(SliceDescriptor.Create(IndexType.AVETHistory))
            .Where(d => d.A == aid)
            .Should().BeEmpty();
    }
}
