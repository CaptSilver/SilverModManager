using System.Collections.Frozen;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.Games.TestFramework;
using SilverModManager.DataModel.Diagnostics;
using SilverModManager.DataModel.Tools;
using SilverModManager.DataModel.Undo;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.StandardGameLocators.TestHelpers.StubbedGames;
using Xunit;

namespace SilverModManager.DataModel.Synchronizer.Tests;

/// <summary>
/// Files of a generated output that another group deploys instead are named in the Health Check. Every group goes
/// through the real install and capture paths, and the winner is whatever the sync tree says.
/// </summary>
public class GeneratedOutputLosesFilesEmitterTests(ITestOutputHelper helper) : AStubbedGameTest<GeneratedOutputLosesFilesEmitterTests>(helper)
{
    private const string OutputName = "DynDOLOD Output";
    private static readonly GamePath MeshA = new(LocationId.Game, "Data/meshes/a.nif");
    private static readonly GamePath MeshB = new(LocationId.Game, "Data/meshes/b.nif");
    private static readonly GamePath Data = new(LocationId.Game, "Data");
    private static readonly GeneratedOutputId SomeOutput = new("test-output");
    private static readonly DiagnosticId LosesFilesId = new("SilverModManager.DataModel.GeneratedOutputs", number: 1);
    private static readonly DiagnosticId LosesToOverridesId = new("SilverModManager.DataModel.GeneratedOutputs", number: 2);

    private readonly string _trashHome = TestScratch.Combine($"GeneratedOutputLosesFilesEmitterTests-trash-{Guid.NewGuid():N}");

    protected override IServiceCollection AddServices(IServiceCollection services) =>
        base.AddServices(services).AddSingleton<ITrash>(new FreedesktopTrash(_trashHome));

    private ToolOutputCapture Capture => ServiceProvider.GetRequiredService<ToolOutputCapture>();

    private readonly IDiagnosticManager _diagnostics = Substitute.For<IDiagnosticManager>();

    private AbsolutePath OutputFolder(params string[] meshes)
    {
        var folder = TemporaryFileManager.CreateFolder().Path;
        foreach (var mesh in meshes)
        {
            var file = folder / RelativePath.FromUnsanitizedInput($"meshes/{mesh}");
            file.Parent.CreateDirectory();
            File.WriteAllText(file.GetFullPath(), $"tool {mesh}");
        }
        return folder;
    }

    private async Task<LoadoutItemGroupId> CaptureOutput(Loadout.ReadOnly loadout, GeneratedOutputId? id, params string[] meshes)
    {
        var result = await Capture.CaptureFolder(Refresh(loadout), OutputFolder(meshes.Length == 0 ? ["a.nif"] : meshes), Data, new ToolOutputGroup(OutputName, id), []);
        return result.Group;
    }

