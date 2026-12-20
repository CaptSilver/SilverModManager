using Microsoft.Extensions.FileSystemGlobbing;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using SilverModManager.DataModel.Sorting;
using SilverModManager.DataModel.Tools;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.DataModel;

/// <summary>What <see cref="ToolOutputCapture.CaptureFolder"/> made of a folder.</summary>
/// <param name="Group">The group that holds the files, new or reused.</param>
/// <param name="FileCount">How many files it holds now.</param>
public readonly record struct ToolOutputCaptureResult(LoadoutItemGroupId Group, int FileCount);

/// <summary>The file rows of a loadout's Overrides group at one moment, by path.</summary>
/// <param name="Files">Each file's row and content identity.</param>
public sealed record OverridesSnapshot(IReadOnlyDictionary<GamePath, (EntityId Row, FileIdentity Identity)> Files);

/// <summary>
/// Turns what a tool wrote into a group of the loadout. A tool's output exists to replace files the mods ship
/// (LOD meshes, cleaned plugins), so a group made here ranks above every mod installed before it, and a later
/// install cannot outrank it. A group without a priority row ranks zero and would lose to all of them.
/// A target that has an output id gets a group marked with it, and finds the group by the marker, so the user
/// can rename the group. A group from before the marker existed is found by name, and marked only when
/// that cannot change which file wins.
/// </summary>
public class ToolOutputCapture(IConnection connection, IFileStore fileStore, GeneratedOutputGraph graph)
{
    /// <summary>
    /// Makes <paramref name="folder"/>'s files the items of the top-level group of <paramref name="target"/>,
    /// placed under <paramref name="mapsTo"/>. The group carrying the target's output id is reused whatever it is
    /// called now, else a plain group of the target's name. A group from an earlier run keeps its place in the
    /// order and has its items replaced: a tool that regenerates everything must not leave last run's files behind.
    /// </summary>
    /// <param name="ignored">
    /// Globs matched against each file's path relative to the folder, ignoring case (<c>**/*.log</c> for logs at
    /// any depth). Matching files stay out of the loadout.
    /// </param>
    /// <exception cref="EmptyToolOutputException">
    /// Nothing is left to keep. A run that wrote only logs has failed, and replacing the previous output with an
    /// empty group would delete it from the game folder at the next sync.
    /// </exception>
    public async Task<ToolOutputCaptureResult> CaptureFolder(
        Loadout.ReadOnly loadout,
        AbsolutePath folder,
        GamePath mapsTo,
        ToolOutputGroup target,
        IReadOnlyList<string> ignored,
        CancellationToken cancellationToken = default)
    {
        var kept = ReadFolder(folder, ignored);
        if (kept.Count == 0)
            throw new EmptyToolOutputException(target.Name, folder);

        var identities = new List<(RelativePath Path, FileIdentity Identity, Size Size, AbsolutePath Source)>(kept.Count);
        foreach (var (relative, source) in kept)
        {
            var hash = await FileHashing.XxHash3(source, cancellationToken);
            identities.Add((relative, FileIdentity.XxHash3(hash), source.FileInfo.Size, source));
        }

        var missing = new List<ArchivedFileEntry>();
        foreach (var file in identities.DistinctBy(f => f.Identity))
        {
            if (await fileStore.HaveFile(file.Identity) is false)
                missing.Add(new ArchivedFileEntry(new NativeFileStreamFactory(file.Source), file.Identity, file.Size));
        }

        await fileStore.BackupFiles(missing, deduplicate: false, cancellationToken);

        // Read after the (slow) hashing and backup, so a run that finished meanwhile elsewhere is not overwritten blind.
        var db = connection.Db;
        var loadoutId = loadout.LoadoutId;
        using var tx = connection.BeginTransaction();
        var existing = FindGroup(db, loadoutId, target);
        LoadoutItemGroupId group;
        if (existing is { } held)
        {
            group = LoadoutItemGroupId.From(held.Id);
            foreach (var child in held.Children) tx.Delete(child.Id, recursive: false);
            if (held.AsLoadoutItem().IsDisabled) tx.Retract(held.Id, LoadoutItem.Disabled, Null.Instance);
            MarkIfSafe(tx, db, loadoutId, held, target);
        }
        else
        {
            group = LoadoutManager.AddEmptyGroup(tx, loadoutId, target.Name, output: PlacementOf(loadout, target));
        }

        foreach (var file in identities)
            AddFile(tx, loadoutId, group, new GamePath(mapsTo.LocationId, mapsTo.Path / file.Path), file.Identity, file.Size);

        var result = await tx.Commit();
        return new ToolOutputCaptureResult(result[group], identities.Count);
    }

