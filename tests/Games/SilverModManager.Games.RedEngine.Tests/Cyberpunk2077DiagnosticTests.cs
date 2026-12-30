using System.Text;
using SilverModManager.Sdk.Hashes;
using FluentAssertions;
using SilverModManager.Abstractions.Diagnostics;

using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.RedEngine.Cyberpunk2077;
using SilverModManager.Games.RedEngine.Cyberpunk2077.Emitters;
using SilverModManager.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Loadouts;
using Xunit;

namespace SilverModManager.Games.RedEngine.Tests;

public class Cyberpunk2077DiagnosticTests(ITestOutputHelper outputHelper) : ACyberpunkIsolatedGameTest<Cyberpunk2077DiagnosticTests>(outputHelper)
{
    public static string TemplateData(string diagnosticType) =>
        diagnosticType switch
        {
            "Virtual Atelier" => "\n\nprotected cb func RegisterMyStore(event: ref<VirtualShopRegistration>) -> Bool {\n\n",
            "Codeware" => "extends ScriptableService {\n\n",
            _ => "NO DATA",
        };

    /// <summary>
    /// Wrap the types in a theory data source.
    /// </summary>
    public static IEnumerable<object[]> PathBasedDiagnosticArgs 
        => PatternDefinitions.Definitions.Select(t => new object[] { t.DependencyName });

    [Fact]
    public async Task CyberpunkDeclaresTheWineDllOverridesItsHealthCheckAsksFor()
    {
        var loadout = await CreateLoadout();

        var requirements = Game.Should().BeAssignableTo<IWineDllOverrideRequirements>().Subject;

        requirements.RequiredWineDllOverrides(loadout).Select(o => o.ToString())
            .Should().Equal("winmm=n,b", "version=n,b");
    }

    [Fact]
    public void CyberpunkGameExposesPatternBasedDiagnostics()
    {
        Game.DiagnosticEmitters.Should().ContainSingle(e => e.GetType() == typeof(PatternBasedDependencyEmitter));
    }