    private async Task<LoadoutItemGroupId> Install(Loadout.ReadOnly loadout, string name, params string[] meshes)
    {
        var contents = meshes.ToDictionary(m => (RelativePath)$"Data/meshes/{m}", m => Encoding.UTF8.GetBytes($"{name} {m}"));
        contents[(RelativePath)$"Data/mods/{name}.txt"] = Encoding.UTF8.GetBytes(name);
        await using var archiveFile = await CreateTestArchive(contents);
        var archive = await RegisterLocalArchive(archiveFile.Path);
        var result = await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout, installer: new StubbedGameInstaller(ServiceProvider));
        var group = result.LoadoutItemGroup!.Value.LoadoutItemGroupId;
        // The installer names the group after the archive file, which is a temporary name here.
        using var tx = Connection.BeginTransaction();
        tx.Add(group.Value, LoadoutItem.Name, name);
        await tx.Commit();
        return group;
    }

    private LoadoutItemGroupPriority.ReadOnly RowOf(Loadout.ReadOnly loadout, LoadoutItemGroupId group)
        => LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).Single(r => r.TargetId == group);

    private ulong PriorityOf(Loadout.ReadOnly loadout, LoadoutItemGroupId group) => RowOf(loadout, group).Priority.Value;

    // Makes the groups load after the output, the first of them lowest.
    private async Task LoadAfter(Loadout.ReadOnly loadout, LoadoutItemGroupId output, params LoadoutItemGroupId[] groups)
    {
        var below = output;
        foreach (var group in groups)
        {
            await LoadoutManager.ResolveFileConflicts([RowOf(loadout, group).LoadoutItemGroupPriorityId], RowOf(loadout, below).LoadoutItemGroupPriorityId);
            below = group;
        }
    }

    private async Task<Diagnostic[]> Diagnose(Loadout.ReadOnly loadout, Func<FrozenDictionary<GamePath, SyncNode>, FrozenDictionary<GamePath, SyncNode>>? shape = null)
    {
        loadout = Refresh(loadout);
        var tree = (await Synchronizer.BuildSyncTree(loadout)).ToFrozenDictionary();
        return await new GeneratedOutputLosesFilesEmitter().Diagnose(loadout, shape?.Invoke(tree) ?? tree, CancellationToken.None).ToArrayAsync();
    }

    private static string Summary(Diagnostic diagnostic) => diagnostic.FormatSummary(new PlainDiagnosticWriter());
    private static string Details(Diagnostic diagnostic) => diagnostic.FormatDetails(new PlainDiagnosticWriter());

    private static DiagnosticAction ActionOf(Diagnostic diagnostic, string id) => diagnostic.Actions.Should().ContainSingle(a => a.Id == id).Subject;

    private UndoService Undo => ServiceProvider.GetRequiredService<UndoService>();

    private int RevisionCount(Loadout.ReadOnly loadout) => Undo.RevisionsFor(loadout.Id).Count;

    private List<LoadoutItemGroupId> Ascending(Loadout.ReadOnly loadout)
        => LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).OrderBy(r => r.Priority).Select(r => r.TargetId).ToList();

    private LoadGroupAfterActionHandler LoadAfterHandler => new(Connection, LoadoutManager, _diagnostics);

    [Fact]
    public async Task AnOutputThatWinsAllItsFilesIsSilent()
    {
        var loadout = await CreateLoadout();
        await Install(loadout, "A", "a.nif");
        await CaptureOutput(loadout, SomeOutput);
        await Install(loadout, "B", "a.nif");

        (await Diagnose(loadout)).Should().BeEmpty();
    }

    [Fact]
    public async Task AGroupWithoutAnOutputMarkerIsSilentEvenWhenAnotherGroupWinsItsFile()
    {
        var loadout = await CreateLoadout();
        var plain = await CaptureOutput(loadout, null);
        var winner = await Install(loadout, "B", "a.nif");
        await LoadAfter(loadout, plain, winner);

        (await Diagnose(loadout)).Should().BeEmpty();
    }

    [Fact]
    public async Task ASwitchedOffOutputIsSilent()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "B", "a.nif");
        await LoadAfter(loadout, output, winner);
        (await Diagnose(loadout)).Should().ContainSingle("the output is on and loses");

        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(output.Value, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        (await Diagnose(loadout)).Should().BeEmpty();
    }

    [Fact]
    public async Task AGroupMovedAfterTheOutputNamesBothGroupsAndOneFile()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "Better Meshes", "a.nif");
        await LoadAfter(loadout, output, winner);

        var diagnostic = (await Diagnose(loadout)).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be(LosesFilesId);
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Critical);
        ((LoadoutItemGroupReference)diagnostic.DataReferences[DataReferenceDescription.From("Output")]).DataId.Should().Be(output);
        Details(diagnostic).Should().Contain("Better Meshes").And.Contain("a.nif").And.Contain("load after it");
        Summary(diagnostic).Should().Contain("1 file(s)");
        ActionOf(diagnostic, DiagnosticActions.LoadGroupAfterId);
    }

    [Fact]
    public async Task TwoWinningGroupsShareOneDiagnosticAndTheActionTargetsTheHigherPriorityOne()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput, "a.nif", "b.nif");
        var low = await Install(loadout, "Low Mod", "a.nif");
        var high = await Install(loadout, "High Mod", "b.nif");
        await LoadAfter(loadout, output, low, high);

        var diagnostic = (await Diagnose(loadout)).Should().ContainSingle().Subject;

        Details(diagnostic).Should().Contain("Low Mod").And.Contain("High Mod");
        Summary(diagnostic).Should().Contain("2 file(s)");
        var (group, other) = DiagnosticActions.ParseLoadGroupAfter(ActionOf(diagnostic, DiagnosticActions.LoadGroupAfterId).Arguments);
        group.Should().Be(output);
        other.Should().Be(high);
    }

    [Fact]
    public async Task AnOverridesFileAtAnOutputPathYieldsTheOverridesDiagnosticWithARemoveActionForThosePaths()
    {
        var loadout = await CreateLoadout();
        await CaptureOutput(loadout, SomeOutput, "a.nif", "b.nif");
        EntityId overrides;
        using (var tx = Connection.BeginTransaction())
        {
            var group = ((ALoadoutSynchronizer)Synchronizer).GetOrCreateOverridesGroup(tx, loadout);
            OverridesGroupItems.UpsertFile(tx, loadout, group, MeshA, FileIdentity.XxHash3("own copy".xxHash3AsUtf8()), Size.From(8));
            await tx.Commit();
            overrides = OverridesGroupLookup.Find(Refresh(loadout));
        }

        var diagnostic = (await Diagnose(loadout)).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be(LosesToOverridesId);
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Critical);
        Details(diagnostic).Should().Contain("always win");
        var (paths, overridesGroup) = DiagnosticActions.ParseRemoveLoadoutFiles(ActionOf(diagnostic, DiagnosticActions.RemoveLoadoutFilesId).Arguments);
        paths.Should().BeEquivalentTo([MeshA]);
        overridesGroup.Value.Should().Be(overrides);
        diagnostic.Actions.Should().NotContain(a => a.Id == DiagnosticActions.DismissDiagnosticSubjectsId);
    }

    [Fact]
    public async Task TheDismissActionNamesTheLoserAndTheWinnerWithTheirIdsAtTheEnd()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "Better Meshes", "a.nif");
        await LoadAfter(loadout, output, winner);

        var diagnostic = (await Diagnose(loadout)).Single();

        var (id, _, subjects) = DiagnosticActions.ParseDismissDiagnosticSubjects(ActionOf(diagnostic, DiagnosticActions.DismissDiagnosticSubjectsId).Arguments);
        id.Should().Be(LosesFilesId);
        subjects.Should().ContainSingle().Which.Should().Be(($"Better Meshes loads after {OutputName} ({winner.Value.Value}/{output.Value.Value})", (string?)null));
    }

    [Fact]
    public async Task ADismissedPairIsSilentAndADifferentWinnerIsStillReported()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput, "a.nif", "b.nif");
        var first = await Install(loadout, "First Mod", "a.nif");
        await LoadAfter(loadout, output, first);
        var diagnostic = (await Diagnose(loadout)).Single();

        await new DismissDiagnosticSubjectsActionHandler(Connection, _diagnostics)
            .ExecuteAsync(loadout.LoadoutId, ActionOf(diagnostic, DiagnosticActions.DismissDiagnosticSubjectsId).Arguments);
        (await Diagnose(loadout)).Should().BeEmpty("the only winner is dismissed");

        var second = await Install(loadout, "Second Mod", "b.nif");
        await LoadAfter(loadout, output, first, second);
        var again = (await Diagnose(loadout)).Should().ContainSingle().Subject;
        Details(again).Should().Contain("Second Mod").And.NotContain("First Mod");
        Summary(again).Should().Contain("1 file(s)");
    }

    [Fact]
    public async Task RenamingTheWinnerAfterADismissalKeepsThePairSilent()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "Old Name", "a.nif");
        await LoadAfter(loadout, output, winner);
        var diagnostic = (await Diagnose(loadout)).Single();
        await new DismissDiagnosticSubjectsActionHandler(Connection, _diagnostics)
            .ExecuteAsync(loadout.LoadoutId, ActionOf(diagnostic, DiagnosticActions.DismissDiagnosticSubjectsId).Arguments);

        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(winner.Value, LoadoutItem.Name, "New Name");
            tx.Add(output.Value, LoadoutItem.Name, "Renamed Output");
            await tx.Commit();
        }

        (await Diagnose(loadout)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheLoadAfterActionPutsTheOutputDirectlyAboveTheOtherGroupAndSilencesTheFinding()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "Better Meshes", "a.nif");
        var topper = await Install(loadout, "Other Mod", "c.nif");
        await LoadAfter(loadout, output, winner, topper);
        var diagnostic = (await Diagnose(loadout)).Single();
        var action = ActionOf(diagnostic, DiagnosticActions.LoadGroupAfterId);
        var handler = LoadAfterHandler;
        handler.RunsUnattended.Should().BeTrue();
        handler.ActionId.Should().Be(DiagnosticActions.LoadGroupAfterId);
        var orderBefore = Ascending(loadout);
        var revisionsBefore = RevisionCount(loadout);

        await handler.ExecuteAsync(loadout.LoadoutId, action.Arguments);

        var ascending = Ascending(loadout);
        ascending.IndexOf(output).Should().Be(ascending.IndexOf(winner) + 1);
        (await Diagnose(loadout)).Should().BeEmpty();
        await _diagnostics.Received(1).RefreshAsync(loadout.LoadoutId);

        RevisionCount(loadout).Should().Be(revisionsBefore + 1, "the move is preceded by one restore point");
        var restorePoint = Undo.RevisionsFor(loadout.Id).OrderBy(r => r.Revision.TxEntity).Last().Revision;
        await Undo.RevertTo(restorePoint);
        Ascending(loadout).Should().Equal(orderBefore, "reverting to the restore point undoes the move");
    }

    [Fact]
    public async Task TheLoadAfterActionOnAGroupThatAlreadyLoadsAfterTheOtherIsRefusedAndMovesNothing()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "Below Mod", "a.nif");
        await Install(loadout, "Middle Mod", "c.nif");
        Ascending(loadout).IndexOf(output).Should().BeGreaterThan(Ascending(loadout).IndexOf(winner), "the output is above the mod already");
        var before = Ascending(loadout);
        var revisions = RevisionCount(loadout);

        var act = () => LoadAfterHandler.ExecuteAsync(loadout.LoadoutId, DiagnosticActions.LoadGroupAfter(output.Value, winner.Value).Arguments);

        var thrown = (await act.Should().ThrowAsync<GroupMoveRefusedException>()).Which;
        thrown.Message.Should().Contain(OutputName).And.Contain("Below Mod").And.Contain("already");
        Ascending(loadout).Should().Equal(before, "moving a group that is already higher would pull it down past the groups between");
        RevisionCount(loadout).Should().Be(revisions, "nothing changed, so there is nothing to undo");
    }

    [Fact]
    public async Task APinnedWinnerThatRanksBelowTheOutputIsNotReported()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var pinned = await Install(loadout, "Pinned Mod", "a.nif");
        PriorityOf(loadout, pinned).Should().BeLessThan(PriorityOf(loadout, output));
        await LoadoutManager.PinFileWinner(loadout.LoadoutId, MeshA, pinned);

        var tree = (await Synchronizer.BuildSyncTree(Refresh(loadout))).ToFrozenDictionary();
        tree[MeshA].Loadout.EntityId.Should().NotBe(default(EntityId));
        var diagnostics = await Diagnose(loadout);

        diagnostics.Should().BeEmpty("the player chose that winner for the file, and moving the output above it would not change it");
    }

    [Fact]
    public async Task AnOutputThatLosesAFileToAnotherOutputIsNotReported()
    {
        var loadout = await CreateLoadout();
        var first = await CaptureOutput(loadout, new GeneratedOutputId("first-output"));
        var second = await Capture.CaptureFolder(Refresh(loadout), OutputFolder("a.nif"), Data, new ToolOutputGroup("Second Output", new GeneratedOutputId("second-output")), []);

        var diagnostics = await Diagnose(loadout);

        Ascending(loadout).IndexOf(second.Group).Should().BeGreaterThan(Ascending(loadout).IndexOf(first), "the later capture is above the first");
        diagnostics.Should().BeEmpty("which of two outputs wins is the order the output graph gives them, not something the fix button decides");
    }

    [Fact]
    public async Task TheLoadAfterActionOnAGroupThatWasRemovedIsAPlainRefusalWithNoRestorePoint()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var winner = await Install(loadout, "Better Meshes", "a.nif");
        await LoadAfter(loadout, output, winner);
        var action = ActionOf((await Diagnose(loadout)).Single(), DiagnosticActions.LoadGroupAfterId);
        await LoadoutManager.RemoveItems([winner]);
        var before = Ascending(loadout);
        var revisions = RevisionCount(loadout);

        var act = () => LoadAfterHandler.ExecuteAsync(loadout.LoadoutId, action.Arguments);

        var thrown = (await act.Should().ThrowAsync<GroupMoveRefusedException>()).Which;
        thrown.Should().BeAssignableTo<UserFacingException>();
        thrown.Message.Should().Contain("no longer in this loadout's load order");
        Ascending(loadout).Should().Equal(before);
        RevisionCount(loadout).Should().Be(revisions);
    }

    [Fact]
    public async Task TheLoadAfterActionRefusedByAStoredRuleThrowsAReadableErrorNamingTheRuleAndMovesNothing()
    {
        var loadout = await CreateLoadout();
        var output = await CaptureOutput(loadout, SomeOutput);
        var ruled = await Install(loadout, "Ruled Mod", "a.nif");
        await LoadoutManager.AddGroupRule(loadout.LoadoutId, ruled, output, GroupRuleKind.After);
        var diagnostic = (await Diagnose(loadout)).Should().ContainSingle("the rule puts the mod above the output").Subject;
        var before = LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).ToDictionary(r => r.TargetId, r => r.Priority.Value);
        var revisions = RevisionCount(loadout);

        var act = () => LoadAfterHandler.ExecuteAsync(loadout.LoadoutId, ActionOf(diagnostic, DiagnosticActions.LoadGroupAfterId).Arguments);

        var thrown = (await act.Should().ThrowAsync<GroupMoveRefusedException>()).Which;
        thrown.Should().BeAssignableTo<UserFacingException>();
        thrown.Message.Should().Contain("Ruled Mod wins over " + OutputName);
        thrown.Title.Should().Be("The group was not moved");
        LoadoutItemGroupPriority.FindByLoadout(Connection.Db, loadout.LoadoutId).ToDictionary(r => r.TargetId, r => r.Priority.Value).Should().BeEquivalentTo(before);
        RevisionCount(loadout).Should().Be(revisions, "a refused move leaves no restore point behind");
    }

    [Fact]
    public async Task AFileOfTheOutputThatLosesToAnIntrinsicFileIsNotReported()
    {
        var loadout = await CreateLoadout();
        await CaptureOutput(loadout, SomeOutput);

        var diagnostics = await Diagnose(loadout, tree =>
        {
            var node = tree[MeshA];
            node.SourceItemType = LoadoutSourceItemType.Intrinsic;
            node.Loadout = default;
            return new Dictionary<GamePath, SyncNode>(tree) { [MeshA] = node }.ToFrozenDictionary();
        });

        diagnostics.Should().BeEmpty();
    }
}
