using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Loadouts;
using FluentAssertions;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Rules;
using SilverModManager.Deployment.Links.Backends;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Native;
using SilverModManager.Deployment.Links.Tests.Fixtures;
using NexusMods.Hashing.xxHash3;
using NexusMods.Hashing.xxHash3.Paths;
using SilverModManager.MnemonicDB.Abstractions;

namespace SilverModManager.Deployment.Links.Tests.Backends;

/// <summary>
/// Shared by the same-device and cross-device runs: a symlink works either way, and the repair must too.
/// </summary>
public abstract class SymlinkBackendTestsBase<TTest>(ITestOutputHelper helper, Placement game)
    : LinkedGameTest<TTest>(helper, game, Placement.TempDirectory, DeploymentBackendId.Symlink)
{
    protected const string Original = "bytes of the mod file";
    protected const string Edited = "bytes written by the game, longer than before";

    protected SymlinkDeploymentBackend Symlink => Backend<SymlinkDeploymentBackend>();

    protected async Task<(Loadout.ReadOnly Loadout, EntityId Group, Dictionary<string, FileIdentity> Hashes)> Deploy(params (string Path, string Content)[] files)
    {
        var loadout = await NewLoadout();
        var (group, hashes) = await AddMod(loadout, "Mod", files);
        loadout = await Synchronizer.Synchronize(loadout);
        return (loadout, group, hashes);
    }

    protected async Task<(Loadout.ReadOnly Loadout, EntityId Group, Dictionary<string, FileIdentity> Hashes, GameInstallMetadataId MergedFrom)> DeployBeforeMerge(params (string Path, string Content)[] files)
    {
        var loadout = await NewLoadout();
        var (group, hashes) = await AddMod(loadout, "Mod", files);
        var from = GameInstallMetadataId.From(EntityId.From(MetadataId.Value.Value + 1));

        // Deploy under a second installation id so the deployed symlink spells <store>/<from>/..., then merge
        // that installation into the canonical MetadataId (leaving the pre-merge symlink spelling on disk).
        var tree = await BuildTree(loadout);
        using (var tx = Connection.BeginTransaction())
        {
            var context = new DeploymentContext
            {
                Synchronizer = (ALoadoutSynchronizer)Synchronizer,
                Installation = GameInstallation,
                MetadataId = from,
                SyncTree = tree,
                Loadout = loadout,
                Transaction = tx,
            };
            await Symlink.Extract(context, tree);
        }

        Store.MergeInstallation(from, MetadataId);
        loadout = await Synchronizer.Synchronize(loadout);
        return (loadout, group, hashes, from);
    }

    [Fact]
    public async Task Ingest_AfterAWriteThroughTheSymlink_ReplacesTheLinkWithTheFileAndRepairsTheStore()
    {
        var (loadout, _, hashes) = await Deploy(("a/x.txt", Original));
        var hash = hashes["a/x.txt"];
        var path = OnDisk("a/x.txt");

        // A second apply with nothing to change: the edit below must be noticed by a scan that has already
        // seen the link once, not only by the first one after the deploy.
        loadout = await Synchronizer.Synchronize(loadout);
        await File.WriteAllTextAsync(path.ToString(), Edited);
        File.ReadAllText(Store.PathFor(MetadataId, hash).ToString()).Should().Be(Edited, "writing through the link is what damages the staged file");

        await Synchronizer.Synchronize(loadout);

        IsSymlink(path).Should().BeFalse("the written file replaces the link");
        File.ReadAllText(path.ToString()).Should().Be(Edited);
        Store.Contains(MetadataId, hash).Should().BeFalse();
        var restored = await Store.Ensure(MetadataId, hash);
        FileIdentity.XxHash3(await restored.XxHash3Async()).Should().Be(hash);
    }

    [Fact]
    public async Task Reset_AfterAWriteThroughTheSymlink_RepairsTheStore()
    {
        var (loadout, _, hashes) = await Deploy(("a/x.txt", Original));
        var hash = hashes["a/x.txt"];
        await Synchronizer.Synchronize(loadout);
        await File.WriteAllTextAsync(OnDisk("a/x.txt").ToString(), Edited);

        await Synchronizer.ResetToOriginalGameState(GameInstallation, GameInstallation.LocatorResult.LocatorIds.Distinct().ToArray());

        var restored = await Store.Ensure(MetadataId, hash);
        FileIdentity.XxHash3(await restored.XxHash3Async()).Should().Be(hash);
    }

    [Fact]
    public async Task Ingest_AfterMergeInstallation_WriteThroughPreMergeSymlinkRepairsTheStore()
    {
        var (loadout, _, hashes, from) = await DeployBeforeMerge(("a/x.txt", Original));
        var hash = hashes["a/x.txt"];
        var path = OnDisk("a/x.txt");

        LibcLinks.TryReadLink(path.ToString(), out var target).Should().Be(0);
        target.Should().Be(Store.PathFor(from, hash).ToString(), "the pre-merge symlink still spells the merged-from installation id");
        target.Should().NotBe(Store.PathFor(MetadataId, hash).ToString());

        await File.WriteAllTextAsync(path.ToString(), Edited);
        File.ReadAllText(Store.PathFor(MetadataId, hash).ToString()).Should().Be(Edited, "writing through the pre-merge symlink damages the merged store file");

        await Synchronizer.Synchronize(loadout);

        IsSymlink(path).Should().BeFalse("the written file replaces the pre-merge symlink");
        File.ReadAllText(path.ToString()).Should().Be(Edited);
        Store.Contains(MetadataId, hash).Should().BeFalse("the damaged staged file was repaired out of the store");
        var restored = await Store.Ensure(MetadataId, hash);
        FileIdentity.XxHash3(await restored.XxHash3Async()).Should().Be(hash);
    }

    [Fact]
    public async Task Reset_AfterMergeInstallation_WriteThroughPreMergeSymlinkReleasesTheStore()
    {
        var (_, _, hashes, from) = await DeployBeforeMerge(("a/x.txt", Original));
        var hash = hashes["a/x.txt"];
        var path = OnDisk("a/x.txt");

        LibcLinks.TryReadLink(path.ToString(), out var target).Should().Be(0);
        target.Should().Be(Store.PathFor(from, hash).ToString());

        await File.WriteAllTextAsync(path.ToString(), Edited);
        File.ReadAllText(Store.PathFor(MetadataId, hash).ToString()).Should().Be(Edited);

        await Synchronizer.ResetToOriginalGameState(GameInstallation, GameInstallation.LocatorResult.LocatorIds.Distinct().ToArray());

        path.FileExists.Should().BeFalse();
        Store.Contains(MetadataId, hash).Should().BeFalse("reset must recognize the pre-merge symlink via store inodes and release the damaged store file");
        var restored = await Store.Ensure(MetadataId, hash);
        FileIdentity.XxHash3(await restored.XxHash3Async()).Should().Be(hash);
    }
}

