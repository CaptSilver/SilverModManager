using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.GuidedInstallers;
using SilverModManager.Abstractions.Library.Installers;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Games.AdvancedInstaller;
using SilverModManager.Games.FOMOD;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;
using Xunit;

namespace SilverModManager.Collections.Tests;

public class LocalCollectionInstallerTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<LocalCollectionInstallerTests>(helper)
{
    private readonly CountingAdvancedInstallerHandler _manualInstaller = new();
    private readonly ScriptedGuidedInstallerState _guidedInstaller = new();

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddSingleton<IAdvancedInstallerHandler>(_manualInstaller)
            .AddTransient<IGuidedInstaller>(_ => _guidedInstaller.Create());
    }

    private OfflineCollections Offline => new(ServiceProvider, Connection, LibraryService, TemporaryFileManager);

    private LocalCollectionInstaller Installer => new(Connection, LibraryService, LoadoutManager, FileSystem);

    private async Task<LibraryItem.ReadOnly> CreateModArchive()
    {
        var (path, _) = await Offline.CreateMod(TemporaryFileManager.CreateFolder().Path, 1, ModShape.Plain);
        var archive = await RegisterLocalArchive(path);
        return archive.AsLibraryFile().AsLibraryItem();
    }

    [Fact]
    public async Task CreateLocalCollection_CreatesEditableCollectionAndRefusesDuplicateName()
    {
        var loadout = await CreateLoadout();

        var created = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "Custom Collection");

        created.IsReadOnly.Should().BeFalse();
        created.AsLoadoutItemGroup().AsLoadoutItem().Name.Should().Be("Custom Collection");

        var act = async () => await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "custom collection");
        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
    }

    [Fact]
    public async Task FindLocalCollection_MatchesNameOrIdAndRefusesReadOnlyOrMissing()
    {
        var loadout = await CreateLoadout();
        var editable = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "Editable");

        using var tx = Connection.BeginTransaction();
        var readOnlyGroup = new CollectionGroup.New(tx, out var roId)
        {
            IsReadOnly = true,
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, roId)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, roId)
                {
                    Name = "Locked",
                    LoadoutId = loadout,
                },
            },
        };
        var result = await tx.Commit();
        var locked = result.Remap(readOnlyGroup);

        LocalCollectionInstaller.FindLocalCollection(Connection.Db, loadout, "Editable").Id.Should().Be(editable.Id);
        LocalCollectionInstaller.FindLocalCollection(Connection.Db, loadout, editable.Id.ToString()).Id.Should().Be(editable.Id);

        var missingAct = () => LocalCollectionInstaller.FindLocalCollection(Connection.Db, loadout, "DoesNotExist");
        missingAct.Should().Throw<LoadoutVerbRefusedException>();

        var lockedAct = () => LocalCollectionInstaller.FindLocalCollection(Connection.Db, loadout, locked.AsLoadoutItemGroup().AsLoadoutItem().Name);
        lockedAct.Should().Throw<LoadoutVerbRefusedException>();
    }

    [Fact]
    public async Task InstallOne_FromLibraryItem_PlacesModInTargetCollectionAndAppliesNameOverride()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "Target");
        var item = await CreateModArchive();
        var entry = new LocalCollectionInstallEntry(item.Id.ToString(), null, "Renamed Mod", null);

        var installed = await Installer.InstallOneAsync(entry, Loadout.Load(Connection.Db, loadout), collection.CollectionGroupId, unattended: true, CancellationToken.None);

        installed.AsLoadoutItem().ParentId.Value.Should().Be(collection.Id);
        installed.AsLoadoutItem().Name.Should().Be("Renamed Mod");
        var linked = LibraryLinkedLoadoutItem.Load(Connection.Db, installed.Id);
        linked.IsValid().Should().BeTrue();
        linked.LibraryItemId.Should().Be(item.LibraryItemId);
    }

    [Fact]
    public async Task InstallOne_FomodWithPresetChoices_InstallsChosenFilesIntoTargetCollection()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "FomodTarget");
        var archive = await RegisterLocalArchive(FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("TestCasesPacked/ComplexInstaller.fomod"));
        var item = archive.AsLibraryFile().AsLibraryItem();
        FomodOption[] choices =
        [
            new FomodOption
            {
                name = "Step 1",
                groups =
                [
                    new FomodGroup
                    {
                        name = "Group 1",
                        choices = [new FomodChoice { name = "Step 1 Group 1 Plugin 1", idx = 0 }],
                    },
                ],
            },
            new FomodOption
            {
                name = "Step 2",
                groups =
                [
                    new FomodGroup
                    {
                        name = "Group 1",
                        choices = [new FomodChoice { name = "Step 2 Group 1 Plugin 1", idx = 0 }],
                    },
                ],
            },
        ];
        var entry = new LocalCollectionInstallEntry(item.Id.ToString(), null, "Complex Preset", choices);

        var installed = await Installer.InstallOneAsync(entry, Loadout.Load(Connection.Db, loadout), collection.CollectionGroupId, unattended: true, CancellationToken.None);

        installed.AsLoadoutItem().ParentId.Value.Should().Be(collection.Id);
        installed.AsLoadoutItem().Name.Should().Be("Complex Preset");
        var files = installed.Children.OfTypeLoadoutItemWithTargetPath().Select(f => f.TargetPath.Item3.FileName).ToArray();
        files.Should().Contain("g1p1f1.out.esp");
        files.Should().Contain("g2p1f1.out.esp");
        files.Should().NotContain("g1p2f1.out.esp");
        _guidedInstaller.Prompts.SelectMany(p => p.Steps).Should().BeEmpty();
        _manualInstaller.Calls.Should().Be(0);
    }

    [Fact]
    public async Task InstallOne_FomodWithPresetChoices_ConcurrentInstallsIntoSameCollection_ReturnDistinctGroups()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "ConcurrentFomodTarget");
        var archive = await RegisterLocalArchive(FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("TestCasesPacked/ComplexInstaller.fomod"));
        var item = archive.AsLibraryFile().AsLibraryItem();
        FomodOption[] choices =
        [
            new FomodOption
            {
                name = "Step 1",
                groups =
                [
                    new FomodGroup
                    {
                        name = "Group 1",
                        choices = [new FomodChoice { name = "Step 1 Group 1 Plugin 1", idx = 0 }],
                    },
                ],
            },
            new FomodOption
            {
                name = "Step 2",
                groups =
                [
                    new FomodGroup
                    {
                        name = "Group 1",
                        choices = [new FomodChoice { name = "Step 2 Group 1 Plugin 1", idx = 0 }],
                    },
                ],
            },
        ];

        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;
        var committedCount = 0;

        var synchronizingLoadoutManager = Substitute.For<ILoadoutManager>();
        synchronizingLoadoutManager
            .InstallItemWrapper(Arg.Any<LoadoutId>(), Arg.Any<Func<ITransaction, Task<LoadoutItemGroupId>>>())
            .Returns(async call =>
            {
                if (Interlocked.Increment(ref enteredCount) == 2)
                    bothEntered.TrySetResult();
                await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

                var committed = await LoadoutManager.InstallItemWrapper(
                    call.Arg<LoadoutId>(),
                    call.Arg<Func<ITransaction, Task<LoadoutItemGroupId>>>());

                if (Interlocked.Increment(ref committedCount) == 2)
                    bothCommitted.TrySetResult();
                await bothCommitted.Task.WaitAsync(TimeSpan.FromSeconds(30));

                return committed;
            });

        var concurrentInstaller = new LocalCollectionInstaller(Connection, LibraryService, synchronizingLoadoutManager, FileSystem);
        var currentLoadout = Loadout.Load(Connection.Db, loadout);
        var first = concurrentInstaller.InstallOneAsync(
            new LocalCollectionInstallEntry(item.Id.ToString(), null, "Preset A", choices),
            currentLoadout,
            collection.CollectionGroupId,
            unattended: true,
            CancellationToken.None);
        var second = concurrentInstaller.InstallOneAsync(
            new LocalCollectionInstallEntry(item.Id.ToString(), null, "Preset B", choices),
            currentLoadout,
            collection.CollectionGroupId,
            unattended: true,
            CancellationToken.None);

        var installed = await Task.WhenAll(first, second);

        installed[0].IsValid().Should().BeTrue();
        installed[1].IsValid().Should().BeTrue();
        installed[0].Id.Should().NotBe(installed[1].Id);
        installed.Select(g => g.AsLoadoutItem().Name).Should().Equal("Preset A", "Preset B");
        installed.Should().OnlyContain(g => g.Children.OfTypeLoadoutItemWithTargetPath().Any());
    }

    [Fact]
    public async Task InstallOne_FomodWithInvalidPresetChoices_Unattended_ThrowsAndCommitsNoGroup()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "InvalidFomodTarget");
        var archive = await RegisterLocalArchive(FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("TestCasesPacked/ComplexInstaller.fomod"));
        var item = archive.AsLibraryFile().AsLibraryItem();
        FomodOption[] choices =
        [
            new FomodOption
            {
                name = "Step 1",
                groups =
                [
                    new FomodGroup
                    {
                        name = "Group 1",
                        choices = [new FomodChoice { name = "No Such Option", idx = 0 }],
                    },
                ],
            },
        ];
        var entry = new LocalCollectionInstallEntry(item.Id.ToString(), null, "Bad Preset", choices);

        var act = async () => await Installer.InstallOneAsync(entry, Loadout.Load(Connection.Db, loadout), collection.CollectionGroupId, unattended: true, CancellationToken.None);

        await act.Should().ThrowAsync<ReviewRequiredException>();
        CollectionGroup.Load(Connection.Db, collection.CollectionGroupId).AsLoadoutItemGroup().Children.Should().BeEmpty();
    }

    [Fact]
    public async Task InstallBatch_ContinueOnError_InstallsValidItemsAndReportsFailures()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "BatchTarget");
        var validItem = await CreateModArchive();
        var entries = new[]
        {
            new LocalCollectionInstallEntry(validItem.Id.ToString(), null, "Good Mod", null),
            new LocalCollectionInstallEntry("EId:0000000000DEAD", null, "Missing Mod", null),
        };

        var outcomes = await Installer.InstallBatchAsync(entries, Loadout.Load(Connection.Db, loadout), collection.CollectionGroupId, unattended: true, continueOnError: true, onProgress: null, CancellationToken.None);

        outcomes.Should().HaveCount(2);
        outcomes[0].Error.Should().BeNull();
        outcomes[0].GroupName.Should().Be("Good Mod");
        outcomes[0].GroupId.Should().NotBeNullOrEmpty();
        outcomes[1].Error.Should().NotBeNullOrEmpty();
        outcomes[1].GroupId.Should().BeNull();
    }

    [Fact]
    public async Task InstallOne_RelativeFilePath_ThrowsLoadoutVerbRefusedException()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "RelativeTarget");
        var entry = new LocalCollectionInstallEntry(null, "relative/path/mod.zip", null, null);

        var act = async () => await Installer.InstallOneAsync(entry, Loadout.Load(Connection.Db, loadout), collection.CollectionGroupId, unattended: true, CancellationToken.None);

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
    }

    [Fact]
    public async Task InstallOne_MissingFilePath_ThrowsLoadoutVerbRefusedException()
    {
        var loadout = await CreateLoadout();
        var collection = await LocalCollectionInstaller.CreateLocalCollectionAsync(Connection, loadout, "MissingTarget");
        var missingPath = TemporaryFileManager.CreateFolder().Path.Combine("does-not-exist.zip");
        var entry = new LocalCollectionInstallEntry(null, missingPath.ToString(), null, null);

        var act = async () => await Installer.InstallOneAsync(entry, Loadout.Load(Connection.Db, loadout), collection.CollectionGroupId, unattended: true, CancellationToken.None);

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
    }
}
