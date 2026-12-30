using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.MountAndBlade2Bannerlord.Diagnostics;
using SilverModManager.Games.MountAndBlade2Bannerlord.Models;
using SilverModManager.Games.TestFramework;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.StandardGameLocators.TestHelpers;

namespace SilverModManager.Games.MountAndBlade2Bannerlord.Tests;

public class BannerlordDiagnosticEmitterTests(ITestOutputHelper helper) : AIsolatedGameTest<BannerlordDiagnosticEmitterTests, Bannerlord>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddMountAndBlade2Bannerlord()
            .AddUniversalGameLocator<Bannerlord>(new Version("1.0"));
    }

    [Fact]
    public async Task EnabledModuleDeclaringDisabledModuleIncompatible_EmitsNoIncompatibleDiagnostic()
    {
        var loadout = await CreateLoadout();

        await AddModuleAsync(loadout, "ModA", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod A" />
                <Id value="ModA" />
                <Version value="v1.0.0" />
                <DependedModuleMetadatas>
                    <DependedModuleMetadata id="ModB" incompatible="true" />
                </DependedModuleMetadatas>
            </Module>
            """);

        var modBId = await AddModuleAsync(loadout, "ModB", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod B" />
                <Id value="ModB" />
                <Version value="v1.0.0" />
            </Module>
            """);

        await DisableItem(modBId);

        var diagnostics = await DiagnoseAsync(loadout);

        diagnostics.Should().NotContain(d => d is Diagnostic<Diagnostics.Diagnostics.ModIncompatibleMessageData>);
        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task EnabledModuleDeclaringEnabledModuleIncompatible_EmitsIncompatibleDiagnostic()
    {
        var loadout = await CreateLoadout();

        await AddModuleAsync(loadout, "ModA", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod A" />
                <Id value="ModA" />
                <Version value="v1.0.0" />
                <DependedModuleMetadatas>
                    <DependedModuleMetadata id="ModB" incompatible="true" />
                </DependedModuleMetadatas>
            </Module>
            """);

        await AddModuleAsync(loadout, "ModB", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod B" />
                <Id value="ModB" />
                <Version value="v1.0.0" />
            </Module>
            """);

        var diagnostics = await DiagnoseAsync(loadout);

        var messageData = diagnostics.Should().ContainSingle()
            .Which.Should().BeOfType<Diagnostic<Diagnostics.Diagnostics.ModIncompatibleMessageData>>()
            .Which.MessageData;
        messageData.ModId.Should().Be("ModA");
        messageData.IncompatibleId.Should().Be("ModB");
    }

    [Fact]
    public async Task EnabledModuleRequiringDisabledDependency_EmitsMissingDependencyDiagnostic()
    {
        var loadout = await CreateLoadout();

        await AddModuleAsync(loadout, "ModA", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod A" />
                <Id value="ModA" />
                <Version value="v1.0.0" />
                <DependedModules>
                    <DependedModule Id="ModC" />
                </DependedModules>
            </Module>
            """);

        var modCId = await AddModuleAsync(loadout, "ModC", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod C" />
                <Id value="ModC" />
                <Version value="v1.0.0" />
            </Module>
            """);

        await DisableItem(modCId);

        var diagnostics = await DiagnoseAsync(loadout);

        var messageData = diagnostics.Should().ContainSingle()
            .Which.Should().BeOfType<Diagnostic<Diagnostics.Diagnostics.MissingDependencyMessageData>>()
            .Which.MessageData;
        messageData.ModId.Should().Be("ModA");
        messageData.DependencyId.Should().Be("ModC");
    }

    [Fact]
    public async Task EnabledModuleRequiringDependencyInDisabledParentGroup_EmitsMissingDependencyDiagnostic()
    {
        var loadout = await CreateLoadout();

        await AddModuleAsync(loadout, "ModA", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod A" />
                <Id value="ModA" />
                <Version value="v1.0.0" />
                <DependedModules>
                    <DependedModule Id="ModC" />
                </DependedModules>
            </Module>
            """);

        LoadoutItemGroupId parentGroupId;
        using (var tx = Connection.BeginTransaction())
        {
            var tempParentGroupId = AddEmptyGroup(tx, loadout.LoadoutId, "Archive Group");
            var commitResult = await tx.Commit();
            parentGroupId = LoadoutItemGroupId.From(commitResult[tempParentGroupId]);
        }

        await AddModuleAsync(loadout, "ModC", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod C" />
                <Id value="ModC" />
                <Version value="v1.0.0" />
            </Module>
            """, parentGroup: parentGroupId);

        await DisableItem(parentGroupId);

        var diagnostics = await DiagnoseAsync(loadout);

        var messageData = diagnostics.Should().ContainSingle()
            .Which.Should().BeOfType<Diagnostic<Diagnostics.Diagnostics.MissingDependencyMessageData>>()
            .Which.MessageData;
        messageData.ModId.Should().Be("ModA");
        messageData.DependencyId.Should().Be("ModC");
    }

    [Fact]
    public async Task EnabledModuleRequiringEnabledDependencyAndBaseGameModule_EmitsNoDiagnostics()
    {
        var loadout = await CreateLoadout();

        await AddModuleAsync(loadout, "ModA", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod A" />
                <Id value="ModA" />
                <Version value="v1.0.0" />
                <DependedModules>
                    <DependedModule Id="Native" />
                    <DependedModule Id="ModC" />
                </DependedModules>
            </Module>
            """);

        await AddModuleAsync(loadout, "ModC", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod C" />
                <Id value="ModC" />
                <Version value="v1.0.0" />
            </Module>
            """);

        var diagnostics = await DiagnoseAsync(loadout);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task DisabledModuleWithMissingDependency_EmitsNoDiagnostics()
    {
        var loadout = await CreateLoadout();

        var modAId = await AddModuleAsync(loadout, "ModA", """
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
                <Name value="Mod A" />
                <Id value="ModA" />
                <Version value="v1.0.0" />
                <DependedModules>
                    <DependedModule Id="NonExistentMod" />
                </DependedModules>
            </Module>
            """);

        await DisableItem(modAId);

        var diagnostics = await DiagnoseAsync(loadout);

        diagnostics.Should().BeEmpty();
    }

    private async Task<EntityId> AddModuleAsync(
        Loadout.ReadOnly loadout,
        string folderName,
        string subModuleXml,
        LoadoutItemGroupId? parentGroup = null)
    {
        var bytes = Encoding.UTF8.GetBytes(subModuleXml);
        var hash = bytes.xxHash3();
        var identity = FileIdentity.XxHash3(hash);
        var size = Size.FromLong(bytes.Length);

        if (!await FileStore.HaveFile(identity))
        {
            await FileStore.BackupFiles([
                new ArchivedFileEntry(
                    new MemoryStreamFactory("SubModule.xml", new MemoryStream(bytes)),
                    identity,
                    size
                ),
            ]);
        }

        using var tx = Connection.BeginTransaction();

        var modGroup = new LoadoutItemGroup.New(tx, out var modGroupId)
        {
            IsGroup = true,
            LoadoutItem = parentGroup is { } parent
                ? new LoadoutItem.New(tx, modGroupId)
                {
                    Name = folderName,
                    LoadoutId = loadout,
                    ParentId = parent,
                }
                : new LoadoutItem.New(tx, modGroupId)
                {
                    Name = folderName,
                    LoadoutId = loadout,
                },
        };

        var targetPath = new GamePath(LocationId.Game, $"Modules/{folderName}/SubModule.xml");
        var loadoutFile = new LoadoutFile.New(tx, out var fileId)
        {
            Hash = hash,
            Size = size,
            LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, fileId)
            {
                TargetPath = targetPath.ToGamePathParentTuple(loadout.Id),
                LoadoutItem = new LoadoutItem.New(tx, fileId)
                {
                    Name = "SubModule.xml",
                    LoadoutId = loadout,
                    ParentId = modGroup,
                },
            },
        };

        _ = new ModuleInfoFileLoadoutFile.New(tx, fileId)
        {
            IsModuleInfoFile = true,
            LoadoutFile = loadoutFile,
        };

        var moduleItem = new BannerlordModuleLoadoutItem.New(tx, modGroupId)
        {
            ModuleInfoId = fileId,
            LoadoutItemGroup = modGroup,
        };

        var result = await tx.Commit();
        return result[moduleItem.Id];
    }

    private async Task<Diagnostic[]> DiagnoseAsync(Loadout.ReadOnly loadout)
    {
        Refresh(ref loadout);
        var emitter = Game.DiagnosticEmitters.OfType<BannerlordDiagnosticEmitter>().Single();
        return await emitter.Diagnose(loadout, TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);
    }
}