public class SymlinkBackendTests(ITestOutputHelper helper) : SymlinkBackendTestsBase<SymlinkBackendTests>(helper, Placement.TempDirectory)
{
    [Fact]
    public async Task Extract_PointsAtTheStoreFileByAbsolutePath()
    {
        var (_, _, hashes) = await Deploy(("a/x.txt", Original));

        IsSymlink(OnDisk("a/x.txt")).Should().BeTrue();
        LibcLinks.TryReadLink(OnDisk("a/x.txt").ToString(), out var target).Should().Be(0);
        target.Should().Be(Store.PathFor(MetadataId, hashes["a/x.txt"]).ToString());
        File.ReadAllText(OnDisk("a/x.txt").ToString()).Should().Be(Original);
    }

    [Fact]
    public async Task Extract_ALaterApplyAddingAPathForASymlinkedHashGetsAPrivateCopy()
    {
        var (loadout, _, _) = await Deploy(("b/x.txt", Original));
        await AddMod(loadout, "Second mod", ("a/x.txt", Original));

        await Synchronizer.Synchronize(loadout);

        IsSymlink(OnDisk("b/x.txt")).Should().BeTrue("the first path keeps the link");
        IsSymlink(OnDisk("a/x.txt")).Should().BeFalse();
        File.ReadAllText(OnDisk("a/x.txt").ToString()).Should().Be(Original);
    }