    // Where the group of an output goes among the game's other outputs; a target with no id is an ordinary group.
    private OutputPlacement? PlacementOf(Loadout.ReadOnly loadout, ToolOutputGroup target)
        => target.OutputId is { } id ? new OutputPlacement(id, graph.Order(loadout.InstallationInstance.GetGame()), graph.DependsOn) : null;

    /// <summary>
    /// The name the group of <paramref name="target"/> has now, which differs from the target's after the user renamed
    /// it; the target's own name when no group exists yet.
    /// </summary>
    public string GroupNameOf(LoadoutId loadoutId, ToolOutputGroup target)
        => FindGroup(connection.Db, loadoutId, target) is { } group ? group.AsLoadoutItem().Name : target.Name;

    /// <summary>The file rows of the loadout's Overrides group as of the connection's latest database.</summary>
    public OverridesSnapshot SnapshotOverrides(Loadout.ReadOnly loadout)
    {
        var files = new Dictionary<GamePath, (EntityId, FileIdentity)>();
        foreach (var overrides in LoadoutOverridesGroup.FindByOverridesFor(connection.Db, loadout.Id))
        {
            foreach (var file in overrides.AsLoadoutItemGroup().Children.OfTypeLoadoutItemWithTargetPath().OfTypeLoadoutFile())
                files[file.AsLoadoutItemWithTargetPath().TargetPath] = (file.Id, FileIdentity.XxHash3(file.Hash));
        }

        return new OverridesSnapshot(files);
    }

    /// <summary>
    /// Moves the files that are new or changed between <paramref name="before"/> and <paramref name="after"/> from
    /// the Overrides group into the top-level group of <paramref name="target"/>, and returns how many moved.
    /// A tool that writes into the game folder shows up in Overrides after the sync that ingests it, and that
    /// delta is its output; rows in any other location stay in Overrides. Nothing moves when the delta is empty, so no empty group is made.
    /// </summary>
    /// <remarks>
    /// Output of this kind is partial (the outfits ticked this time, the one plugin cleaned), so the move merges:
    /// a moved file replaces the group's row at the same path and the group's other rows stay. A new group gets
    /// a priority row above the existing ones, as in <see cref="CaptureFolder"/>, so a cleaned plugin beats the
    /// mod's original. Deleted files are not moved.
    /// </remarks>
    /// <param name="ignored">
    /// Globs matched against each path inside its location (<c>Data/**/*.log</c>), ignoring case. Matching files stay in
    /// Overrides.
    /// </param>
    public async Task<int> MoveOverridesDelta(
        Loadout.ReadOnly loadout,
        OverridesSnapshot before,
        OverridesSnapshot after,
        ToolOutputGroup target,
        IReadOnlyList<string> ignored)
    {
        var matcher = IncludeAllExcept(ignored);
        var delta = after.Files
            .Where(f => before.Files.TryGetValue(f.Key, out var old) is false || old.Identity.Equals(f.Value.Identity) is false)
            // A group made for output beside the game holds the game folder's files; a path under Preferences or
            // AppData is the player's own and the tool did not put it there.
            .Where(f => f.Key.LocationId == LocationId.Game)
            .Where(f => matcher.Match(f.Key.Path.ToString()).HasMatches)
            .ToList();
        if (delta.Count == 0) return 0;

        var db = connection.Db;
        var overridesGroup = LoadoutOverridesGroup.FindByOverridesFor(db, loadout.Id).First().AsLoadoutItemGroup().Id;
        using var tx = connection.BeginTransaction();
        var existing = FindGroup(db, loadout.LoadoutId, target);
        LoadoutItemGroupId group;
        var held = new Dictionary<GamePath, EntityId>();
        if (existing is { } found)
        {
            group = LoadoutItemGroupId.From(found.Id);
            foreach (var child in found.Children.OfTypeLoadoutItemWithTargetPath())
                held[child.TargetPath] = child.Id;
            if (found.AsLoadoutItem().IsDisabled) tx.Retract(found.Id, LoadoutItem.Disabled, Null.Instance);
            MarkIfSafe(tx, db, loadout.LoadoutId, found, target);
        }
        else
        {
            group = LoadoutManager.AddEmptyGroup(tx, loadout.LoadoutId, target.Name, output: PlacementOf(loadout, target));
        }

        foreach (var (path, file) in delta)
        {
            if (held.TryGetValue(path, out var replaced)) tx.Delete(replaced, recursive: false);
            tx.Retract(file.Row, LoadoutItem.Parent, overridesGroup);
            tx.Add(file.Row, LoadoutItem.Parent, group);
        }

        await tx.Commit();
        return delta.Count;
    }

