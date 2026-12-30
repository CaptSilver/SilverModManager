using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BsDiff;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Collections.Json;
using SilverModManager.Abstractions.Games.LoadOrder;
using SilverModManager.Abstractions.GuidedInstallers;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.FOMOD;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;

using ModSource = SilverModManager.Abstractions.Collections.Json.ModSource;

namespace SilverModManager.Collections.Tests;

public class InstallCollectionDownloadJobTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<InstallCollectionDownloadJobTests>(helper)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly ScriptedGuidedInstallerState _window = new();

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        ConfigOptions.RegisterNullGuidedInstaller = false;
        return base.AddServices(services)
            .AddSingleton(_window)
            .AddTransient<IGuidedInstaller>(_ => _window.Create());
    }

    private OfflineCollections Offline => new(ServiceProvider, Connection, LibraryService, TemporaryFileManager);

    private static FomodOption[] SavedChoices() =>
    [
        new FomodOption
        {
            name = "Step 1",
            groups = [new FomodGroup { name = "Group 1", choices = [new FomodChoice { name = "Option A" }] }],
        },
        new FomodOption
        {
            name = "Step 2",
            groups = [new FomodGroup { name = "Group 1", choices = [new FomodChoice { name = "Option C" }] }],
        },
    ];

    private static SilverLoadOrderEntry Order(Mod mod, bool enabled) => new() { Md5 = mod.Source.Md5, Name = mod.Name, Enabled = enabled };

    private static async Task<NexusCollectionLoadoutGroup.ReadOnly> AwaitJob(IJobTask<InstallCollectionJob, NexusCollectionLoadoutGroup.ReadOnly> job)
    {
        async Task<NexusCollectionLoadoutGroup.ReadOnly> Run() => await job;
        return await Run().WaitAsync(Timeout);
    }

    private async Task<LoadoutItemGroup.ReadOnly> RunDownload(InstallCollectionDownloadJob job)
    {
        async Task<LoadoutItemGroup.ReadOnly> Run() => await ServiceProvider.GetRequiredService<IJobMonitor>().Begin<InstallCollectionDownloadJob, LoadoutItemGroup.ReadOnly>(job);
        return await Run().WaitAsync(Timeout);
    }

    [Fact]
    public async Task InstallingFomodWithSavedChoicesAndBinaryPatch_UpdatesPatchedFileHashAndCreatesNoOrphanEntity()
    {
        var folder = TemporaryFileManager.CreateFolder();
        var (archivePath, archiveMd5) = await Offline.CreateMod(folder.Path, 0, ModShape.Fomod);
        await Offline.AddDirectDownload(archivePath, archiveMd5);

        // OfflineCollections writes "mod 0 option a" into mod0_a.esp, which Option A installs as mod0_a.out.esp.
        var originalBytes = Encoding.UTF8.GetBytes("mod 0 option a");
        var patchedBytes = Encoding.UTF8.GetBytes("mod 0 option a -- patched binary content");
        var ct = TestContext.Current.CancellationToken;
        var originalHashes = await MultiHasher.HashStream(new MemoryStream(originalBytes), cancellationToken: ct);
        var patchedHashes = await MultiHasher.HashStream(new MemoryStream(patchedBytes), cancellationToken: ct);

        using var patchStream = new MemoryStream();
        BinaryPatch.Create(originalBytes, patchedBytes, patchStream);
        var patchBytes = patchStream.ToArray();

        const string modName = "Patched Fomod Mod";
        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = "PatchedCollection", DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = modName,
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource
                    {
                        Type = ModSourceType.Direct,
                        Md5 = archiveMd5,
                        Url = new Uri("https://example.invalid/mod0.zip"),
                        LogicalFilename = "mod0.zip",
                        FileSize = Size.From((ulong)archivePath.FileInfo.Size),
                    },
                    Choices = new Choices { Type = ChoicesType.fomod, Options = SavedChoices() },
                },
            ],
        };

        var jsonOptions = ServiceProvider.GetRequiredService<JsonSerializerOptions>();
        var manifestNode = JsonSerializer.SerializeToNode(manifest, jsonOptions)!.AsObject();
        manifestNode["mods"]!.AsArray()[0]!.AsObject()["patches"] = new JsonObject
        {
            ["mod0_a.esp"] = JsonSerializer.SerializeToNode(originalHashes.Crc32, jsonOptions),
        };
        var json = manifestNode.ToJsonString();

        var collectionZip = folder.Path.Combine("collection.zip");
        await using (var stream = collectionZip.Create())
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("collection.json").Open()))
                writer.Write(json);
            await using (var patchEntry = zip.CreateEntry($"patches/{modName}/mod0_a.esp.diff").Open())
                await patchEntry.WriteAsync(patchBytes, ct);
        }

        var collectionLibraryFile = await LibraryService.AddLocalFile(collectionZip, UnassignedAcquisition.Instance);
        var slug = CollectionSlug.From("patched-fomod");
        var revisionNumber = RevisionNumber.From(1UL);

        EntityId revisionId;
        EntityId downloadId;
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(collectionLibraryFile.Id, NexusModsCollectionLibraryFile.CollectionSlug, slug);
            tx.Add(collectionLibraryFile.Id, NexusModsCollectionLibraryFile.CollectionRevisionNumber, revisionNumber);

            var author = new User.New(tx) { Name = "Author", NexusId = 1 };
            var collection = new CollectionMetadata.New(tx)
            {
                CollectionId = CollectionId.From(1),
                Slug = slug,
                Name = "PatchedCollection",
                GameId = OfflineCollections.Game,
                AuthorId = author,
            };
            var revision = new CollectionRevisionMetadata.New(tx)
            {
                RevisionId = RevisionId.From(1),
                RevisionNumber = revisionNumber,
                CollectionId = collection,
            };
            var download = new CollectionDownload.New(tx)
            {
                ArrayIndex = 0,
                CollectionRevisionId = revision,
                IsOptional = false,
                Name = modName,
            };
            _ = new CollectionDownloadExternal.New(tx, download.Id)
            {
                CollectionDownload = download,
                Md5 = archiveMd5,
                Size = Size.From((ulong)archivePath.FileInfo.Size),
                Uri = new Uri("https://example.invalid/mod0.zip"),
            };

            var committed = await tx.Commit();
            revisionId = committed[revision.Id];
            downloadId = committed[download.Id];
        }

        var db = Connection.Db;
        var sourceFile = NexusModsCollectionLibraryFile.Load(db, collectionLibraryFile.Id);
        var revisionMeta = CollectionRevisionMetadata.Load(db, revisionId);
        var items = CollectionDownloader.GetItems(revisionMeta, CollectionDownloader.ItemType.Required);
        var loadout = await CreateLoadout();

        var group = await AwaitJob(InstallCollectionJob.Create(ServiceProvider, loadout, sourceFile, revisionMeta, items));

        var installedGroup = LoadoutItemGroup.Load(Connection.Db, group.Id)
            .Children.OfTypeLoadoutItemGroup().Single();
        var files = installedGroup.Children.OfTypeLoadoutItemWithTargetPath().OfTypeLoadoutFile().ToArray();
        var patchedFile = files.Single(f => ((GamePath)f.AsLoadoutItemWithTargetPath().TargetPath).FileName == "mod0_a.out.esp");
        var unpatchedFile = files.Single(f => ((GamePath)f.AsLoadoutItemWithTargetPath().TargetPath).FileName == "mod0_c.out.esp");
        var unpatchedHashes = await MultiHasher.HashStream(new MemoryStream(Encoding.UTF8.GetBytes("mod 0 option c")), cancellationToken: ct);
        var downloadDatoms = Connection.Db.Datoms(NexusCollectionItemLoadoutGroup.Download, downloadId).ToArray();
        var storedBytes = await ServiceProvider.GetRequiredService<IFileStore>().Load(FileIdentity.XxHash3(patchedFile.Hash), ct);

        using (new AssertionScope())
        {
            installedGroup.IsValid().Should().BeTrue();
            installedGroup.AsLoadoutItem().Name.Should().Be(modName);
            patchedFile.Hash.Should().Be(patchedHashes.XxHash3, "the binary patch must update the installed file's hash");
            patchedFile.Size.Should().Be(patchedHashes.Size);
            storedBytes.Should().Equal(patchedBytes);
            unpatchedFile.Hash.Should().Be(unpatchedHashes.XxHash3);
            downloadDatoms.Should().ContainSingle("installing a saved-choices FOMOD mod must not create an orphan entity");
            group.GetCollectionItems().Should().ContainSingle();
        }
    }

    [Fact]
    public async Task InstallingSingleOptionalFomodWithSavedChoices_PlacesItInOrderAndAppliesEnabledState()
    {
        var mods = Enumerable.Range(0, 4).Select(i => ((FomodOption[]?)SavedChoices(), $"Fomod mod {i}")).ToArray();
        var (file, revision, required) = await Offline.Create(mods, optionalIndexes: [2],
            silverLoadOrder: m => [Order(m[0], true), Order(m[2], false), Order(m[1], true), Order(m[3], true)]);
        var loadout = await CreateLoadout();

        var group = await AwaitJob(InstallCollectionJob.Create(ServiceProvider, loadout, file, revision, required));
        var containerId = group.AsCollectionGroup().AsLoadoutItemGroup().LoadoutItemGroupId;

        string[] WinnerFirst() => ContainerOrder.ChildrenWinnerFirst(Connection.Db, containerId)
            .Select(child => child.AsLoadoutItem().Name)
            .ToArray();
        LoadoutItemGroup.ReadOnly Child(string name) => LoadoutItemGroup.Load(Connection.Db, group.Id)
            .Children.OfTypeLoadoutItemGroup().Single(child => child.AsLoadoutItem().Name == name);

        WinnerFirst().Should().Equal("Fomod mod 0", "Fomod mod 1", "Fomod mod 3");

        // User moves mod 3 to the top and disables mod 1.
        var rows = LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout).ToDictionary(r => r.TargetId, r => r.LoadoutItemGroupPriorityId);
        (await LoadoutManager.ResolveFileConflicts([rows[Child("Fomod mod 3").LoadoutItemGroupId]], rows[Child("Fomod mod 0").LoadoutItemGroupId])).IsRuleViolation.Should().BeFalse();
        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(Child("Fomod mod 1").Id, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }
        WinnerFirst().Should().Equal("Fomod mod 3", "Fomod mod 0", "Fomod mod 1");

        // Install the optional saved-choices FOMOD on its own (OrderManifest is set, so PlaceInOrder runs).
        var optional = CollectionDownloader.GetItems(revision, CollectionDownloader.ItemType.Optional).Single();
        var downloadJob = await InstallCollectionDownloadJob.Create(ServiceProvider, loadout, optional, CancellationToken.None);
        var installed = await RunDownload(downloadJob);

        using (new AssertionScope())
        {
            installed.IsValid().Should().BeTrue("PlaceInOrder must return the committed installed group");
            installed.Id.Partition.Should().NotBe(PartitionId.Temp);
            WinnerFirst().Should().Equal(["Fomod mod 3", "Fomod mod 0", "Fomod mod 2", "Fomod mod 1"],
                because: "PlaceInOrder must recognize the newly installed saved-choices FOMOD and slot it after Fomod mod 0");
            Child("Fomod mod 2").AsLoadoutItem().IsDisabled.Should().BeTrue(
                "PlaceInOrder must pass the committed group id as a new group so DefaultPriorityOrderSink applies Enabled=false");
            Child("Fomod mod 1").AsLoadoutItem().IsDisabled.Should().BeTrue("the user's existing switch stays intact");
            Connection.Db.Datoms(NexusCollectionItemLoadoutGroup.Download, optional.Id).Should().ContainSingle("no orphan entity should be written");
        }
    }

    [Fact]
    public async Task InstallingBundledMod_ReturnsCommittedGroupPreservesCollectionNameAndCreatesNoOrphanEntity()
    {
        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = "BundledCollection", DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = "Bundled Display Name",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource
                    {
                        Type = ModSourceType.Bundle,
                        FileExpression = "bundle_dir",
                        LogicalFilename = "bundle_dir",
                    },
                },
            ],
        };
        var bundledFiles = new Dictionary<string, (string Path, string Content)[]>
        {
            ["bundle_dir"] = [("sample.txt", "bundled content")],
        };

        var (file, revision, items) = await Offline.Create(manifest, null, 1, bundledFiles);
        var loadout = await CreateLoadout();
        var group = await AwaitJob(InstallCollectionJob.Create(ServiceProvider, loadout, file, revision, items));

        var download = items.Single();
        var downloadDatoms = Connection.Db.Datoms(NexusCollectionItemLoadoutGroup.Download, download.Id).ToArray();
        downloadDatoms.Should().ContainSingle("installing a bundled mod must not create an orphan entity");

        var installed = LoadoutItemGroup.Load(Connection.Db, downloadDatoms[0].E);
        installed.IsValid().Should().BeTrue();
        installed.AsLoadoutItem().Name.Should().Be("Bundled Display Name", "bundled mods keep their collection display name instead of LogicalFilename");
        installed.Children.OfTypeLoadoutItemWithTargetPath().Should().ContainSingle();
        group.GetCollectionItems().Should().ContainSingle();
    }
}
