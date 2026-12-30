using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Deployment.Fuse.Backend;
using SilverModManager.Deployment.Fuse.Kernel;
using SilverModManager.Deployment.Fuse.Mount;
using SilverModManager.Deployment.Vfs;
using SilverModManager.Sdk.Games;

namespace SilverModManager.Deployment.Fuse.Tests.Backend;

[Collection(MountingTests.Name)]
public sealed class FuseIsMountedTests : IDisposable
{
    private readonly AbsolutePath _directory = FileSystem.Shared
        .GetKnownPath(KnownPath.TempDirectory)
        .Combine($"fuse-is-mounted-{Guid.NewGuid():N}");

    private readonly List<string> _mountPoints = [];

    public void Dispose()
    {
        foreach (var mountPoint in _mountPoints) ForceUnmount(mountPoint);
        if (_directory.DirectoryExists()) _directory.DeleteDirectory(recursive: true);
    }

    private static void ForceUnmount(string mountPoint)
    {
        try
        {
            using var process = Process.Start("fusermount3", ["-uz", "--", mountPoint]);
            process?.WaitForExit(5000);
        }
        catch (Exception)
        {
            // Already unmounted or fusermount3 unavailable.
        }
    }

    private static FuseDeploymentBackend CreateBackend() => new(
        copy: null!,
        store: null!,
        games: null!,
        kernel: null!,
        scanner: null!,
        sessions: null!,
        settings: null!,
        probe: null!,
        plans: null!,
        connection: null!,
        unmounter: null!,
        promoters: null!,
        services: null!,
        logger: NullLogger<FuseDeploymentBackend>.Instance);

    private static GameInstallation Installation(AbsolutePath gameFolder)
    {
        var game = Substitute.For<IGameData>();
        game.DisplayName.Returns("Test Game");
        var result = new GameLocatorResult
        {
            Game = game,
            Path = gameFolder,
            Store = GameStore.Steam,
            StoreIdentifier = "42",
            LocatorIds = ImmutableArray<LocatorId>.Empty,
            Locator = Substitute.For<IGameLocator>(),
            Platform = OSPlatform.Windows,
        };
        return new GameInstallation(
            result,
            GameLocations.Create(ImmutableDictionary<LocationId, AbsolutePath>.Empty.Add(LocationId.Game, gameFolder)));
    }

    private async Task<IFuseMount> MountAt(AbsolutePath mountPoint, AbsolutePath? realTarget = null)
    {
        var backing = _directory.Combine("backing");
        backing.CreateDirectory();
        var staging = new StagingDirectory(_directory.Combine("staging"), GameInstallMetadataId.From(0xABC));
        var tree = VfsTree.Build(backing, new BackingScanner().Scan(backing), [], staging, VfsCachePolicy.Default);
        var kernel = new LibFuseLowLevelKernel(NullLogger<LibFuseLowLevelKernel>.Instance, new FusermountUnmounter(new CliFusermountRunner()));
        _mountPoints.Add((realTarget ?? mountPoint).ToString());
        return await kernel.Mount(tree, FuseMountOptions.Default(mountPoint), TestContext.Current.CancellationToken);
    }

    private static async Task UnmountBounded(IFuseMount mount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await mount.Unmount(timeout.Token);
    }

    [Fact]
    public void IsMountedReturnsFalseWhenFolderDoesNotExist()
    {
        var gameFolder = _directory.Combine("game");
        gameFolder.CreateDirectory();
        var backend = CreateBackend();

        backend.IsMounted(Installation(gameFolder), new GamePath(LocationId.Game, "Missing/Data")).Should().BeFalse();
    }

    [Fact, Trait("RequiresFuse", "True")]
    public async Task IsMountedDetectsASymlinkedMountPoint()
    {
        RequiresFuse.SkipUnlessAvailable();
        var gameFolder = _directory.Combine("game");
        var realData = _directory.Combine("real-data");
        gameFolder.CreateDirectory();
        realData.CreateDirectory();
        var link = gameFolder.Combine("Data");
        Directory.CreateSymbolicLink(link.ToString(), realData.ToString());

        var installation = Installation(gameFolder);
        var root = new GamePath(LocationId.Game, "Data");
        var backend = CreateBackend();

        backend.IsMounted(installation, root).Should().BeFalse();

        var mount = await MountAt(link, realData);
        try
        {
            backend.IsMounted(installation, root).Should().BeTrue("libfuse mounts on the symlink target realpath");
        }
        finally
        {
            await UnmountBounded(mount);
        }

        backend.IsMounted(installation, root).Should().BeFalse();
    }

    [Fact, Trait("RequiresFuse", "True")]
    public async Task IsMountedDetectsAMountUnderAMultiSegmentCaseMismatchedParent()
    {
        RequiresFuse.SkipUnlessAvailable();
        var gameFolder = _directory.Combine("game");
        var actualMountPoint = gameFolder.Combine("sub/data");
        actualMountPoint.CreateDirectory();

        var installation = Installation(gameFolder);
        var root = new GamePath(LocationId.Game, "Sub/Data");
        var backend = CreateBackend();

        backend.IsMounted(installation, root).Should().BeFalse();

        var mount = await MountAt(actualMountPoint);
        try
        {
            backend.IsMounted(installation, root).Should().BeTrue("multi-segment case-mismatched parents must resolve via RealDirectory before checking mountinfo");
        }
        finally
        {
            await UnmountBounded(mount);
        }

        backend.IsMounted(installation, root).Should().BeFalse();
    }
}