    /// <summary>
    /// Switches the group of <paramref name="target"/> off or on. A group that does not exist, or is already
    /// in the wanted state, is left alone. Returns whether anything changed.
    /// </summary>
    public async Task<bool> SetEnabled(LoadoutId loadoutId, ToolOutputGroup target, bool enabled)
    {
        if (FindGroup(connection.Db, loadoutId, target) is not { } group) return false;

        var item = group.AsLoadoutItem();
        if (item.IsDisabled == (enabled is false)) return false;

        using var tx = connection.BeginTransaction();
        if (enabled) tx.Retract(group.Id, LoadoutItem.Disabled, Null.Instance);
        else tx.Add(group.Id, LoadoutItem.Disabled, Null.Instance);
        await tx.Commit();
        return true;
    }

    // The group carrying the target's id wins whatever it is called now. Failing that, only a group this class made: a
    // plain group with the target's name and nothing else. A collection, a mod from the library or the overrides
    // group can carry the same name (MO2 users name a mod "DynDOLOD Output"), and replacing the items of one of
    // those would delete the mods inside it. A group marked for a different output is another tool's, even when the
    // names match.
    private static LoadoutItemGroup.ReadOnly? FindGroup(IDb db, LoadoutId loadoutId, ToolOutputGroup target)
    {
        if (target.OutputId is { } id && GeneratedOutputGroups.Find(db, loadoutId, id) is { } marked) return marked;

        foreach (var group in LoadoutItem.FindByLoadout(db, loadoutId).OfTypeLoadoutItemGroup())
        {
            var item = group.AsLoadoutItem();
            if (item.HasParent() || item.Name != target.Name) continue;
            if (target.OutputId is not null && group.GeneratedOutputGroup.HasValue) continue;
            if (IsPlainGroup(db, group)) return group;
        }

        return null;
    }

    // A group from before outputs were marked keeps its place. Marking it hands its position to the output order, which
    // is only harmless when nothing the user placed sits above it.
    private static void MarkIfSafe(ITransaction tx, IDb db, LoadoutId loadoutId, LoadoutItemGroup.ReadOnly group, ToolOutputGroup target)
    {
        if (target.OutputId is not { } id || group.GeneratedOutputGroup.HasValue) return;
        if (GeneratedOutputGroups.CanMarkInPlace(db, loadoutId, group.LoadoutItemGroupId))
            tx.Add(group.Id, LoadoutItemGroup.GeneratedOutputGroup, id.Value);
    }

    internal static bool IsPlainGroup(IDb db, LoadoutItemGroup.ReadOnly group)
    {
        var itemNamespace = LoadoutItem.Name.Id.Namespace;
        foreach (var datom in db.Get(group.Id))
        {
            var attribute = db.AttributeCache.GetSymbol(datom.A);
            if (attribute.Namespace == itemNamespace || attribute == LoadoutItemGroup.Group.Id || attribute == LoadoutItemGroup.GeneratedOutputGroup.Id) continue;
            return false;
        }

        return true;
    }

    private static Matcher IncludeAllExcept(IReadOnlyList<string> ignored)
    {
        var matcher = new Matcher();
        matcher.AddInclude("**/*");
        foreach (var glob in ignored) matcher.AddExclude(glob);
        return matcher;
    }

    private static List<(RelativePath Relative, AbsolutePath Source)> ReadFolder(AbsolutePath folder, IReadOnlyList<string> ignored)
    {
        var matcher = IncludeAllExcept(ignored);
        var files = new List<(RelativePath, AbsolutePath)>();
        foreach (var file in folder.EnumerateFiles())
        {
            var relative = file.RelativeTo(folder);
            if (matcher.Match(relative.ToString()).HasMatches) files.Add((relative, file));
        }

        return files;
    }

    private static void AddFile(ITransaction tx, LoadoutId loadoutId, LoadoutItemGroupId group, GamePath path, FileIdentity identity, Size size)
    {
        _ = new LoadoutFile.New(tx, out var id)
        {
            LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
            {
                LoadoutItem = new LoadoutItem.New(tx, id)
                {
                    LoadoutId = loadoutId,
                    ParentId = group,
                    Name = path.FileName,
                },
                TargetPath = path.ToGamePathParentTuple(loadoutId),
            },
            Hash = identity.XxHash3(),
            Size = size,
        };
    }
}
