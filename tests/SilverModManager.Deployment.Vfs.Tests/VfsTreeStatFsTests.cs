using FluentAssertions;
using NexusMods.Paths;
using SilverModManager.Sdk.Games;

namespace SilverModManager.Deployment.Vfs.Tests;

public class VfsTreeStatFsTests : IDisposable
{
    private readonly AbsolutePath _directory = FileSystem.Shared
        .GetKnownPath(KnownPath.TempDirectory)
        .Combine($"vfs-statfs-tests-{Guid.NewGuid():N}");

    private readonly AbsolutePath _backing;
    private readonly StagingDirectory _staging;

    public VfsTreeStatFsTests()
    {
        _backing = _directory.Combine("game");
        _backing.CreateDirectory();
        _staging = new StagingDirectory(_directory.Combine("staging"), GameInstallMetadataId.From(0xABC));
    }

    public void Dispose()
    {
        if (_directory.DirectoryExists()) _directory.DeleteDirectory(recursive: true);
    }

    [Fact]
    public void StatFs_WritableTree_ReportsUnderlyingBlocksAndFreeSpaceBeforeStagingRootExists()
    {
        _staging.Root.DirectoryExists().Should().BeFalse();
        using var tree = VfsTree.Build(_backing, [], [], _staging, VfsCachePolicy.Default);

        var result = tree.StatFs();

        result.Ok.Should().BeTrue();
        result.Value.BlockSize.Should().BeGreaterThan(0);
        result.Value.Blocks.Should().BeGreaterThan(0);
        result.Value.BlocksFree.Should().BeGreaterThan(0);
        result.Value.BlocksFree.Should().BeLessThanOrEqualTo(result.Value.Blocks);
        result.Value.Files.Should().BeGreaterThan(0);
    }

    [Fact]
    public void StatFs_WritableTree_ReportsUnderlyingBlocksAndFreeSpaceAfterStagingRootExists()
    {
        using var tree = VfsTree.Build(_backing, [], [], _staging, VfsCachePolicy.Default);
        var created = tree.Create(IVfsOperations.RootInode, "save.bin", 0x1A4, VfsOpenFlags.Write);
        created.Ok.Should().BeTrue();
        tree.Release(created.Value.File);
        _staging.Root.DirectoryExists().Should().BeTrue();

        var result = tree.StatFs();

        result.Ok.Should().BeTrue();
        result.Value.BlockSize.Should().BeGreaterThan(0);
        result.Value.Blocks.Should().BeGreaterThan(0);
        result.Value.BlocksFree.Should().BeGreaterThan(0);
        result.Value.BlocksFree.Should().BeLessThanOrEqualTo(result.Value.Blocks);
        result.Value.Files.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void StatFs_ReadOnlyTreeOverBackingDirectory_ReportsBlocksAndZeroFree()
    {
        var file = _backing.Combine("Data/vanilla.txt");
        file.Parent.CreateDirectory();
        File.WriteAllText(file.ToString(), "vanilla");
        using var tree = VfsTree.Build(_backing, new BackingScanner().Scan(_backing), [], VfsCachePolicy.Default);

        var result = tree.StatFs();

        result.Ok.Should().BeTrue();
        result.Value.BlockSize.Should().BeGreaterThan(0);
        result.Value.Blocks.Should().BeGreaterThan(0);
        result.Value.BlocksFree.Should().Be(0, "a read-only tree refuses writes with EROFS");
    }

    [Fact]
    public void StatFs_ReadOnlyTreeOverDirectoryHandle_ReportsBlocksAndZeroFreeEvenAfterRootMoves()
    {
        var file = _backing.Combine("Data/vanilla.txt");
        file.Parent.CreateDirectory();
        File.WriteAllText(file.ToString(), "vanilla");
        using var handle = DirectoryHandle.Open(_backing);
        using var tree = VfsTree.Build(handle, new BackingScanner().Scan(handle), [], VfsCachePolicy.Default);

        Directory.Move(_backing.ToString(), _directory.Combine("moved").ToString());

        var result = tree.StatFs();

        result.Ok.Should().BeTrue();
        result.Value.BlockSize.Should().BeGreaterThan(0);
        result.Value.Blocks.Should().BeGreaterThan(0);
        result.Value.BlocksFree.Should().Be(0);
    }

    [Fact]
    public void StatFs_ReadOnlyTreeWithoutDiskRoot_ReportsZeroBlocksAndZeroFree()
    {
        using var tree = VfsTree.Build(default(AbsolutePath), [], [], VfsCachePolicy.Default);

        var result = tree.StatFs();

        result.Ok.Should().BeTrue();
        result.Value.BlockSize.Should().BeGreaterThan(0);
        result.Value.Blocks.Should().Be(0);
        result.Value.BlocksFree.Should().Be(0);
    }
}
