using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.DataModel.SchemaVersions;
using SilverModManager.MnemonicDB;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using RocksDbBackend = SilverModManager.MnemonicDB.Storage.RocksDbBackend.Backend;

namespace SilverModManager.DataModel.Tests;

/// <summary>
/// A checkpoint is the consistent copy of a database that is still open and being written to. It is what the backup
/// verb takes, so it has to hold only whole transactions and has to reopen through the same comparator the live
/// database uses.
/// </summary>
public sealed class BackendCheckpointTests : IDisposable
{
    private readonly string _folder = MakeFolder("checkpoint-");

    private static string MakeFolder(string prefix)
    {
        var path = TestScratch.Combine(prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private AbsolutePath DbPath(string name)
    {
        var path = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_folder, name));
        path.CreateDirectory();
        return path;
    }

    private static ServiceProvider BuildProvider(AbsolutePath path) => new ServiceCollection()
        .AddLogging()
        .AddMnemonicDB()
        .AddSingleton<IStoreBackend>(_ => new RocksDbBackend())
        .AddDatomStoreSettings(new DatomStoreSettings { Path = path })
        .AddMigrationLogItemModel()
        .BuildServiceProvider();

    // Each commit adds one row with three datoms; a copy that split a transaction would show a row missing one.
    private static async Task Commit(IConnection connection, ushort id)
    {
        using var tx = connection.BeginTransaction();
        _ = new MigrationLogItem.New(tx)
        {
            MigrationId = MigrationId.From(id),
            RunAt = DateTimeOffset.UnixEpoch.AddSeconds(id),
            WasRun = true,
        };
        await tx.Commit();
    }

    [Fact]
    public async Task ACheckpointTakenWhileTransactionsCommitHoldsOnlyWholeTransactionsInOrder()
    {
        var live = DbPath("live.rocksdb");
        var checkpoint = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_folder, "copy.rocksdb"));
        ushort committed = 0;

        await using (var provider = BuildProvider(live))
        {
            var connection = provider.GetRequiredService<IConnection>();
            var backend = (RocksDbBackend)provider.GetRequiredService<IStoreBackend>();
            for (ushort i = 1; i <= 20; i++) await Commit(connection, i);

            using var stop = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            var writer = Task.Run(async () =>
            {
                for (ushort i = 21; !stop.IsCancellationRequested && i < 2000; i++)
                {
                    await Commit(connection, i);
                    committed = i;
                    if (i == 25) started.TrySetResult();
                }
            });

            await started.Task;
            backend.Checkpoint(checkpoint);
            await stop.CancelAsync();
            await writer;
        }

        await using var reopened = BuildProvider(checkpoint);
        var db = reopened.GetRequiredService<IConnection>().Db;
        var ids = MigrationLogItem.All(db).Select(row => (int)row.MigrationId.Value).Order().ToArray();

        ids.Should().NotBeEmpty();
        ids.Should().Equal(Enumerable.Range(1, ids.Length), "the copy is the log up to one transaction, with no gaps");
        ids.Length.Should().BeGreaterThanOrEqualTo(25, "everything committed before the checkpoint began is in it");
        ids.Length.Should().BeLessThanOrEqualTo(committed);
        MigrationLogItem.All(db).Should().OnlyContain(row => row.WasRun, "each row carries every datom of its transaction");
    }

    [Fact]
    public void AnInMemoryDatabaseCannotBeCheckpointed()
    {
        using var backend = new RocksDbBackend();
        backend.Init(DatomStoreSettings.InMemory);

        var checkpoint = () => backend.Checkpoint(FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_folder, "never")));

        checkpoint.Should().Throw<InvalidOperationException>().WithMessage("*in memory*");
        Directory.Exists(Path.Combine(_folder, "never")).Should().BeFalse();
    }

    [Fact]
    public async Task VerifyCheckpoint_AcceptsACopyAndRefusesAFolderThatIsNotOne()
    {
        var live = DbPath("live.rocksdb");
        var checkpoint = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_folder, "copy.rocksdb"));
        await using (var provider = BuildProvider(live))
        {
            await Commit(provider.GetRequiredService<IConnection>(), 1);
            ((RocksDbBackend)provider.GetRequiredService<IStoreBackend>()).Checkpoint(checkpoint);
        }

        RocksDbBackend.VerifyCheckpoint(checkpoint);

        var empty = DbPath("empty.rocksdb");
        var verifyEmpty = () => RocksDbBackend.VerifyCheckpoint(empty);
        verifyEmpty.Should().Throw<Exception>("a folder with no database in it is not a backup");
        Directory.GetFileSystemEntries(empty.ToString()).Should().BeEmpty("verifying must not create a database where there was none");
    }
}
