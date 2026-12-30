using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.Deployment.Vfs.Tests;

/// <summary>
/// The fingerprint-to-hash cache over the real in-memory database: a hit needs every field of the
/// fingerprint to match, and a path never has more than one row.
/// </summary>
public class VfsCatalogTests(ITestOutputHelper helper) : AStubbedGameIsolatedTest<VfsCatalogTests>(helper), IDisposable
{
    private readonly AbsolutePath _directory = NexusMods.Paths.FileSystem.Shared
        .GetKnownPath(KnownPath.TempDirectory)
        .Combine($"vfs-catalog-tests-{Guid.NewGuid():N}");

    private static readonly AbsolutePath SomeFile = NexusMods.Paths.FileSystem.Shared.GetKnownPath(KnownPath.TempDirectory).Combine("catalog-subject.bin");
    private static readonly DateTimeOffset Stamp = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero).AddTicks(1234567);
    private static readonly FileFingerprint Fingerprint = new(Device: 64768, Inode: 4242, Size: Size.From(10), MTime: Stamp, CTime: Stamp.AddSeconds(1));
    private static readonly Hash TheHash = Hash.From(0xDEADBEEF);

    private async Task<GameInstallMetadataId> Installation()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        return Loadout.Load(Connection.Db, loadout.LoadoutId).InstallationId;
    }

    private async Task Record(IVfsCatalog catalog, GameInstallMetadataId installation, AbsolutePath path, FileFingerprint fingerprint, Hash hash)
    {
        using var tx = Connection.BeginTransaction();
        catalog.Record(tx, installation, path, fingerprint, FileIdentity.XxHash3(hash));
        await tx.Commit();
    }

    [Fact]
    public async Task AnEmptyCatalogMisses()
    {
        var installation = await Installation();
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();

        catalog.TryGetHash(installation, SomeFile, Fingerprint, out _).Should().BeFalse();
    }

    [Fact]
    public async Task ARecordedFingerprintReturnsItsHash()
    {
        var installation = await Installation();
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
        await Record(catalog, installation, SomeFile, Fingerprint, TheHash);

        catalog.TryGetHash(installation, SomeFile, Fingerprint, out var hash).Should().BeTrue();
        hash.Should().Be(FileIdentity.XxHash3(TheHash));
    }

    [Fact]
    public async Task ARecordedEntryExposesItsHashAsAnIdentity()
    {
        var installation = await Installation();
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
        await Record(catalog, installation, SomeFile, Fingerprint, TheHash);

        var entry = VfsCatalogEntry.FindByInstallation(Connection.Db, installation).Single();

        entry.Identity.Equals(FileIdentity.XxHash3(TheHash)).Should().BeTrue();
    }

    public static TheoryData<string, FileFingerprint> OneFieldDiffers => new()
    {
        { "mtime", Fingerprint with { MTime = Stamp.AddTicks(1) } },
        { "ctime", Fingerprint with { CTime = Stamp.AddTicks(1) } },
        { "inode", Fingerprint with { Inode = Fingerprint.Inode + 1 } },
        { "device", Fingerprint with { Device = Fingerprint.Device + 1 } },
        { "size", Fingerprint with { Size = Size.From(11) } },
    };

    [Theory]
    [MemberData(nameof(OneFieldDiffers))]
    public async Task AFingerprintDifferingInOneFieldMisses(string field, FileFingerprint changed)
    {
        var installation = await Installation();
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
        await Record(catalog, installation, SomeFile, Fingerprint, TheHash);

        catalog.TryGetHash(installation, SomeFile, changed, out _).Should().BeFalse($"{field} differs");
    }

    [Fact]
    public async Task APathIsKeyedByItsInstallation()
    {
        var installation = await Installation();
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
        await Record(catalog, installation, SomeFile, Fingerprint, TheHash);

        catalog.TryGetHash(GameInstallMetadataId.From(EntityId.From(installation.Value.Value + 1)), SomeFile, Fingerprint, out _).Should().BeFalse();
        catalog.TryGetHash(installation, SomeFile.Parent.Combine("other.bin"), Fingerprint, out _).Should().BeFalse();
    }

    [Fact]
    public async Task RecordingAPathAgainReplacesItsRow()
    {
        var installation = await Installation();
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
        var newer = Fingerprint with { MTime = Stamp.AddMinutes(1) };
        await Record(catalog, installation, SomeFile, Fingerprint, TheHash);
        await Record(catalog, installation, SomeFile, newer, Hash.From(7));

        VfsCatalogEntry.FindByInstallation(Connection.Db, installation).Should().ContainSingle();
        catalog.TryGetHash(installation, SomeFile, Fingerprint, out _).Should().BeFalse();
        catalog.TryGetHash(installation, SomeFile, newer, out var hash).Should().BeTrue();
        hash.Should().Be(FileIdentity.XxHash3(Hash.From(7)));
    }

    private sealed class CountingHasher : IFileHasher
    {
        public int Calls;
        public int DescriptorCalls;

        public async ValueTask<FileIdentity> Hash(GameInstallMetadataId installation, AbsolutePath file, CancellationToken token = default)
        {
            Calls++;
            return await new XxHash3FileHasher().Hash(installation, file, token);
        }

        public async ValueTask<FileIdentity> Hash(GameInstallMetadataId installation, DirectoryHandle directory, RelativePath file, CancellationToken token = default)
        {
            DescriptorCalls++;
            return await new XxHash3FileHasher().Hash(installation, directory, file, token);
        }
    }

    [Fact]
    public async Task TheHasherReadsAFileOnceAndThenAnswersFromTheCatalog()
    {
        var installation = await Installation();
        var inner = new CountingHasher();
        var hasher = new CatalogBackedHasher(ServiceProvider.GetRequiredService<IVfsCatalog>(), ServiceProvider.GetRequiredService<IBackingScanner>(), Connection, inner);
        var file = _directory.Combine("a.bin");
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync("some bytes");

        var first = await hasher.Hash(installation, file);
        var second = await hasher.Hash(installation, file);

        second.Should().Be(first);
        inner.Calls.Should().Be(1);
        VfsCatalogEntry.FindByInstallation(Connection.Db, installation).Should().ContainSingle();
    }

    [Fact]
    public async Task TouchingAFileHashesItAgainAndKeepsOneRow()
    {
        var installation = await Installation();
        var inner = new CountingHasher();
        var hasher = new CatalogBackedHasher(ServiceProvider.GetRequiredService<IVfsCatalog>(), ServiceProvider.GetRequiredService<IBackingScanner>(), Connection, inner);
        var file = _directory.Combine("b.bin");
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync("some bytes");
        await hasher.Hash(installation, file);

        File.SetLastWriteTimeUtc(file.ToString(), File.GetLastWriteTimeUtc(file.ToString()).AddMinutes(5));
        await hasher.Hash(installation, file);

        inner.Calls.Should().Be(2);
        VfsCatalogEntry.FindByInstallation(Connection.Db, installation).Should().ContainSingle();
    }

    [Fact]
    public async Task AFileTheHasherCannotStatFailsLoudly()
    {
        var installation = await Installation();
        var hasher = new CatalogBackedHasher(ServiceProvider.GetRequiredService<IVfsCatalog>(), ServiceProvider.GetRequiredService<IBackingScanner>(), Connection, new CountingHasher());

        var act = async () => await hasher.Hash(installation, _directory.Combine("missing.bin"));

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task FindReturnsOnlyTheInstallationsRowAtThePath()
    {
        var installation = await Installation();
        var other = GameInstallMetadataId.From(EntityId.From(installation.Value.Value + 1));
        var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
        await Record(catalog, installation, SomeFile, Fingerprint, TheHash);
        await Record(catalog, other, SomeFile, Fingerprint, Hash.From(7));

        // Both rows share the path, so a lookup by path alone cannot tell them apart.
        VfsCatalogEntry.FindByPath(Connection.Db, SomeFile.ToString()).Should().HaveCount(2);
        catalog.TryGetHash(installation, SomeFile, Fingerprint, out var mine).Should().BeTrue();
        catalog.TryGetHash(other, SomeFile, Fingerprint, out var theirs).Should().BeTrue();
        mine.Should().Be(FileIdentity.XxHash3(TheHash));
        theirs.Should().Be(FileIdentity.XxHash3(Hash.From(7)));
    }

    [Fact]
    public async Task HashingThroughTheDescriptorMatchesHashingByPath()
    {
        var installation = await Installation();
        var file = _directory.Combine("data/sub/c.bin");
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync("bytes read through a descriptor");
        var byPath = await new XxHash3FileHasher().Hash(installation, file);

        using var backing = DirectoryHandle.Open(_directory.Combine("data"));
        var byDescriptor = await new XxHash3FileHasher().Hash(installation, backing, RelativePath.FromUnsanitizedInput("sub/c.bin"));

        byDescriptor.Should().Be(byPath);
    }

    [Fact]
    public async Task TheCatalogBackedHasherHashesThroughTheDescriptorOnceAndThenAnswersFromTheCatalog()
    {
        var installation = await Installation();
        var inner = new CountingHasher();
        var hasher = new CatalogBackedHasher(ServiceProvider.GetRequiredService<IVfsCatalog>(), ServiceProvider.GetRequiredService<IBackingScanner>(), Connection, inner);
        var file = _directory.Combine("data/d.bin");
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync("some bytes");
        using var backing = DirectoryHandle.Open(file.Parent);
        var relative = RelativePath.FromUnsanitizedInput("d.bin");

        var first = await hasher.Hash(installation, backing, relative);
        var second = await hasher.Hash(installation, backing, relative);

        second.Should().Be(first);
        inner.DescriptorCalls.Should().Be(1);
        (await hasher.Hash(installation, file)).Should().Be(first, "the path and the descriptor name the same catalog row");
        inner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AFileTheDescriptorCannotReachFailsLoudly()
    {
        var installation = await Installation();
        var hasher = new CatalogBackedHasher(ServiceProvider.GetRequiredService<IVfsCatalog>(), ServiceProvider.GetRequiredService<IBackingScanner>(), Connection, new CountingHasher());
        _directory.Combine("data").CreateDirectory();
        using var backing = DirectoryHandle.Open(_directory.Combine("data"));

        var act = async () => await hasher.Hash(installation, backing, RelativePath.FromUnsanitizedInput("missing.bin"));

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task TheFactoryHandsPromotersTheDirectHasher()
    {
        var installation = await Installation();

        var promoter = ServiceProvider.GetRequiredService<StagingPromoterFactory>().For(installation, new GamePath(LocationId.Game, RelativePath.Empty));

        promoter.Hasher.Should().BeOfType<XxHash3FileHasher>();
    }

    [Fact]
    public void TheGraphHoldsNoStagingPromoter()
    {
        ServiceProvider.GetService<StagingPromoter>().Should().BeNull("a promoter belongs to one installation, so the factory is what the container holds");
    }

    [Fact]
    public async Task PromotingStagedFilesThroughTheFactoryLeavesNoDeadCatalogRows()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var installation = Loadout.Load(Connection.Db, loadout.LoadoutId).InstallationId;

        var settings = ServiceProvider.GetRequiredService<ISettingsManager>();
        var fileSystem = ServiceProvider.GetRequiredService<IFileSystem>();
        var stagingName = $"vfs-catalog-promote-{Guid.NewGuid():N}";
        settings.Set(new VfsSettings { StagingLocation = new ConfigurablePath(KnownPath.TempDirectory, stagingName) });
        var stagingLocation = settings.Get<VfsSettings>().StagingLocation.ToPath(fileSystem);
        try
        {
            var staging = new StagingDirectory(stagingLocation, installation);
            for (var i = 0; i < 5; i++)
            {
                var file = staging.PathFor(RelativePath.FromUnsanitizedInput($"Data/staged-{i}.txt"));
                file.Parent.CreateDirectory();
                File.WriteAllText(file.ToString(), $"payload-{i}");
            }

            var promoter = ServiceProvider.GetRequiredService<StagingPromoterFactory>()
                .For(installation, new GamePath(LocationId.Game, RelativePath.Empty));
            var result = await promoter.Promote(loadout.LoadoutId);

            result.Status.Should().Be(PromotionStatus.Promoted);
            VfsCatalogEntry.FindByInstallation(Connection.Db, installation).Should().BeEmpty(
                "ephemeral staged files are deleted right after promotion and must not leave dead catalog rows");
        }
        finally
        {
            if (stagingLocation.DirectoryExists()) stagingLocation.DeleteDirectory(recursive: true);
        }
    }

    [Fact]
    public async Task FindChangedThroughTheFactoryDetectsSameSizeTamperWithMatchingFingerprint()
    {
        await LoadoutManager.ManageInstallation(GameInstallation);
        var loadout = await CreateLoadout();
        var installation = Loadout.Load(Connection.Db, loadout.LoadoutId).InstallationId;

        var settings = ServiceProvider.GetRequiredService<ISettingsManager>();
        var fileSystem = ServiceProvider.GetRequiredService<IFileSystem>();
        var stagingName = $"vfs-catalog-tamper-{Guid.NewGuid():N}";
        settings.Set(new VfsSettings { StagingLocation = new ConfigurablePath(KnownPath.TempDirectory, stagingName) });
        var stagingLocation = settings.Get<VfsSettings>().StagingLocation.ToPath(fileSystem);
        try
        {
            var staging = new StagingDirectory(stagingLocation, installation);
            var relative = RelativePath.FromUnsanitizedInput("Data/a.txt");
            var stagedFile = staging.PathFor(relative);
            stagedFile.Parent.CreateDirectory();
            File.WriteAllBytes(stagedFile.ToString(), Encoding.UTF8.GetBytes("omega"));

            // Seed the catalog with the original hash under the tampered file's exact stat fingerprint
            // (matching what happens on a same-size overwrite within a single filesystem timestamp tick).
            var originalHash = Hash.From(System.IO.Hashing.XxHash3.HashToUInt64("alpha"u8));
            var stat = ServiceProvider.GetRequiredService<IBackingScanner>().Stat(stagedFile)!.Value;
            var catalog = ServiceProvider.GetRequiredService<IVfsCatalog>();
            await Record(catalog, installation, stagedFile, FileFingerprint.From(stat), originalHash);

            new PromotionJournal(installation, loadout.LoadoutId, new GamePath(LocationId.Game, RelativePath.Empty), [
                new JournalEntry(relative, JournalEntryKind.File, Size.From(5), FileIdentity.XxHash3(originalHash), 0x1a4),
            ]).Write(staging.JournalFile);

            var promoter = ServiceProvider.GetRequiredService<StagingPromoterFactory>()
                .For(installation, new GamePath(LocationId.Game, RelativePath.Empty));
            var result = await promoter.Recover();

            result.Status.Should().Be(PromotionStatus.Blocked, "FindChanged must verify real file bytes rather than trusting a stat-only catalog hit");
        }
        finally
        {
            if (stagingLocation.DirectoryExists()) stagingLocation.DeleteDirectory(recursive: true);
        }
    }

    public void Dispose()
    {
        if (_directory.DirectoryExists()) _directory.DeleteDirectory(recursive: true);
    }
}
