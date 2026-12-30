using FluentAssertions;
using NexusMods.Paths;
using SilverModManager.Deployment.Vfs.Testing;
using SilverModManager.Sdk.Games;

namespace SilverModManager.Deployment.Vfs.Tests;

public sealed class FakeFuseKernelTests : IDisposable
{
    private readonly AbsolutePath _directory = FileSystem.Shared
        .GetKnownPath(KnownPath.TempDirectory)
        .Combine($"fake-fuse-kernel-tests-{Guid.NewGuid():N}");

    private readonly AbsolutePath _backing;
    private readonly StagingDirectory _staging;

    public FakeFuseKernelTests()
    {
        _backing = _directory.Combine("game");
        _backing.CreateDirectory();
        _staging = new StagingDirectory(_directory.Combine("staging"), GameInstallMetadataId.From(0xABC));
    }

    public void Dispose() => _directory.DeleteDirectory(recursive: true);

    private VfsTree BuildTree() =>
        VfsTree.Build(_backing, new BackingScanner().Scan(_backing), [], _staging, VfsCachePolicy.Default);

    [Fact]
    public async Task CancellingMountTokenAfterMountReturnsLeavesMountActiveUntilUnmount()
    {
        var tree = BuildTree();
        var kernel = new FakeFuseKernel();
        using var cts = new CancellationTokenSource();

        var mount = await kernel.Mount(tree, FuseMountOptions.Default(_directory), cts.Token);

        cts.Cancel();

        mount.Completion.IsCompleted.Should().BeFalse("cancelling the startup token after Mount returns must not tear down the mount");
        tree.Invalidation.Should().BeSameAs(mount, "cancelling the startup token must not detach invalidation");

        await mount.Unmount(CancellationToken.None);
        mount.Completion.IsCompleted.Should().BeTrue();
        tree.Invalidation.Should().BeNull();
    }

    [Fact]
    public async Task MountThrowsOperationCanceledWhenTokenIsAlreadyCancelled()
    {
        var tree = BuildTree();
        var kernel = new FakeFuseKernel();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => kernel.Mount(tree, FuseMountOptions.Default(_directory), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        // A cancelled startup must leave the fake kernel unused so a fresh mount succeeds.
        var mount = await kernel.Mount(tree, FuseMountOptions.Default(_directory), CancellationToken.None);
        await mount.DisposeAsync();
    }
}