    [Theory]
    [MemberData(nameof(PathBasedDiagnosticArgs))]
    public async Task PathBasedDiagnosticEmittersLookAtTheCorrectPaths(string diagnosticName)
    {
        PatternDefinitions.Definitions.Should()
            .ContainSingle(p => p.DependencyName == diagnosticName, "The pattern definitions should contain the diagnostic name");
        
        var pattern = PatternDefinitions.Definitions.First(t => t.DependencyName == diagnosticName);
        
        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().FirstOrDefault();
        emitter.Should().NotBeNull();

        var loadout = await CreateLoadout();
        
        // Install the dependant but not the dependency
        {
            var filesToBackup = new List<ArchivedFileEntry>();
            using var tx = Connection.BeginTransaction();
            var pluginMod = AddEmptyGroup(tx, loadout, "PluginMod");
            foreach (var searchPattern in pattern.DependantSearchPatterns)
            {
                var relativePath = searchPattern.Path.Path.Join("testFile").WithExtension(searchPattern.Extension);
                var gamePath = new GamePath(searchPattern.Path.LocationId, relativePath);
                var content = TemplateData(pattern.DependencyName);
                var contentArray = Encoding.UTF8.GetBytes(content);
                AddFile(tx, loadout, pluginMod, gamePath, content);
                filesToBackup.Add(new ArchivedFileEntry(new MemoryStreamFactory(gamePath.FileName, new MemoryStream(contentArray)),
                    FileIdentity.XxHash3(contentArray.xxHash3()),
                    Size.FromLong(contentArray.Length)));
                    
                AddFile(tx, loadout, pluginMod, gamePath);
            }

            await FileStore.BackupFiles(filesToBackup);
            await tx.Commit();
        }
        
        Refresh(ref loadout);

        (await HasMatchingDiagnostics(loadout)).Should().BeTrue();
        
        // Install the dependency and the diagnostic should disappear
        {
            using var tx = Connection.BeginTransaction();
            var dependencyMod = AddEmptyGroup(tx, loadout, "DependencyMod");
            foreach (var dependencyPath in pattern.DependencyPaths)
            {
                var gamePath = new GamePath(dependencyPath.LocationId, dependencyPath.Path);
                AddFile(tx, loadout, dependencyMod, gamePath);
            }
            await tx.Commit();
        }
        
        Refresh(ref loadout);

        (await HasMatchingDiagnostics(loadout)).Should().BeFalse();

        // Disable the dependency and the diagnostic should reappear
        {
            var dependencyMod = LoadoutItemGroup.Load(Connection.Db, LoadoutItem.FindByLoadout(loadout.Db, loadout).First(m => m.Name == "DependencyMod").Id);
            using var tx = Connection.BeginTransaction();
            tx.Add(dependencyMod, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }
        
        Refresh(ref loadout);
        
        (await HasMatchingDiagnostics(loadout)).Should().BeTrue();

        return;

        async Task<bool> HasMatchingDiagnostics(Loadout.ReadOnly loadout)
        {
            var found = await emitter
                .Diagnose(loadout, CancellationToken.None)
                .ToListAsync();

            foreach (var itm in found)
            {
                string patternName = itm switch
                {
                    Diagnostic<Diagnostics.MissingModWithKnownNexusUriWithStringSegmentMessageData> urlWithSegment => urlWithSegment.MessageData.DependencyName,
                    Diagnostic<Diagnostics.DisabledGroupDependencyMessageData> disabledDependency => disabledDependency.MessageData.DependencyName,
                    Diagnostic<Diagnostics.MissingModWithKnownNexusUriMessageData> url => url.MessageData.DependencyName,
                    Diagnostic<Diagnostics.DisabledGroupDependencyWithStringSegmentMessageData> disabled => disabled.MessageData.DependencyName,
                    _ => string.Empty,
                };
                    
                if (patternName == pattern.DependencyName)
                    return true;
            }

            return false;
        }
    }

    [Fact]
    public async Task SplitDisabledDependencyReturnsDiagnosticWithoutThrowing()
    {
        var pattern = PatternDefinitions.Definitions.First(t => t.DependencyName == "Virtual Atelier");
        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().First();

        var loadout = await CreateLoadout();

        // Install a dependant mod that references Virtual Atelier (backed up in FileStore)
        {
            var filesToBackup = new List<ArchivedFileEntry>();
            using var tx = Connection.BeginTransaction();
            var pluginMod = AddEmptyGroup(tx, loadout, "AtelierShopMod");
            var searchPattern = pattern.DependantSearchPatterns[0];
            var relativePath = searchPattern.Path.Path.Join("shop").WithExtension(searchPattern.Extension);
            var gamePath = new GamePath(searchPattern.Path.LocationId, relativePath);
            var content = TemplateData(pattern.DependencyName);
            var contentArray = Encoding.UTF8.GetBytes(content);
            AddFile(tx, loadout, pluginMod, gamePath, content);
            filesToBackup.Add(new ArchivedFileEntry(
                new MemoryStreamFactory(gamePath.FileName, new MemoryStream(contentArray)),
                FileIdentity.XxHash3(contentArray.xxHash3()),
                Size.FromLong(contentArray.Length)));

            await FileStore.BackupFiles(filesToBackup);
            await tx.Commit();
        }

        Refresh(ref loadout);

        // Split Virtual Atelier's dependency paths across two groups and disable the second group
        LoadoutItemGroupId disabledGroupId;
        {
            using var tx = Connection.BeginTransaction();
            var partA = AddEmptyGroup(tx, loadout, "VirtualAtelierPartA");
            var partB = AddEmptyGroup(tx, loadout, "VirtualAtelierPartB");
            tx.Add(partB, LoadoutItem.Disabled, Null.Instance);

            AddFile(tx, loadout, partA, pattern.DependencyPaths[0]);
            AddFile(tx, loadout, partA, pattern.DependencyPaths[1]);
            AddFile(tx, loadout, partB, pattern.DependencyPaths[2]);

            var result = await tx.Commit();
            disabledGroupId = LoadoutItemGroupId.From(result[partB]);
        }

        Refresh(ref loadout);

        var diagnostics = await emitter.Diagnose(loadout, CancellationToken.None).ToListAsync();

        var disabledDiagnostic = diagnostics
            .OfType<Diagnostic<Diagnostics.DisabledGroupDependencyWithStringSegmentMessageData>>()
            .Should()
            .ContainSingle(d => d.MessageData.DependencyName == "Virtual Atelier")
            .Subject;

        disabledDiagnostic.MessageData.DependencyGroup.DataId.Should().Be(disabledGroupId);
    }

    [Fact]
    public async Task SplitDependencyWithOnlyFileDisabledEmitsDiagnosticWithoutThrowing()
    {
        var pattern = PatternDefinitions.Definitions.First(t => t.DependencyName == "Virtual Atelier");
        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().First();

        var loadout = await CreateLoadout();

        // Install a dependant mod that references Virtual Atelier
        {
            var filesToBackup = new List<ArchivedFileEntry>();
            using var tx = Connection.BeginTransaction();
            var pluginMod = AddEmptyGroup(tx, loadout, "AtelierShopMod");
            var searchPattern = pattern.DependantSearchPatterns[0];
            var relativePath = searchPattern.Path.Path.Join("shop").WithExtension(searchPattern.Extension);
            var gamePath = new GamePath(searchPattern.Path.LocationId, relativePath);
            var content = TemplateData(pattern.DependencyName);
            var contentArray = Encoding.UTF8.GetBytes(content);
            AddFile(tx, loadout, pluginMod, gamePath, content);
            filesToBackup.Add(new ArchivedFileEntry(
                new MemoryStreamFactory(gamePath.FileName, new MemoryStream(contentArray)),
                FileIdentity.XxHash3(contentArray.xxHash3()),
                Size.FromLong(contentArray.Length)));

            await FileStore.BackupFiles(filesToBackup);
            await tx.Commit();
        }

        Refresh(ref loadout);

        // Split Virtual Atelier's paths across two enabled groups and disable only the file item itself
        {
            using var tx = Connection.BeginTransaction();
            var partA = AddEmptyGroup(tx, loadout, "VirtualAtelierPartA");
            var partB = AddEmptyGroup(tx, loadout, "VirtualAtelierPartB");

            AddFile(tx, loadout, partA, pattern.DependencyPaths[0]);
            AddFile(tx, loadout, partA, pattern.DependencyPaths[1]);
            var disabledFile = AddFile(tx, loadout, partB, pattern.DependencyPaths[2]);
            tx.Add(disabledFile, LoadoutItem.Disabled, Null.Instance);

            await tx.Commit();
        }

        Refresh(ref loadout);

        var diagnostics = await emitter.Diagnose(loadout, CancellationToken.None).ToListAsync();

        diagnostics.Any(d => d switch
        {
            Diagnostic<Diagnostics.MissingModWithKnownNexusUriWithStringSegmentMessageData> missing => missing.MessageData.DependencyName == "Virtual Atelier",
            Diagnostic<Diagnostics.DisabledGroupDependencyWithStringSegmentMessageData> disabled => disabled.MessageData.DependencyName == "Virtual Atelier",
            _ => false,
        }).Should().BeTrue();
    }

    [Fact]
    public async Task DiagnosePropagatesCancellationDuringContentSearch()
    {
        var pattern = PatternDefinitions.Definitions.First(t => t.DependencyName == "Virtual Atelier");
        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().First();

        var loadout = await CreateLoadout();

        {
            var filesToBackup = new List<ArchivedFileEntry>();
            using var tx = Connection.BeginTransaction();
            var pluginMod = AddEmptyGroup(tx, loadout, "AtelierShopMod");
            var searchPattern = pattern.DependantSearchPatterns[0];
            var relativePath = searchPattern.Path.Path.Join("shop").WithExtension(searchPattern.Extension);
            var gamePath = new GamePath(searchPattern.Path.LocationId, relativePath);
            var content = TemplateData(pattern.DependencyName);
            var contentArray = Encoding.UTF8.GetBytes(content);
            AddFile(tx, loadout, pluginMod, gamePath, content);
            filesToBackup.Add(new ArchivedFileEntry(
                new MemoryStreamFactory(gamePath.FileName, new MemoryStream(contentArray)),
                FileIdentity.XxHash3(contentArray.xxHash3()),
                Size.FromLong(contentArray.Length)));

            await FileStore.BackupFiles(filesToBackup);
            await tx.Commit();
        }

        Refresh(ref loadout);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await emitter.Diagnose(loadout, cts.Token).ToListAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();

        var loadoutFile = LoadoutItem.FindByLoadout(loadout.Db, loadout)
            .OfTypeLoadoutItemWithTargetPath()
            .OfTypeLoadoutFile()
            .First();
        var searchAct = async () => await emitter.SearchContents(loadoutFile, pattern.DependantSearchPatterns[0].Regex.Value, cts.Token);
        await searchAct.Should().ThrowAsync<OperationCanceledException>();
    }
}
