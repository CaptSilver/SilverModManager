using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.Attributes;
using SilverModManager.MnemonicDB.Abstractions.Query;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using RocksDbBackend = SilverModManager.MnemonicDB.Storage.RocksDbBackend.Backend;
using RocksDbIteratorWrapper = SilverModManager.MnemonicDB.Storage.RocksDbBackend.RocksDbIteratorWrapper;
using RocksDbSnapshot = SilverModManager.MnemonicDB.Storage.RocksDbBackend.Snapshot;
using Xunit;

namespace SilverModManager.MnemonicDB.Tests;

public sealed class RocksDbSnapshotDisposalTests
{
    private static readonly Int64Attribute Counter = new("SnapshotTest", "Counter");

    private static ServiceProvider BuildProvider() => new ServiceCollection()
        .AddLogging()
        .AddMnemonicDBStorage()
        .AddRocksDbBackend()
        .AddDatomStoreSettings(DatomStoreSettings.InMemory)
        .AddSingleton<IConnection, Connection>()
        .AddSingleton<IAttribute>(Counter)
        .BuildServiceProvider();

    private static long LiveNativeSnapshotCount(RocksDbBackend backend)
    {
        using var lease = backend.BeginUse();
        var value = backend.Db?.GetProperty("rocksdb.num-snapshots");
        return long.Parse(value ?? "0");
    }

    private static void ForceFullCollection()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunCommitsAndViews(IConnection connection, int commitCount)
    {
        TxId? firstTx = null;
        for (var i = 0; i < commitCount; i++)
        {
            using var tx = connection.BeginTransaction();
            var id = tx.TempId();
            tx.Add(id, Counter, i);
            var result = await tx.Commit();
            firstTx ??= result.Db.BasisTxId;
            _ = connection.AsOf(firstTx.Value);
            _ = connection.History();
        }
    }

    [Fact]
    public async Task DroppedSnapshotsFromCommits_AreReleasedAfterGarbageCollection()
    {
        await using var provider = BuildProvider();
        var connection = provider.GetRequiredService<IConnection>();
        var backend = (RocksDbBackend)provider.GetRequiredService<IStoreBackend>();

        const int commitCount = 25;
        await RunCommitsAndViews(connection, commitCount);

        ForceFullCollection();

        // Only the store's live CurrentSnapshot should still be held in RocksDB.
        LiveNativeSnapshotCount(backend).Should().BeLessThanOrEqualTo(2,
            "old commit, AsOf, and History snapshots must release their native RocksDB snapshots once unreachable");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (RocksDbIteratorWrapper Iterator, WeakReference<RocksDbSnapshot> SnapshotRef)
        OpenIteratorAndDropSnapshot(RocksDbBackend backend)
    {
        var snapshot = (RocksDbSnapshot)backend.GetSnapshot();
        var iterator = snapshot.GetRefDatomEnumerator(totalOrdered: false);
        return (iterator, new WeakReference<RocksDbSnapshot>(snapshot));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<RocksDbSnapshot> UseIteratorKeepingSnapshotAlive(RocksDbBackend backend)
    {
        var (iterator, weakSnapshot) = OpenIteratorAndDropSnapshot(backend);

        ForceFullCollection();

        weakSnapshot.TryGetTarget(out _).Should().BeTrue(
            "a live RocksDbIteratorWrapper must keep its owning Snapshot reachable so its native snapshot is not released mid-scan");
        LiveNativeSnapshotCount(backend).Should().Be(1);

        // Verify the iterator still operates safely on the live snapshot.
        iterator.MoveNext(SliceDescriptor.AllEntities(PartitionId.Attribute));
        iterator.Dispose();
        return weakSnapshot;
    }

    [Fact]
    public void SnapshotRemainsAliveWhileIteratorIsOpen_AndReleasesAfterIteratorIsDisposed()
    {
        using var backend = new RocksDbBackend();
        backend.Init(DatomStoreSettings.InMemory);

        var weakSnapshot = UseIteratorKeepingSnapshotAlive(backend);

        ForceFullCollection();

        weakSnapshot.TryGetTarget(out _).Should().BeFalse();
        LiveNativeSnapshotCount(backend).Should().Be(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AcquireAndDropSnapshot(RocksDbBackend backend)
    {
        _ = backend.GetSnapshot();
    }

    [Fact]
    public void ReleasingSnapshotAfterBackendDispose_DoesNotThrowOrCrash()
    {
        var backend = new RocksDbBackend();
        backend.Init(DatomStoreSettings.InMemory);

        ISnapshot explicitSnapshot = backend.GetSnapshot();
        AcquireAndDropSnapshot(backend);

        backend.Dispose();

        // Finalizing an uncollected snapshot after DB close must skip native release safely.
        ForceFullCollection();

        // Explicit Dispose after DB close must also be safe if Snapshot implements IDisposable.
        if (explicitSnapshot is IDisposable disposable)
        {
            var act = () => disposable.Dispose();
            act.Should().NotThrow();
        }
    }
}
