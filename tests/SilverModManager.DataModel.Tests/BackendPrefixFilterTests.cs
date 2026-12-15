using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.MnemonicDB;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using RocksDbBackend = SilverModManager.MnemonicDB.Storage.RocksDbBackend.Backend;

namespace SilverModManager.DataModel.Tests;

/// <summary>
/// RocksDB builds its bloom filters through the native prefix extractor at flush and compaction, and
/// consults them on every seek. Reading everything back after a reopen is the only test that goes
/// through the real callback, so a wrong or clobbered prefix shows up as a missing row.
/// </summary>
public sealed class BackendPrefixFilterTests : IDisposable
{
    private const int ParentCount = 20;
    private const int ChildrenPerParent = 100;

    private readonly string _folder = TestScratch.Combine("prefix-filter-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static ServiceProvider BuildProvider(AbsolutePath path) => new ServiceCollection()
        .AddLogging()
        .AddMnemonicDB()
        .AddSingleton<IStoreBackend>(_ => new RocksDbBackend())
        .AddDatomStoreSettings(new DatomStoreSettings { Path = path })
        .AddSortOrderItemModel()
        .BuildServiceProvider();

    [Fact]
    public async Task RowsReadBackThroughEveryIndexAfterFlushCompactionAndReopen()
    {
        Directory.CreateDirectory(_folder);
        var path = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_folder, "db.rocksdb"));
        path.CreateDirectory();

        EntityId[] parents;
        EntityId[] children;
        TxId commitTx;
        await using (var provider = BuildProvider(path))
        {
            var connection = provider.GetRequiredService<IConnection>();
            using var tx = connection.BeginTransaction();
            var parentTemps = Enumerable.Range(0, ParentCount).Select(_ => tx.TempId()).ToArray();
            var childTemps = new EntityId[ParentCount * ChildrenPerParent];
            for (var i = 0; i < childTemps.Length; i++)
            {
                childTemps[i] = tx.TempId();
                tx.Add(childTemps[i], SortOrderItem.ParentSortOrder, SortOrderId.From(parentTemps[i % ParentCount]));
                tx.Add(childTemps[i], SortOrderItem.SortIndex, i);
            }
            for (var i = 0; i < parentTemps.Length; i++)
                tx.Add(parentTemps[i], SortOrderItem.SortIndex, -1 - i);

            var result = await tx.Commit();
            parents = parentTemps.Select(id => result[id]).ToArray();
            children = childTemps.Select(id => result[id]).ToArray();
            commitTx = result.NewTx;

            await connection.FlushAndCompact();
        }

        await using var reopened = BuildProvider(path);
        var db = reopened.GetRequiredService<IConnection>().Db;

        // VAET: references to each parent.
        for (var p = 0; p < ParentCount; p++)
        {
            var expected = Enumerable.Range(0, children.Length).Where(i => i % ParentCount == p).Select(i => children[i]).Order();
            db.GetBackRefs(SortOrderItem.ParentSortOrder, parents[p]).Select(id => id).Order().Should().Equal(expected);
            db.ReferencesTo(parents[p]).Count.Should().Be(ChildrenPerParent);
        }

        // EAVT: every attribute of a child.
        foreach (var i in new[] { 0, 1, 777, children.Length - 1 })
        {
            var entity = db.Datoms(children[i]);
            entity.Count.Should().Be(2);
            entity.Select(d => d.A.Value).Should().HaveCount(2);
        }

        // AEVT: all values of one attribute.
        db.Datoms(SortOrderItem.SortIndex).Count.Should().Be(children.Length + parents.Length);

        // AVET: lookup by an indexed value.
        db.Datoms(SortOrderItem.ParentSortOrder, SortOrderId.From(parents[3])).Count.Should().Be(ChildrenPerParent);

        // TxLog: everything the commit wrote.
        db.Datoms(commitTx).Count.Should().BeGreaterThan(children.Length * 2);
    }
}