    [Fact]
    public async Task Extract_AfterMergeInstallation_SecondPathWithSameHashGetsPrivateCopy()
    {
        var (loadout, _, hashes, from) = await DeployBeforeMerge(("b/x.txt", Original));
        var hash = hashes["b/x.txt"];

        LibcLinks.TryReadLink(OnDisk("b/x.txt").ToString(), out var target).Should().Be(0);
        target.Should().Be(Store.PathFor(from, hash).ToString());
        target.Should().NotBe(Store.PathFor(MetadataId, hash).ToString());

        await AddMod(loadout, "Second mod", ("a/x.txt", Original));
        await Synchronizer.Synchronize(loadout);

        IsSymlink(OnDisk("b/x.txt")).Should().BeTrue("the pre-merge symlink stays in place");
        IsSymlink(OnDisk("a/x.txt")).Should().BeFalse("the pre-merge symlink already holds the store file, so the second path gets a private copy");
        File.ReadAllText(OnDisk("a/x.txt").ToString()).Should().Be(Original);
    }

    [Fact]
    public async Task Delete_AfterMergeInstallation_WriteThroughPreMergeSymlinkReleasesTheStore()
    {
        var (loadout, _, hashes, from) = await DeployBeforeMerge(("a/x.txt", Original));
        var hash = hashes["a/x.txt"];
        var path = OnDisk("a/x.txt");

        LibcLinks.TryReadLink(path.ToString(), out var target).Should().Be(0);
        target.Should().Be(Store.PathFor(from, hash).ToString());

        await File.WriteAllTextAsync(path.ToString(), Edited);
        var tree = await BuildTree(loadout);
        var gamePath = GamePathOf("a/x.txt");
        tree[gamePath] = tree[gamePath] with { Actions = Actions.DeleteFromDisk };

        using var tx = Connection.BeginTransaction();
        Symlink.Delete(ContextFor(tree, tx, loadout), tree);

        path.FileExists.Should().BeFalse();
        Store.Contains(MetadataId, hash).Should().BeFalse("Delete must release the store file damaged through the pre-merge symlink");
        var restored = await Store.Ensure(MetadataId, hash);
        FileIdentity.XxHash3(await restored.XxHash3Async()).Should().Be(hash);
    }

    [Fact]
    public async Task Ingest_WithDanglingSymlinkOrNonSymlinkHardlink_DoesNotTreatEitherAsAStoreSymlink()
    {
        var (loadout, _, hashes) = await Deploy(("a/dangling.txt", Original), ("b/hardlink.txt", "second mod file"));
        var danglingHash = hashes["a/dangling.txt"];
        var hardlinkHash = hashes["b/hardlink.txt"];
        var danglingPath = OnDisk("a/dangling.txt");
        var hardlinkPath = OnDisk("b/hardlink.txt");

        // Build a tree with IngestFromDisk where Disk != Previous, so Ingest probes both HasLinkIdentity and TryFindLinkedStoreHash.
        await File.WriteAllTextAsync(danglingPath.ToString(), Edited);
        await File.WriteAllTextAsync(hardlinkPath.ToString(), Edited);
        var tree = await BuildTree(loadout);

        // Replace a/dangling.txt with a dangling symlink, and b/hardlink.txt with a non-symlink hardlink to the store file.
        danglingPath.Delete();
        LibcLinks.TrySymlink(Store.Root.Combine("nonexistent-target").ToString(), danglingPath.ToString()).Should().Be(0);

        hardlinkPath.Delete();
        LibcLinks.TryLink(Store.PathFor(MetadataId, hardlinkHash).ToString(), hardlinkPath.ToString()).Should().Be(0);

        using var tx = Connection.BeginTransaction();
        var act = () => Symlink.Ingest(ContextFor(tree, tx, loadout), tree);

        act.Should().NotThrow();
        IsSymlink(danglingPath).Should().BeTrue("a dangling symlink is not a live store link and is left untouched");
        Store.Contains(MetadataId, danglingHash).Should().BeTrue("a dangling symlink must not release or repair the store file");
        IsSymlink(hardlinkPath).Should().BeFalse();
        Store.Contains(MetadataId, hardlinkHash).Should().BeTrue("a non-symlink sharing the store inode is not matched by the symlink backend");
    }

