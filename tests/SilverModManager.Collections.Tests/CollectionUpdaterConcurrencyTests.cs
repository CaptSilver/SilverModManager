using FluentAssertions;
using NexusMods.Paths;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Collections.Json;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.TestFramework;
using SilverModManager.Games.TestFramework.Helpers;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;

using ModSource = SilverModManager.Abstractions.Collections.Json.ModSource;

namespace SilverModManager.Collections.Tests;

/// <summary>
/// Read-only repair dry runs must not block behind another collection's exclusive operation, while still refusing to
/// inspect a collection currently being updated; exclusive locks are scoped per loadout rather than process-wide.
/// </summary>
public class CollectionUpdaterConcurrencyTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<CollectionUpdaterConcurrencyTests>(helper)
{
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConcurrencyTimeout = TimeSpan.FromSeconds(5);

    private async Task<NexusCollectionLoadoutGroup.ReadOnly> InstallNamedCollection(LoadoutId loadoutId, string slug, int modSeed)
    {
        var offline = new OfflineCollections(ServiceProvider, Connection, LibraryService, TemporaryFileManager);
        var folder = TemporaryFileManager.CreateFolder();
        var (path, md5) = await offline.CreateMod(folder.Path, modSeed, ModShape.Plain);
        await offline.AddDirectDownload(path, md5);
        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = slug, DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = $"{slug} mod {modSeed}",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource
                    {
                        Type = ModSourceType.Direct,
                        Md5 = md5,
                        Url = new Uri($"https://files.test/{slug}-{modSeed}.zip"),
                        LogicalFilename = path.FileName,
                        FileSize = Size.From((ulong)path.FileInfo.Size),
                    },
                },
            ],
        };
        var (file, revision, items) = await offline.Create(manifest, slug: slug);
        var job = InstallCollectionJob.Create(ServiceProvider, loadoutId, file, revision, items);
        async Task<NexusCollectionLoadoutGroup.ReadOnly> Run() => await job;
        return await Run().WaitAsync(InstallTimeout);
    }

    [Fact]
    public async Task RepairDryRun_OnCollectionB_CompletesImmediatelyWhileCollectionAHoldsExclusiveGate()
    {
        var loadout = await CreateLoadout();
        var groupA = await InstallNamedCollection(loadout.LoadoutId, "CollectionA", 0);
        var groupB = await InstallNamedCollection(loadout.LoadoutId, "CollectionB", 1);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = CollectionUpdater.RunExclusive(
            ServiceProvider,
            groupA,
            message => new InvalidOperationException(message),
            async () =>
            {
                entered.SetResult();
                await release.Task;
            },
            CancellationToken.None);

        await entered.Task.WaitAsync(ConcurrencyTimeout);

        try
        {
            var result = await CollectionUpdater.Repair(ServiceProvider, groupB, dryRun: true)
                .AsTask()
                .WaitAsync(ConcurrencyTimeout);

            result.DryRun.Should().BeTrue();
            result.ChangedAnything.Should().BeFalse();
        }
        finally
        {
            release.SetResult();
            await holder;
        }
    }

    [Fact]
    public async Task RepairDryRun_OnSameCollectionWhileUpdating_RefusesImmediately()
    {
        var loadout = await CreateLoadout();
        var groupA = await InstallNamedCollection(loadout.LoadoutId, "CollectionA", 0);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = CollectionUpdater.RunExclusive(
            ServiceProvider,
            groupA,
            message => new InvalidOperationException(message),
            async () =>
            {
                entered.SetResult();
                await release.Task;
            },
            CancellationToken.None);

        await entered.Task.WaitAsync(ConcurrencyTimeout);

        try
        {
            var act = async () => await CollectionUpdater.Repair(ServiceProvider, groupA, dryRun: true)
                .AsTask()
                .WaitAsync(ConcurrencyTimeout);

            (await act.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Contain("updated");
        }
        finally
        {
            release.SetResult();
            await holder;
        }
    }

    [Fact]
    public async Task RunExclusive_OnDifferentLoadout_DoesNotBlockBehindFirstLoadout()
    {
        var loadoutA = await CreateLoadout();
        var loadoutB = await CreateLoadout();
        var groupA = await InstallNamedCollection(loadoutA.LoadoutId, "CollectionA", 0);
        var groupB = await InstallNamedCollection(loadoutB.LoadoutId, "CollectionB", 1);

        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holderA = CollectionUpdater.RunExclusive(
            ServiceProvider,
            groupA,
            message => new InvalidOperationException(message),
            async () =>
            {
                enteredA.SetResult();
                await releaseA.Task;
            },
            CancellationToken.None);

        await enteredA.Task.WaitAsync(ConcurrencyTimeout);

        try
        {
            var ranB = false;
            await CollectionUpdater.RunExclusive(
                ServiceProvider,
                groupB,
                message => new InvalidOperationException(message),
                () =>
                {
                    ranB = true;
                    return Task.CompletedTask;
                },
                CancellationToken.None).WaitAsync(ConcurrencyTimeout);

            ranB.Should().BeTrue();
        }
        finally
        {
            releaseA.SetResult();
            await holderA;
        }
    }

    [Fact]
    public async Task RepairDryRun_DoesNotEmitUpdatingState()
    {
        var loadout = await CreateLoadout();
        var group = await InstallNamedCollection(loadout.LoadoutId, "CollectionA", 0);

        var observed = new List<bool>();
        using var sub = CollectionUpdater.ObserveIsUpdating(group.Collection, loadout.LoadoutId).Subscribe(observed.Add);

        await CollectionUpdater.Repair(ServiceProvider, group, dryRun: true);

        observed.Should().NotContain(true);
    }
}
