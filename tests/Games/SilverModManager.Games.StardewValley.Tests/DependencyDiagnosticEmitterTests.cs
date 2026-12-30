using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.StardewValley.Emitters;
using SilverModManager.Games.StardewValley.Models;
using SilverModManager.Games.StardewValley.WebAPI;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.StandardGameLocators.TestHelpers;
using StardewModdingAPI;
using Xunit;

namespace SilverModManager.Games.StardewValley.Tests;

public class DependencyDiagnosticEmitterTests : ALoadoutDiagnosticEmitterTest<DependencyDiagnosticEmitterTests, StardewValley, DependencyDiagnosticEmitter>
{
    public DependencyDiagnosticEmitterTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper) { }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddStardewValley()
            .AddUniversalGameLocator<StardewValley>(new Version("1.6.14"));
    }

    private DependencyDiagnosticEmitter CreateOfflineEmitter(out List<string[]> requestedModIds)
    {
        var captured = new List<string[]>();
        requestedModIds = captured;

        var smapiWebApi = Substitute.For<ISMAPIWebApi>();
        smapiWebApi.GetModDetails(
                Arg.Any<IOSInformation>(),
                Arg.Any<ISemanticVersion>(),
                Arg.Any<ISemanticVersion>(),
                Arg.Any<string[]>())
            .Returns(callInfo =>
            {
                captured.Add(callInfo.ArgAt<string[]>(3));
                return Task.FromResult<IReadOnlyDictionary<string, SMAPIWebApiMod>>(
                    new Dictionary<string, SMAPIWebApiMod>(StringComparer.OrdinalIgnoreCase));
            });

        return new DependencyDiagnosticEmitter(
            ServiceProvider,
            ServiceProvider.GetRequiredService<ILogger<DependencyDiagnosticEmitter>>(),
            smapiWebApi,
            ServiceProvider.GetRequiredService<IOSInformation>()
        );
    }

    private async Task<SMAPILoadoutItem.ReadOnly> AddSMAPI(LoadoutId loadoutId, string? version = "4.1.10")
    {
        using var tx = Connection.BeginTransaction();
        var smapi = new SMAPILoadoutItem.New(tx, out var smapiId)
        {
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, smapiId)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, smapiId)
                {
                    Name = "SMAPI",
                    LoadoutId = loadoutId,
                },
            },
        };

        if (version is not null)
        {
            smapi.Version = version;
        }

        var result = await tx.Commit();
        return result.Remap(smapi);
    }

    private async Task<LoadoutItemGroup.ReadOnly> AddSMAPIMod(LoadoutId loadoutId, string modName, string manifestJson)
    {
        var bytes = Encoding.UTF8.GetBytes(manifestJson);
        var hash = bytes.xxHash3();
        var size = Size.FromLong(bytes.Length);
        var identity = FileIdentity.XxHash3(hash);

        if (!await FileStore.HaveFile(identity))
        {
            await FileStore.BackupFiles([
                new ArchivedFileEntry(
                    new MemoryStreamFactory("manifest.json", new MemoryStream(bytes)),
                    identity,
                    size
                ),
            ]);
        }

        using var tx = Connection.BeginTransaction();
        var group = new LoadoutItemGroup.New(tx, out var groupId)
        {
            IsGroup = true,
            LoadoutItem = new LoadoutItem.New(tx, groupId)
            {
                Name = modName,
                LoadoutId = loadoutId,
            },
        };

        var targetPath = new GamePath(LocationId.Game, Constants.ModsFolder.Join(modName).Join(Constants.ManifestFile));
        _ = new SMAPIManifestLoadoutFile.New(tx, out var fileId)
        {
            IsManifestFile = true,
            LoadoutFile = new LoadoutFile.New(tx, fileId)
            {
                Hash = hash,
                Size = size,
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, fileId)
                {
                    TargetPath = targetPath.ToGamePathParentTuple(loadoutId),
                    LoadoutItem = new LoadoutItem.New(tx, fileId)
                    {
                        Name = Constants.ManifestFile,
                        LoadoutId = loadoutId,
                        ParentId = groupId,
                    },
                },
            },
        };

        var result = await tx.Commit();
        return result.Remap(group);
    }

    [Fact]
    public async Task Test_RequiredDependencyIsOutdated_CaseInsensitiveUniqueId()
    {
        var loadout = await CreateLoadout();
        await AddSMAPI(loadout.LoadoutId);

        var dependencyMod = await AddSMAPIMod(loadout.LoadoutId, "FooBar", """
            {
                "Name": "Foo Bar",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Foo.Bar"
            }
            """);

        var dependentMod = await AddSMAPIMod(loadout.LoadoutId, "DependentMod", """
            {
                "Name": "Dependent Mod",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.Dependent",
                "Dependencies": [
                    {
                        "UniqueID": "foo.bar",
                        "MinimumVersion": "2.0.0",
                        "IsRequired": true
                    }
                ]
            }
            """);

        var emitter = CreateOfflineEmitter(out _);
        var diagnostics = await emitter.Diagnose(Refresh(loadout), TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);

        var diagnostic = diagnostics.Should().ContainSingle(
            because: "UniqueID matching for outdated dependencies must be case-insensitive").Which;
        var messageData = diagnostic.Should()
            .BeOfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>()
            .Which.MessageData;

        messageData.CurrentVersion.Should().Be("1.0.0");
        messageData.MinimumVersion.Should().Be("2.0.0");
        messageData.Dependency.ResolveData(ServiceProvider, Connection).LoadoutItemGroupId
            .Should().Be(dependencyMod.LoadoutItemGroupId);
        messageData.Dependent.ResolveData(ServiceProvider, Connection).LoadoutItemGroupId
            .Should().Be(dependentMod.LoadoutItemGroupId);
    }

    [Fact]
    public async Task Test_RequiredDependencyIsOutdated_ContentPackFor_CaseInsensitiveUniqueId()
    {
        var loadout = await CreateLoadout();
        await AddSMAPI(loadout.LoadoutId);

        var frameworkMod = await AddSMAPIMod(loadout.LoadoutId, "FooBar", """
            {
                "Name": "Foo Bar",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Foo.Bar"
            }
            """);

        var contentPackMod = await AddSMAPIMod(loadout.LoadoutId, "ContentPackMod", """
            {
                "Name": "Content Pack Mod",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.ContentPack",
                "ContentPackFor": {
                    "UniqueID": "foo.bar",
                    "MinimumVersion": "2.0.0"
                }
            }
            """);

        var emitter = CreateOfflineEmitter(out _);
        var diagnostics = await emitter.Diagnose(Refresh(loadout), TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);

        var messageData = diagnostics.Should().ContainSingle()
            .Which.Should().BeOfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>()
            .Which.MessageData;

        messageData.CurrentVersion.Should().Be("1.0.0");
        messageData.MinimumVersion.Should().Be("2.0.0");
        messageData.Dependency.ResolveData(ServiceProvider, Connection).LoadoutItemGroupId
            .Should().Be(frameworkMod.LoadoutItemGroupId);
        messageData.Dependent.ResolveData(ServiceProvider, Connection).LoadoutItemGroupId
            .Should().Be(contentPackMod.LoadoutItemGroupId);
    }

    [Fact]
    public async Task Test_RequiredDependencyIsOutdated_DuplicateUniqueIdDifferentCasing_UsesWinningVersion()
    {
        var loadout = await CreateLoadout();
        await AddSMAPI(loadout.LoadoutId);

        await AddSMAPIMod(loadout.LoadoutId, "FooBarOld", """
            {
                "Name": "Foo Bar Old",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Foo.Bar"
            }
            """);

        var newerDependencyMod = await AddSMAPIMod(loadout.LoadoutId, "FooBarNew", """
            {
                "Name": "Foo Bar New",
                "Author": "Test",
                "Version": "1.5.0",
                "UniqueID": "foo.bar"
            }
            """);

        await AddSMAPIMod(loadout.LoadoutId, "DependentMod", """
            {
                "Name": "Dependent Mod",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.Dependent",
                "Dependencies": [
                    {
                        "UniqueID": "FOO.BAR",
                        "MinimumVersion": "2.0.0",
                        "IsRequired": true
                    }
                ]
            }
            """);

        var emitter = CreateOfflineEmitter(out _);
        var diagnostics = await emitter.Diagnose(Refresh(loadout), TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);

        var messageData = diagnostics.Should().ContainSingle()
            .Which.Should().BeOfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>()
            .Which.MessageData;

        messageData.CurrentVersion.Should().Be("1.5.0");
        messageData.MinimumVersion.Should().Be("2.0.0");
        messageData.Dependency.ResolveData(ServiceProvider, Connection).LoadoutItemGroupId
            .Should().Be(newerDependencyMod.LoadoutItemGroupId);
    }

    [Fact]
    public async Task Test_MissingDependencies_DeduplicatesSmapiIdsCaseInsensitively()
    {
        var loadout = await CreateLoadout();
        await AddSMAPI(loadout.LoadoutId);

        await AddSMAPIMod(loadout.LoadoutId, "ModA", """
            {
                "Name": "Mod A",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.ModA",
                "Dependencies": [
                    {
                        "UniqueID": "Missing.Mod",
                        "IsRequired": true
                    }
                ]
            }
            """);

        await AddSMAPIMod(loadout.LoadoutId, "ModB", """
            {
                "Name": "Mod B",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.ModB",
                "Dependencies": [
                    {
                        "UniqueID": "missing.mod",
                        "IsRequired": true
                    }
                ]
            }
            """);

        var emitter = CreateOfflineEmitter(out var requestedModIds);
        var diagnostics = await emitter.Diagnose(Refresh(loadout), TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);

        diagnostics.Should().HaveCount(2)
            .And.AllBeOfType<Diagnostic<Diagnostics.MissingRequiredDependencyMessageData>>();
        requestedModIds.Where(ids => ids.Length > 0).Should().ContainSingle()
            .Which.Should().HaveCount(1, because: "duplicate missing dependency IDs differing only by casing should be deduplicated before querying the SMAPI API");
    }

    [Fact]
    public async Task Test_OutdatedDependencies_DeduplicatesSmapiIdsCaseInsensitively()
    {
        var loadout = await CreateLoadout();
        await AddSMAPI(loadout.LoadoutId);

        await AddSMAPIMod(loadout.LoadoutId, "FooBar", """
            {
                "Name": "Foo Bar",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Foo.Bar"
            }
            """);

        await AddSMAPIMod(loadout.LoadoutId, "ModA", """
            {
                "Name": "Mod A",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.ModA",
                "Dependencies": [
                    {
                        "UniqueID": "foo.bar",
                        "MinimumVersion": "2.0.0",
                        "IsRequired": true
                    }
                ]
            }
            """);

        await AddSMAPIMod(loadout.LoadoutId, "ModB", """
            {
                "Name": "Mod B",
                "Author": "Test",
                "Version": "1.0.0",
                "UniqueID": "Test.ModB",
                "Dependencies": [
                    {
                        "UniqueID": "FOO.BAR",
                        "MinimumVersion": "2.0.0",
                        "IsRequired": true
                    }
                ]
            }
            """);

        var emitter = CreateOfflineEmitter(out var requestedModIds);
        var diagnostics = await emitter.Diagnose(Refresh(loadout), TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);

        diagnostics.Should().HaveCount(2)
            .And.AllBeOfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>();
        requestedModIds.Where(ids => ids.Length > 0).Should().ContainSingle()
            .Which.Should().HaveCount(1, because: "duplicate outdated dependency IDs differing only by casing should be deduplicated before querying the SMAPI API");
    }

    [Fact]
    [Trait("RequiresNetworking", "True")]
    [Trait("RequiresApiKey", "True")]
    public async Task Test_MissingRequiredDependency()
    {
        ApiKeyTestHelper.RequireApiKey();
        var loadout = await CreateLoadout();

        // SMAPI 4.1.10 (https://www.nexusmods.com/stardewvalley/mods/2400?tab=files)
        await InstallModFromNexusMods(loadout, ModId.From(2400), FileId.From(119630));

        // Farm Type Manager 1.24.0 (https://www.nexusmods.com/stardewvalley/mods/3231?tab=files)
        var farmTypeManager = await InstallModFromNexusMods(loadout, ModId.From(3231), FileId.From(117244));

        var diagnostic = await GetSingleDiagnostic(loadout);
        var missingRequiredDependencyMessageData = diagnostic.Should().BeOfType<Diagnostic<Diagnostics.MissingRequiredDependencyMessageData>>(because: "Content Patcher is required for Farm Type Manager").Which.MessageData;

        missingRequiredDependencyMessageData.MissingDependencyModId.Should().Be("Pathoschild.ContentPatcher", because: "Farm Type Manager requires Content Patcher");

        var dependent = missingRequiredDependencyMessageData.SMAPIMod.ResolveData(ServiceProvider, Connection);
        dependent.LoadoutItemGroupId.Should().Be(farmTypeManager.LoadoutItemGroupId, because: "Farm Type Manager is the dependent");

        // Content Patcher 2.5.3 (https://www.nexusmods.com/stardewvalley/mods/1915?tab=files)
        await InstallModFromNexusMods(loadout, ModId.From(1915), FileId.From(124659));

        await ShouldHaveNoDiagnostics(loadout, because: "The required dependency Content Patcher has been installed");

        await VerifyDiagnostic(diagnostic);
    }

    [Fact]
    [Trait("RequiresNetworking", "True")]
    [Trait("RequiresApiKey", "True")]
    public async Task Test_DisabledRequiredDependencyMessageData()
    {
        ApiKeyTestHelper.RequireApiKey();
        var loadout = await CreateLoadout();

        // SMAPI 4.1.10 (https://www.nexusmods.com/stardewvalley/mods/2400?tab=files)
        await InstallModFromNexusMods(loadout, ModId.From(2400), FileId.From(119630));

        // Farm Type Manager 1.24.0 (https://www.nexusmods.com/stardewvalley/mods/3231?tab=files)
        var farmTypeManager = await InstallModFromNexusMods(loadout, ModId.From(3231), FileId.From(117244));

        // Content Patcher 2.5.3 (https://www.nexusmods.com/stardewvalley/mods/1915?tab=files)
        var contentPatcher = await InstallModFromNexusMods(loadout, ModId.From(1915), FileId.From(124659));

        await ShouldHaveNoDiagnostics(loadout, because: "All required dependencies are installed and enabled");

        await DisableItem(contentPatcher);

        var diagnostic = await GetSingleDiagnostic(loadout);
        var disabledRequiredDependencyMessageData = diagnostic.Should().BeOfType<Diagnostic<Diagnostics.DisabledRequiredDependencyMessageData>>(because: "Content Patcher is disabled and required by Farm Type Manager").Which.MessageData;

        var dependency = disabledRequiredDependencyMessageData.Dependency.ResolveData(ServiceProvider, Connection);
        var dependent = disabledRequiredDependencyMessageData.SMAPIMod.ResolveData(ServiceProvider, Connection);

        dependency.LoadoutItemGroupId.Should().Be(contentPatcher.LoadoutItemGroupId, because: "Content Patcher is the dependency");
        dependent.LoadoutItemGroupId.Should().Be(farmTypeManager.LoadoutItemGroupId, because: "Farm Type Manager is the dependent");
        
        await VerifyDiagnostic(diagnostic);
    }

    [Fact]
    [Trait("RequiresNetworking", "True")]
    [Trait("RequiresApiKey", "True")]
    public async Task Test_DisabledRequiredDependency_Collections()
    {
        ApiKeyTestHelper.RequireApiKey();
        var loadout = await CreateLoadout();
        
        var collectionA = (await CreateCollection(loadout, "Collection A")).AsLoadoutItemGroup().LoadoutItemGroupId;
        var collectionB = (await CreateCollection(loadout, "Collection B")).AsLoadoutItemGroup().LoadoutItemGroupId;
        
        // SMAPI 4.1.10 (https://www.nexusmods.com/stardewvalley/mods/2400?tab=files)
        await InstallModFromNexusMods(loadout, ModId.From(2400), FileId.From(119630), parent: collectionA);
        
        // Farm Type Manager 1.24.0 (https://www.nexusmods.com/stardewvalley/mods/3231?tab=files)
        var farmTypeManager = await InstallModFromNexusMods(loadout, ModId.From(3231), FileId.From(117244), parent: collectionA);
        
        // Content Patcher 2.5.3 (https://www.nexusmods.com/stardewvalley/mods/1915?tab=files)
        var contentPatcherCollectionB = await InstallModFromNexusMods(loadout, ModId.From(1915), FileId.From(124659), parent: collectionB);
        
        await ShouldHaveNoDiagnostics(loadout, because: "All required dependencies are installed and enabled");
        
        await DisableItem(collectionB);
        
        var diagnostic = await GetSingleDiagnostic(loadout);
        var disabledRequiredDependencyMessageData = diagnostic.Should().BeOfType<Diagnostic<Diagnostics.DisabledRequiredDependencyMessageData>>(because: "Content Patcher is inside disabled collection and required by Farm Type Manager").Which.MessageData;
        
        var dependency = disabledRequiredDependencyMessageData.Dependency.ResolveData(ServiceProvider, Connection);
        var dependent = disabledRequiredDependencyMessageData.SMAPIMod.ResolveData(ServiceProvider, Connection);

        dependency.LoadoutItemGroupId.Should().Be(contentPatcherCollectionB.LoadoutItemGroupId, because: "Content Patcher is the dependency");
        dependent.LoadoutItemGroupId.Should().Be(farmTypeManager.LoadoutItemGroupId, because: "Farm Type Manager is the dependent");
        
        // Add a copy in another collection
        // Content Patcher 2.5.3 (https://www.nexusmods.com/stardewvalley/mods/1915?tab=files)
        var contentPatcherCollectionA = await InstallModFromNexusMods(loadout, ModId.From(1915), FileId.From(124659), parent: collectionA);
        
        await ShouldHaveNoDiagnostics(loadout, because: "The dependency ContentPatcher in collectionA is enabled");
        
        await DisableItem(contentPatcherCollectionA);
        
        var diagnostic2 = await GetSingleDiagnostic(loadout);
        diagnostic2.Should().BeOfType<Diagnostic<Diagnostics.DisabledRequiredDependencyMessageData>>(because: "Both content patcher mods are disabled and required by Farm Type Manager");

        await VerifyDiagnostic(diagnostic);
    }

    [Fact]
    [Trait("RequiresNetworking", "True")]
    [Trait("RequiresApiKey", "True")]
    public async Task Test_RequiredDependencyIsOutdated()
    {
        ApiKeyTestHelper.RequireApiKey();
        var loadout = await CreateLoadout();

        // SMAPI 4.1.10 (https://www.nexusmods.com/stardewvalley/mods/2400?tab=files)
        await InstallModFromNexusMods(loadout, ModId.From(2400), FileId.From(119630));

        // Farm Type Manager 1.24.0 (https://www.nexusmods.com/stardewvalley/mods/3231?tab=files)
        var farmTypeManager = await InstallModFromNexusMods(loadout, ModId.From(3231), FileId.From(117244));

        // Content Patcher 1.30.4 (https://www.nexusmods.com/stardewvalley/mods/1915?tab=files)
        var contentPatcher = await InstallModFromNexusMods(loadout, ModId.From(1915), FileId.From(78987));

        var diagnostic = await GetSingleDiagnostic(loadout);
        var requiredDependencyIsOutdatedMessageData = diagnostic.Should().BeOfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>(because: "Content Patcher is outdated and required by Farm Type Manager").Which.MessageData;

        requiredDependencyIsOutdatedMessageData.CurrentVersion.Should().Be("1.30.4", because: "Content Patcher 1.30.4 was installed");
        requiredDependencyIsOutdatedMessageData.MinimumVersion.Should().Be("2.0.0", because: "Farm Type Manager 1.24.0 requires at least version 2.0.0 of Content Patcher");

        var dependency = requiredDependencyIsOutdatedMessageData.Dependency.ResolveData(ServiceProvider, Connection);
        var dependent = requiredDependencyIsOutdatedMessageData.Dependent.ResolveData(ServiceProvider, Connection);

        dependency.LoadoutItemGroupId.Should().Be(contentPatcher.LoadoutItemGroupId, because: "Content Patcher is the dependency");
        dependent.LoadoutItemGroupId.Should().Be(farmTypeManager.LoadoutItemGroupId, because: "Farm Type Manager is the dependent");

        // Test disabled cases
        await DisableItem(farmTypeManager);
        
        (await GetAllDiagnostics(loadout)).OfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>()
            .Should().BeEmpty(because: "The dependant Farm Type Manager is disabled");
        
        await EnableItem(farmTypeManager);
        await DisableItem(contentPatcher);
        
        (await GetAllDiagnostics(loadout)).OfType<Diagnostic<Diagnostics.RequiredDependencyIsOutdatedMessageData>>()
            .Should().BeEmpty(because: "The outdated dependency Content Patcher is disabled");
        
        await VerifyDiagnostic(diagnostic);
    }
    
}