    [Fact]
    public async Task Extract_LinksOnePathAndCopiesTheSecondForOneHash()
    {
        await Deploy(("a/x.txt", Original), ("b/x.txt", Original));

        new[] { "a/x.txt", "b/x.txt" }.Count(p => IsSymlink(OnDisk(p))).Should().Be(1);
    }

    [Fact]
    public async Task Delete_PurgesByTargetUnderTheStoreAndLeavesAForeignSymlink()
    {
        var (loadout, group, _) = await Deploy(("a/one.txt", "first file"), ("b/two.txt", "second file"));
        await DisableItem(group);
        var tree = await BuildTree(loadout);

        var foreign = Path.Combine(Path.GetDirectoryName(OnDisk("a/one.txt").ToString())!, "..", "foreign-target.txt");
        await File.WriteAllTextAsync(foreign, "a file that is not ours");
        OnDisk("a/one.txt").Delete();
        LibcLinks.TrySymlink(Path.GetFullPath(foreign), OnDisk("a/one.txt").ToString()).Should().Be(0);

        using var tx = Connection.BeginTransaction();
        Symlink.Delete(ContextFor(tree, tx, loadout), tree);

        IsSymlink(OnDisk("a/one.txt")).Should().BeTrue("a symlink to something outside the store is not ours to remove");
        OnDisk("b/two.txt").FileExists.Should().BeFalse();
    }

    [Fact]
    public void AcceptedReason_ForAStoreUnderTheHomeDirectoryNeedsNoRunLine()
    {
        var reason = SymlinkDeploymentBackend.AcceptedReason(
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath("/home/me/.local/share/silvermod/store"),
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath("/home/me"));

        reason.Should().Contain("symlinks work in the folder").And.Contain("under the home directory");
        reason.Should().NotContain("run line");
    }

    [Fact]
    public void AcceptedReason_ForAStoreOutsideTheHomeDirectoryNamesTheRootAndTheRunLine()
    {
        var reason = SymlinkDeploymentBackend.AcceptedReason(
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath("/run/media/me/disk/store"),
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath("/home/me"));

        reason.Should().Be("symlinks work in the folder; store root /run/media/me/disk/store is outside the home directory: the game sees symlink targets only when launched through the run line");
    }

    [Fact]
    public void AcceptedReason_TreatsASiblingFolderWithTheSamePrefixAsOutsideTheHomeDirectory()
    {
        var reason = SymlinkDeploymentBackend.AcceptedReason(
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath("/home/me2/store"),
            NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath("/home/me"));

        reason.Should().Contain("outside the home directory");
    }

    [Fact]
    public void RequiredFilesystems_IsTheStoreRoot()
    {
        Symlink.RequiredFilesystems(GameInstallation, GamePathOf("")).Should().Equal(Store.Root);
    }
}

public class SymlinkAcrossDevicesTests(ITestOutputHelper helper) : SymlinkBackendTestsBase<SymlinkAcrossDevicesTests>(helper, Placement.SharedMemory)
{
    [Fact]
    public async Task Ingest_RepairNeverOpensTheSymlinkForWrite()
    {
        var (loadout, _, hashes) = await Deploy(("a/x.txt", Original));
        var path = OnDisk("a/x.txt");
        IsSymlink(path).Should().BeTrue();
        await File.WriteAllTextAsync(path.ToString(), Edited);

        // The staged file is on another device than the game folder, so putting it in the link's place
        // is a copy, which must not follow the link it is replacing.
        await Synchronizer.Synchronize(loadout);

        IsSymlink(path).Should().BeFalse();
        File.ReadAllText(path.ToString()).Should().Be(Edited);
        _ = hashes;
    }
}
