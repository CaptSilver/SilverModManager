using SilverModManager.Sdk.IO;
using System.Text;
using SilverModManager.Sdk.Hashes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Deployment.Vfs.Testing;
using SilverModManager.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Deployment.Vfs.Tests;

/// <summary>
/// Promotes into a real loadout over a stubbed game: the rows the Overrides group ends up with,
/// and that running the same promotion again adds none.
/// </summary>
public class LoadoutPromotionSinkTests(ITestOutputHelper helper) : AStubbedGameIsolatedTest<LoadoutPromotionSinkTests>(helper), IDisposable
{
    private readonly AbsolutePath _directory = NexusMods.Paths.FileSystem.Shared
        .GetKnownPath(KnownPath.TempDirectory)
        .Combine($"vfs-sink-tests-{Guid.NewGuid():N}");

    protected override async Task GenerateGameFiles()
    {
        var file = GameInstallation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, "Data/image.dds"));
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync("vanilla image");
    }

    private StagingPromoter NewPromoter(LoadoutId loadoutId, out StagingDirectory staging, GamePath? root = null)
    {
        var installation = Loadout.Load(Connection.Db, loadoutId).InstallationId;
        staging = new StagingDirectory(_directory, installation);
        var sink = new LoadoutPromotionSink(FileStore, Connection);
        return new StagingPromoter(staging, root ?? new GamePath(LocationId.Game, RelativePath.Empty), sink, new XxHash3FileHasher(), NullLogger<StagingPromoter>.Instance, Size.From(new VfsSettings().PromotionSizeCapBytes));
    }

    private static void Stage(StagingDirectory staging, string path, string text)
    {
        var file = staging.PathFor(RelativePath.FromUnsanitizedInput(path));
        file.Parent.CreateDirectory();
        File.WriteAllBytes(file.ToString(), Encoding.UTF8.GetBytes(text));
    }

    private static Hash HashOf(string text) => Hash.From(System.IO.Hashing.XxHash3.HashToUInt64(Encoding.UTF8.GetBytes(text)));

    private IReadOnlyList<LoadoutItemWithTargetPath.ReadOnly> OverridesChildren(LoadoutId loadoutId)
    {
        return LoadoutOverridesGroup.FindByOverridesFor(Connection.Db, loadoutId)
            .SelectMany(g => g.AsLoadoutItemGroup().Children.OfTypeLoadoutItemWithTargetPath())
            .ToArray();
    }

    private static readonly GamePath NewFile = new(LocationId.Game, "Data/new.txt");
    private static readonly GamePath Vanilla = new(LocationId.Game, "Data/image.dds");

    [Fact]
    public async Task Backup_RejectsAnIdentityOfAnotherKindThanXxHash3()
    {
        var sink = new LoadoutPromotionSink(FileStore, Connection);
        var sha1 = FileIdentity.Sha1(Sha1Value.From(new byte[20]));

        var act = async () => await sink.Backup([(sha1, Size.From(1), new MemoryStreamFactory("a", new MemoryStream([1])))]);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task StagedFilesAndWhiteoutsBecomeOverridesRows()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        Stage(staging, "Data/new.txt", "new bytes");
        staging.WriteWhiteouts([RelativePath.FromUnsanitizedInput("Data/image.dds")]);

        var result = await promoter.Promote(loadout.LoadoutId);

        result.Status.Should().Be(PromotionStatus.Promoted);
        var children = OverridesChildren(loadout.LoadoutId);
        children.Should().HaveCount(2);
        var file = children.Single(c => c.TargetPath == NewFile);
        file.TryGetAsLoadoutFile(out var loadoutFile).Should().BeTrue();
        loadoutFile.Hash.Should().Be(HashOf("new bytes"));
        loadoutFile.Size.Value.Should().Be((ulong)"new bytes".Length);
        children.Single(c => c.TargetPath == Vanilla).TryGetAsDeletedFile(out _).Should().BeTrue();
        (await FileStore.HaveFile(FileIdentity.XxHash3(HashOf("new bytes")))).Should().BeTrue();
        (await FileStore.Load(FileIdentity.XxHash3(HashOf("new bytes")))).Should().Equal(Encoding.UTF8.GetBytes("new bytes"));
    }

    [Fact]
    public async Task StagedFilesAreRecordedUnderTheMountRoot()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging, new GamePath(LocationId.Game, "Data"));
        Stage(staging, "textures/x.dds", "texture bytes");

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        ((GamePath)OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Which.TargetPath)
            .Should().Be(new GamePath(LocationId.Game, "Data/textures/x.dds"));
    }

    [Fact]
    public async Task AWhiteoutIsRecordedUnderTheMountRoot()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging, new GamePath(LocationId.Game, "Data"));
        staging.WriteWhiteouts([RelativePath.FromUnsanitizedInput("image.dds")]);

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeTrue();
    }

    [Fact]
    public async Task PromotingTheSamePathTwiceLeavesOneRowPerPath()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);

        for (var i = 0; i < 2; i++)
        {
            Stage(staging, "Data/new.txt", "new bytes");
            staging.WriteWhiteouts([RelativePath.FromUnsanitizedInput("Data/image.dds")]);
            (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);
        }

        var children = OverridesChildren(loadout.LoadoutId);
        children.Should().HaveCount(2);
        children.Count(c => c.TargetPath == NewFile).Should().Be(1);
        children.Count(c => c.TargetPath == Vanilla).Should().Be(1);
    }

    [Fact]
    public async Task PromotingNewContentForAPathUpdatesItsRow()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);

        Stage(staging, "Data/new.txt", "first");
        await promoter.Promote(loadout.LoadoutId);
        Stage(staging, "Data/new.txt", "second, longer");
        await promoter.Promote(loadout.LoadoutId);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("second, longer"));
    }

    [Fact]
    public async Task AWhiteoutOverAnOverridesFileRemovesTheFile()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        Stage(staging, "Data/new.txt", "new bytes");
        await promoter.Promote(loadout.LoadoutId);
        OverridesChildren(loadout.LoadoutId).Should().ContainSingle();

        // Same rule as the copy backend's reified delete: the row goes away instead of turning into
        // a DeletedFile, so whatever lies below the Overrides group at that path wins again.
        staging.WriteWhiteouts([RelativePath.FromUnsanitizedInput("Data/new.txt")]);
        var result = await promoter.Promote(loadout.LoadoutId);

        result.Status.Should().Be(PromotionStatus.Promoted);
        OverridesChildren(loadout.LoadoutId).Should().BeEmpty();
    }

    [Fact]
    public async Task RecreatingADeletedPathReplacesTheDelete()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        staging.WriteWhiteouts([RelativePath.FromUnsanitizedInput("Data/image.dds")]);
        await promoter.Promote(loadout.LoadoutId);

        Stage(staging, "Data/image.dds", "replacement");
        await promoter.Promote(loadout.LoadoutId);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("replacement"));
    }

    private AbsolutePath GameRootPath =>
        GameInstallation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, RelativePath.Empty));

    private async Task<(FakeFuseKernel Kernel, VfsTree Tree)> MountGameTree(StagingDirectory staging, params VfsFileSource[] sources)
    {
        var gameRoot = GameRootPath;
        var backing = new BackingScanner().Scan(gameRoot);
        var tree = VfsTree.Build(gameRoot, backing, sources, staging, VfsCachePolicy.Default);
        var kernel = new FakeFuseKernel();
        await kernel.Mount(tree, FuseMountOptions.Default(_directory), CancellationToken.None);
        return (kernel, tree);
    }

    private VfsFileSource LooseSource(string path, string text)
    {
        var file = _directory.Combine("loose").Combine(Guid.NewGuid().ToString("N"));
        file.Parent.CreateDirectory();
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(file.ToString(), bytes);
        return new VfsFileSource(
            RelativePath.FromUnsanitizedInput(path),
            VfsSourceKind.Staged,
            file,
            Size.From((ulong)bytes.Length),
            FileIdentity.XxHash3(HashOf(text)));
    }

    [Fact]
    public async Task DeleteThenCreateThroughVfsTreePromotesFileWithoutDelete_WhenNotInOverrides()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        var (kernel, tree) = await MountGameTree(staging);
        using (tree)
        {
            kernel.Delete("Data/image.dds").Ok.Should().BeTrue();
            var created = kernel.Create("Data/image.dds", 0x1A4, VfsOpenFlags.Write).Value;
            kernel.Write(created.File, 0, Encoding.UTF8.GetBytes("recreated")).Ok.Should().BeTrue();
            kernel.Release(created.File);
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("recreated"));
    }

    [Fact]
    public async Task DeleteThenCreateThroughVfsTreeUpdatesOverridesWithoutRetracting_WhenAlreadyInOverrides()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        Stage(staging, "Data/image.dds", "override v1");
        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var (kernel, tree) = await MountGameTree(staging, LooseSource("Data/image.dds", "override v1"));
        using (tree)
        {
            kernel.Delete("Data/image.dds").Ok.Should().BeTrue();
            var created = kernel.Create("Data/image.dds", 0x1A4, VfsOpenFlags.Write).Value;
            kernel.Write(created.File, 0, Encoding.UTF8.GetBytes("override v2")).Ok.Should().BeTrue();
            kernel.Release(created.File);
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("override v2"));
    }

    [Fact]
    public async Task DeleteThenRenameThroughVfsTreePromotesFileWithoutDelete_WhenNotInOverrides()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        var (kernel, tree) = await MountGameTree(staging);
        using (tree)
        {
            kernel.Delete("Data/image.dds").Ok.Should().BeTrue();
            var tmp = kernel.Create("Data/tmp.dds", 0x1A4, VfsOpenFlags.Write).Value;
            kernel.Write(tmp.File, 0, Encoding.UTF8.GetBytes("renamed in")).Ok.Should().BeTrue();
            kernel.Release(tmp.File);
            kernel.Rename("Data/tmp.dds", "Data/IMAGE.DDS").Ok.Should().BeTrue();
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("renamed in"));
    }

    [Fact]
    public async Task DeleteThenRenameThroughVfsTreeUpdatesOverridesWithoutRetracting_WhenAlreadyInOverrides()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        Stage(staging, "Data/image.dds", "override v1");
        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var (kernel, tree) = await MountGameTree(staging, LooseSource("Data/image.dds", "override v1"));
        using (tree)
        {
            kernel.Delete("Data/image.dds").Ok.Should().BeTrue();
            var tmp = kernel.Create("Data/tmp.dds", 0x1A4, VfsOpenFlags.Write).Value;
            kernel.Write(tmp.File, 0, Encoding.UTF8.GetBytes("renamed v2")).Ok.Should().BeTrue();
            kernel.Release(tmp.File);
            kernel.Rename("Data/tmp.dds", "Data/IMAGE.DDS").Ok.Should().BeTrue();
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("renamed v2"));
    }

    [Fact]
    public async Task CaseOnlyRenameThroughVfsTreePromotesFileWithoutDelete_WhenNotInOverrides()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        var (kernel, tree) = await MountGameTree(staging);
        using (tree)
        {
            kernel.Rename("Data/image.dds", "Data/Image.dds").Ok.Should().BeTrue();
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("vanilla image"));
    }

    [Fact]
    public async Task CaseOnlyRenameThroughVfsTreeUpdatesOverridesWithoutRetracting_WhenAlreadyInOverrides()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);
        Stage(staging, "Data/image.dds", "override v1");
        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var (kernel, tree) = await MountGameTree(staging, LooseSource("Data/image.dds", "override v1"));
        using (tree)
        {
            kernel.Rename("Data/image.dds", "Data/Image.dds").Ok.Should().BeTrue();
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeFalse();
        row.TryGetAsLoadoutFile(out var file).Should().BeTrue();
        file.Hash.Should().Be(HashOf("override v1"));
    }

    [Fact]
    public async Task RmDirOfEmptiedLowerDirectoryCreatesNoDeletedFileRowForDirectory()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var emptyDir = GameRootPath.Combine("Data/EmptyDir");
        emptyDir.CreateDirectory();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);

        var (kernel, tree) = await MountGameTree(staging);
        using (tree)
        {
            kernel.Delete("Data/EmptyDir").Ok.Should().BeTrue();
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.NothingToDo);
        OverridesChildren(loadout.LoadoutId).Should().BeEmpty("removing an empty lower directory must not emit a DeletedFile row");
    }

    [Fact]
    public async Task RmDirOfEmptiedLowerDirectoryAfterUnlinkOnlyCreatesDeletedFileForTheFile()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var promoter = NewPromoter(loadout.LoadoutId, out var staging);

        var (kernel, tree) = await MountGameTree(staging);
        using (tree)
        {
            kernel.Delete("Data/image.dds").Ok.Should().BeTrue();
            kernel.Delete("Data").Ok.Should().BeTrue();
        }

        (await promoter.Promote(loadout.LoadoutId)).Status.Should().Be(PromotionStatus.Promoted);

        var row = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        ((GamePath)row.TargetPath).Should().Be(Vanilla);
        row.TryGetAsDeletedFile(out _).Should().BeTrue();
    }

    [Fact]
    public async Task RecordDropsWhiteoutMatchingPromotedFileInSameBatch()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var sink = new LoadoutPromotionSink(FileStore, Connection);
        var root = new GamePath(LocationId.Game, RelativePath.Empty);
        var first = new PromotedFile(RelativePath.FromUnsanitizedInput("Data/Image.dds"), FileIdentity.XxHash3(HashOf("v1")), Size.From(2));
        var second = new PromotedFile(RelativePath.FromUnsanitizedInput("Data/IMAGE.DDS"), FileIdentity.XxHash3(HashOf("v2")), Size.From(2));

        // Not yet in Overrides: must create only the file row, not both a file and a DeletedFile.
        await sink.Record(loadout.LoadoutId, root, [first], [RelativePath.FromUnsanitizedInput("data/image.dds")]);

        var afterFirst = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        afterFirst.TryGetAsLoadoutFile(out var firstFile).Should().BeTrue();
        firstFile.Hash.Should().Be(HashOf("v1"));

        // Already in Overrides: must update the file row without retracting it.
        await sink.Record(loadout.LoadoutId, root, [second], [RelativePath.FromUnsanitizedInput("data/image.dds")]);

        var afterSecond = OverridesChildren(loadout.LoadoutId).Should().ContainSingle().Subject;
        afterSecond.TryGetAsLoadoutFile(out var secondFile).Should().BeTrue();
        secondFile.Hash.Should().Be(HashOf("v2"));
    }

    public void Dispose()
    {
        if (_directory.DirectoryExists()) _directory.DeleteDirectory(recursive: true);
    }
}
