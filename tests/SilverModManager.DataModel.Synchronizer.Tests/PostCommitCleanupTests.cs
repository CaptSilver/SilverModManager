using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexusMods.Paths;
using SilverModManager.Abstractions.GC;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.GeneratedCaches;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel.Synchronizer.Tests;

/// <summary>
/// Post-commit steps (empty-folder cleanup and garbage collection) run after the Apply or Reset
/// transaction has already committed. A failure in them must not turn a committed sync into a failed
/// one or skip clearing stale generated caches.
/// </summary>
public class PostCommitCleanupTests(ITestOutputHelper helper) : AStubbedGameTest<PostCommitCleanupTests>(helper)
{
    private static readonly GamePath GameRoot = new(LocationId.Game, "");
    private static readonly RelativePath StaleCacheRelativePath = "generated_cache/stale.bin";

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        services = base.AddServices(services);
        services.AddSingleton<FaultingGarbageCollectorRunner>();
        services.AddSingleton<IGarbageCollectorRunner>(sp => sp.GetRequiredService<FaultingGarbageCollectorRunner>());
        services.AddSingleton<CleanFaultingDeploymentBackend>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDeploymentBackend, CleanFaultingDeploymentBackend>(sp => sp.GetRequiredService<CleanFaultingDeploymentBackend>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGeneratedCache, TestGeneratedCache>());
        return services;
    }

    private FaultingGarbageCollectorRunner GcRunner => ServiceProvider.GetRequiredService<FaultingGarbageCollectorRunner>();
    private CleanFaultingDeploymentBackend CleanBackend => ServiceProvider.GetRequiredService<CleanFaultingDeploymentBackend>();
    private AbsolutePath GameFolder => GameInstallation.Locations[LocationId.Game].Path;
    private AbsolutePath StaleCacheFile => GameFolder / StaleCacheRelativePath;
    private GameInstallMetadataId MetadataId => GameRegistry.ForceGetMetadata(GameInstallation).GameInstallMetadataId;

    private async Task RouteGameRootToCleanFaultingBackend()
    {
        using var tx = Connection.BeginTransaction();
        ServiceProvider.GetRequiredService<IDeploymentPlanStore>()
            .Write(tx, Connection.Db, MetadataId, GameRoot, CleanFaultingDeploymentBackend.BackendId, chosen: true);
        await tx.Commit();
    }

    private async Task WriteStaleCacheFile()
    {
        StaleCacheFile.Parent.CreateDirectory();
        await StaleCacheFile.WriteAllTextAsync("stale-cache-content");
    }

    [Fact]
    public async Task ApplySucceedsAndClearsStaleCacheWhenGarbageCollectorThrows()
    {
        var loadout = await CreateLoadout();
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [(RelativePath)"mods/example.txt"], loadout.LoadoutId, "Example Mod");
            await tx.Commit();
        }

        await WriteStaleCacheFile();
        GcRunner.ThrowOnRunAsync = true;

        var synced = await Synchronizer.Synchronize(Refresh(loadout), cancellationToken: TestContext.Current.CancellationToken);

        GcRunner.RunAsyncCalls.Should().BeGreaterThan(0);
        var metadata = GameInstallMetadata.Load(Connection.Db, MetadataId);
        GameInstallMetadata.LastSyncedLoadout.TryGetValue(metadata, out var lastSynced).Should().BeTrue();
        lastSynced.Should().Be(synced.Id);
        (GameFolder / "mods/example.txt").FileExists.Should().BeTrue();
        StaleCacheFile.FileExists.Should().BeFalse("stale generated caches must still be cleared when GC fails");
    }

    [Fact]
    public async Task ApplySucceedsAndClearsStaleCacheWhenCleanDirectoriesThrows()
    {
        var loadout = await CreateLoadout();
        await RouteGameRootToCleanFaultingBackend();
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [(RelativePath)"subdir/mod.txt"], loadout.LoadoutId, "Removable Mod");
            await tx.Commit();
        }

        loadout = await Synchronizer.Synchronize(Refresh(loadout), cancellationToken: TestContext.Current.CancellationToken);
        (GameFolder / "subdir/mod.txt").FileExists.Should().BeTrue();

        var modGroup = LoadoutItem.FindByLoadout(Connection.Db, loadout).Single(item => item.Name == "Removable Mod");
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(modGroup.Id, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        await WriteStaleCacheFile();
        CleanBackend.ThrowOnCleanDirectories = true;

        var synced = await Synchronizer.Synchronize(Refresh(loadout), cancellationToken: TestContext.Current.CancellationToken);

        CleanBackend.CleanDirectoriesCalls.Should().BeGreaterThan(0);
        var metadata = GameInstallMetadata.Load(Connection.Db, MetadataId);
        GameInstallMetadata.LastSyncedLoadout.TryGetValue(metadata, out var lastSynced).Should().BeTrue();
        lastSynced.Should().Be(synced.Id);
        (GameFolder / "subdir/mod.txt").FileExists.Should().BeFalse();
        StaleCacheFile.FileExists.Should().BeFalse("stale generated caches must still be cleared when empty-folder cleanup fails");
    }

    [Fact]
    public async Task ResetSucceedsWhenCleanDirectoriesThrows()
    {
        var loadout = await CreateLoadout();
        await RouteGameRootToCleanFaultingBackend();
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [(RelativePath)"subdir/mod.txt"], loadout.LoadoutId, "Reset Mod");
            await tx.Commit();
        }

        await Synchronizer.Synchronize(Refresh(loadout), cancellationToken: TestContext.Current.CancellationToken);
        (GameFolder / "subdir/mod.txt").FileExists.Should().BeTrue();

        CleanBackend.ThrowOnCleanDirectories = true;

        await Synchronizer.ResetToOriginalGameState(GameInstallation, [..GameInstallation.LocatorResult.LocatorIds], cancellationToken: TestContext.Current.CancellationToken);

        CleanBackend.CleanDirectoriesCalls.Should().BeGreaterThan(0);
        var metadata = GameInstallMetadata.Load(Connection.Db, MetadataId);
        metadata.Contains(GameInstallMetadata.LastSyncedLoadout).Should().BeFalse();
        (GameFolder / "subdir/mod.txt").FileExists.Should().BeFalse();
    }

    private sealed class FaultingGarbageCollectorRunner : IGarbageCollectorRunner
    {
        public bool ThrowOnRunAsync { get; set; }
        public int RunAsyncCalls { get; private set; }

        public void Run() { }

        public Task RunAsync()
        {
            RunAsyncCalls++;
            if (ThrowOnRunAsync) throw new IOException("Simulated GC failure");
            return Task.CompletedTask;
        }

        public Task RunWithMode(GarbageCollectorRunMode gcRunMode) => RunAsync();
    }

    private sealed class CleanFaultingDeploymentBackend(CopyDeploymentBackend inner) : IDeploymentBackend
    {
        public static readonly DeploymentBackendId BackendId = new("test-clean-faulting");

        public bool ThrowOnCleanDirectories { get; set; }
        public int CleanDirectoriesCalls { get; private set; }

        public DeploymentBackendId Id => BackendId;
        public bool UsesLooseStaging => false;
        public DeploymentPreflight Preflight(GameInstallation installation, GamePath root) => DeploymentPreflight.Accept("copies files");
        public IReadOnlyList<AbsolutePath> RequiredFilesystems(GameInstallation installation, GamePath root) => [];
        public Task Backup(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.Backup(context, nodes);
        public void Ingest(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.Ingest(context, nodes);
        public Task AdaptLoadout(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.AdaptLoadout(context, nodes);
        public IReadOnlyCollection<GamePath> Delete(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.Delete(context, nodes);
        public Task Extract(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.Extract(context, nodes);
        public Task WriteIntrinsics(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.WriteIntrinsics(context, nodes);
        public void AddReifiedDeletes(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes) => inner.AddReifiedDeletes(context, nodes);

        public void CleanDirectories(DeploymentContext context, IReadOnlyCollection<GamePath> directoriesWithDeletions, Entities<DiskStateEntry.ReadOnly> newDiskState)
        {
            CleanDirectoriesCalls++;
            if (ThrowOnCleanDirectories) throw new IOException("Simulated empty-directory cleanup failure");
            inner.CleanDirectories(context, directoriesWithDeletions, newDiskState);
        }
    }

    private sealed class TestGeneratedCache : IGeneratedCache
    {
        public string Name => "TestCache";

        public bool AppliesTo(GameInstallation installation, IReadOnlyCollection<GamePath> changed) => true;

        public bool IsOwnedPath(GamePath path) =>
            path.LocationId == LocationId.Game && path.Path.InFolder((RelativePath)"generated_cache");

        public IReadOnlyList<AbsolutePath> OwnedFolders(GameInstallation installation) =>
            [installation.Locations[LocationId.Game].Path / "generated_cache"];

        public IReadOnlyList<AbsolutePath> StaleItems(GameInstallation installation, IReadOnlyCollection<GamePath> changed)
        {
            var file = installation.Locations[LocationId.Game].Path / StaleCacheRelativePath;
            return file.FileExists ? [file] : [];
        }
    }
}
