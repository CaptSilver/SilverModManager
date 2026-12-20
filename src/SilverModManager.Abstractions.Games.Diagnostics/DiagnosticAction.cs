using System.Collections.Immutable;
using JetBrains.Annotations;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Diagnostics;

/// <summary>
/// A fix a diagnostic offers. The emitter only names it; the UI maps <see cref="Id"/> to the code that
/// runs, so emitters stay free of UI types and an id nobody handles simply shows no button.
/// </summary>
/// <param name="Id">Stable identifier of the action, see <see cref="DiagnosticActions"/>.</param>
/// <param name="Label">The text of the button.</param>
/// <param name="Arguments">Extra strings for the handler; most actions need none.</param>
/// <param name="Note">A short line shown next to the button for what pressing it does beyond its label, or null.</param>
[PublicAPI]
public sealed record DiagnosticAction(string Id, string Label, ImmutableArray<string> Arguments, string? Note = null)
{
    /// <inheritdoc/>
    public bool Equals(DiagnosticAction? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Id == other.Id && Label == other.Label && Note == other.Note && Arguments.AsSpan().SequenceEqual(other.Arguments.AsSpan());
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Label);
        hash.Add(Note);
        foreach (var argument in Arguments) hash.Add(argument);
        return hash.ToHashCode();
    }
}

/// <summary>
/// The actions emitters can attach to a <see cref="Diagnostic"/>.
/// </summary>
[PublicAPI]
public static class DiagnosticActions
{
    /// <summary>
    /// Id of the action that opens "Use this loadout from Steam" for the diagnostic's loadout.
    /// </summary>
    public const string UseLoadoutFromSteamId = "use-loadout-from-steam";

    /// <summary>
    /// Opens the dialog that writes the loadout's launch line into Steam's launch options.
    /// </summary>
    public static DiagnosticAction UseLoadoutFromSteam() => new(UseLoadoutFromSteamId, "Use this loadout from Steam", [], "Steam is closed and reopened if it is running.");

    /// <summary>
    /// Id of the action that dismisses the note about a game that changed folders.
    /// </summary>
    public const string DismissGameMovedId = "dismiss-game-moved";

    /// <summary>
    /// Hides the note about the game's new folder from now on.
    /// </summary>
    public static DiagnosticAction DismissGameMoved() => new(DismissGameMovedId, "Dismiss", []);

    /// <summary>
    /// Id of the action that moves a backup folder back in place of a dangling link.
    /// </summary>
    public const string RestoreFolderFromBackupId = "restore-folder-from-backup";

    /// <summary>
    /// Replaces the dangling link at <paramref name="linkPath"/> with the folder <paramref name="backupPath"/>.
    /// The handler asks the user first.
    /// </summary>
    public static DiagnosticAction RestoreFolderFromBackup(string linkPath, string backupPath)
        => new(RestoreFolderFromBackupId, $"Restore {Path.GetFileName(backupPath)}", [linkPath, backupPath]);

    /// <summary>
    /// Id of the action that stops a game left running after an unfinished launch and takes that launch's changes into the loadout.
    /// </summary>
    public const string StopGameAndFinishId = "stop-game-and-finish";

    /// <summary>
    /// Stops <paramref name="gameName"/>'s processes and finishes its last launch. The handler lists what it will stop and asks first.
    /// </summary>
    public static DiagnosticAction StopGameAndFinish(string gameName)
        => new(StopGameAndFinishId, $"Stop {gameName} and finish", [], "Sends the game a terminate signal, then a kill after a few seconds, and takes the last session's changes into the loadout.");

    /// <summary>
    /// Id of the action that installs missing components into the game's Wine prefix.
    /// </summary>
    public const string SetUpPrefixId = "set-up-prefix";

    /// <summary>
    /// Offers to install <paramref name="componentIds"/> into the prefix. The arguments are the component ids; the
    /// handler shows what it will change and asks first.
    /// </summary>
    public static DiagnosticAction SetUpPrefix(IEnumerable<string> componentIds)
        => new(SetUpPrefixId, "Set up prefix", [..componentIds]);

    /// <summary>
    /// Id of the action that imports a collection's load order again.
    /// </summary>
    public const string ReapplyCollectionOrderId = "reapply-collection-order";

    /// <summary>
    /// Imports the load order of the collection whose group has the entity id <paramref name="collectionGroup"/> again, replacing the order its mods are in and the entries it left out.
    /// </summary>
    public static DiagnosticAction ReapplyCollectionOrder(ulong collectionGroup)
        => new(ReapplyCollectionOrderId, "Apply the collection's load order again", [collectionGroup.ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    /// <summary>
    /// Id of the action that opens an installed Wabbajack modlist's page.
    /// </summary>
    public const string OpenWabbajackModlistId = "open-wabbajack-modlist";

    /// <summary>
    /// Opens the page of the modlist library file with the entity id <paramref name="libraryFile"/>, fixed to the loadout with
    /// the entity id <paramref name="loadout"/>. The arguments are the two ids in that order; <see cref="ParseOpenWabbajackModlist"/> reads them back.
    /// </summary>
    public static DiagnosticAction OpenWabbajackModlist(EntityId libraryFile, EntityId loadout)
        => new(OpenWabbajackModlistId, "Open the modlist",
            [libraryFile.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), loadout.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    /// <summary>
    /// Reads the arguments <see cref="OpenWabbajackModlist"/> wrote.
    /// </summary>
    public static (EntityId LibraryFile, EntityId Loadout) ParseOpenWabbajackModlist(ImmutableArray<string> arguments)
    {
        if (arguments.Length != 2
            || !ulong.TryParse(arguments[0], System.Globalization.CultureInfo.InvariantCulture, out var file)
            || !ulong.TryParse(arguments[1], System.Globalization.CultureInfo.InvariantCulture, out var loadout))
            throw new ArgumentException("The action names no modlist to open", nameof(arguments));
        return (EntityId.From(file), EntityId.From(loadout));
    }

    /// <summary>
    /// Id of the action that folds a game's folder on the host into the one inside its Proton prefix.
    /// </summary>
    public const string MoveHostFolderIntoGameId = "move-host-folder-into-game";

    /// <summary>
    /// Copies what <paramref name="hostPath"/> has and <paramref name="prefixPath"/> lacks, then trashes the host folder.
    /// The arguments are the host folder, then the one inside the prefix.
    /// </summary>
    public static DiagnosticAction MoveHostFolderIntoGame(string hostPath, string prefixPath)
        => new(MoveHostFolderIntoGameId, "Move it into the game's folder", [hostPath, prefixPath],
            "The game's own copies are kept, anything only the host copy has is copied in, and the host folder goes to the trash so it can be restored.");

    /// <summary>
    /// Id of the action that asks Steam to verify a game's files.
    /// </summary>
    public const string VerifyGameFilesInSteamId = "verify-game-files-in-steam";

    /// <summary>
    /// Opens Steam's verification for the game with the Steam app id <paramref name="appId"/>. The one argument is the app id.
    /// </summary>
    public static DiagnosticAction VerifyGameFilesInSteam(string appId)
        => new(VerifyGameFilesInSteamId, "Verify the game's files in Steam", [appId],
            "Steam checks every file against its own and downloads the ones that differ.");

    /// <summary>
    /// Id of the action that promotes the files a game wrote through a mounted folder into a loadout.
    /// </summary>
    public const string PromoteStagedFilesId = "promote-staged-files";

    /// <summary>
    /// Promotes what was staged under <paramref name="root"/> into <paramref name="loadout"/>. The arguments are the
    /// installation id, the root as the deployment command names it, and the loadout id;
    /// <see cref="ParsePromoteStagedFiles"/> reads them back.
    /// </summary>
    public static DiagnosticAction PromoteStagedFiles(GameInstallMetadataId installation, string root, LoadoutId loadout, string loadoutName)
        => new(PromoteStagedFilesId, $"Promote into {loadoutName}",
            [installation.Value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), root, loadout.Value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            "The files are added to that loadout as overrides.");

    /// <summary>
    /// Reads the arguments <see cref="PromoteStagedFiles"/> wrote.
    /// </summary>
    public static (GameInstallMetadataId Installation, string Root, LoadoutId Loadout) ParsePromoteStagedFiles(ImmutableArray<string> arguments)
    {
        if (arguments.Length != 3
            || !ulong.TryParse(arguments[0], System.Globalization.CultureInfo.InvariantCulture, out var installation)
            || !ulong.TryParse(arguments[2], System.Globalization.CultureInfo.InvariantCulture, out var loadout))
            throw new ArgumentException("The action names no staged files to promote", nameof(arguments));
        return (GameInstallMetadataId.From(EntityId.From(installation)), arguments[1], LoadoutId.From(EntityId.From(loadout)));
    }

    private const string RemoveNote = "The file comes off disk and the loadout is applied now.";

    /// <summary>
    /// Id of the action that takes a file's row out of one group of the loadout.
    /// </summary>
    public const string RemoveLoadoutFileId = "remove-loadout-file";

    /// <summary>
    /// Removes the row at <paramref name="path"/> from the group with the entity id <paramref name="group"/>, and from no other
    /// group: a mod that places the same file keeps its row. The arguments are the location id, the relative path and the
    /// group id; <see cref="ParseRemoveLoadoutFile"/> reads them back.
    /// </summary>
    public static DiagnosticAction RemoveLoadoutFile(GamePath path, EntityId group)
        => new(RemoveLoadoutFileId, "Delete", [path.LocationId.ToString(), path.Path.ToString(), group.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)], RemoveNote);

    /// <summary>
    /// Reads the arguments <see cref="RemoveLoadoutFile"/> wrote.
    /// </summary>
    public static (GamePath Path, LoadoutItemGroupId Group) ParseRemoveLoadoutFile(ImmutableArray<string> arguments)
    {
        if (arguments.Length != 3 || !ulong.TryParse(arguments[2], System.Globalization.CultureInfo.InvariantCulture, out var group))
            throw new ArgumentException("The action names no file and group to remove", nameof(arguments));
        return (new GamePath(LocationId.From(arguments[0]), arguments[1]), LoadoutItemGroupId.From(EntityId.From(group)));
    }

    /// <summary>
    /// Id of the action that takes several files' rows out of one group of the loadout.
    /// </summary>
    public const string RemoveLoadoutFilesId = "remove-loadout-files";

    /// <summary>
    /// The list form of <see cref="RemoveLoadoutFile"/>: removes the rows at <paramref name="paths"/> from the group with the
    /// entity id <paramref name="group"/>. The arguments are the group id, then a location id and a relative path for each file;
    /// <see cref="ParseRemoveLoadoutFiles"/> reads them back.
    /// </summary>
    public static DiagnosticAction RemoveLoadoutFiles(IReadOnlyList<GamePath> paths, EntityId group)
        => new(RemoveLoadoutFilesId, "Delete",
            [group.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), .. paths.SelectMany(p => new[] { p.LocationId.ToString(), p.Path.ToString() })], RemoveNote);

    /// <summary>
    /// Reads the arguments <see cref="RemoveLoadoutFiles"/> wrote.
    /// </summary>
    public static (IReadOnlyList<GamePath> Paths, LoadoutItemGroupId Group) ParseRemoveLoadoutFiles(ImmutableArray<string> arguments)
        => ParseGroupAndPaths(arguments, "The action names no files and group to remove");

    private static (IReadOnlyList<GamePath> Paths, LoadoutItemGroupId Group) ParseGroupAndPaths(ImmutableArray<string> arguments, string refusal)
    {
        if (arguments.Length < 3 || arguments.Length % 2 == 0 || !ulong.TryParse(arguments[0], System.Globalization.CultureInfo.InvariantCulture, out var group))
            throw new ArgumentException(refusal, nameof(arguments));
        var paths = new List<GamePath>((arguments.Length - 1) / 2);
        for (var i = 1; i < arguments.Length; i += 2)
            paths.Add(new GamePath(LocationId.From(arguments[i]), arguments[i + 1]));
        return (paths, LoadoutItemGroupId.From(EntityId.From(group)));
    }

    /// <summary>
    /// Id of the action that moves Overrides files into the loadout's set-aside group and takes them off disk.
    /// </summary>
    public const string SetAsideLoadoutFilesId = "set-aside-loadout-files";

    /// <summary>
    /// Moves the Overrides rows at <paramref name="paths"/> out of the group with the entity id <paramref name="group"/> into
    /// the disabled set-aside group. The arguments have the layout of <see cref="RemoveLoadoutFiles"/>;
    /// <see cref="ParseSetAsideLoadoutFiles"/> reads them back.
    /// </summary>
    public static DiagnosticAction SetAsideLoadoutFiles(IReadOnlyList<GamePath> paths, EntityId group)
        => new(SetAsideLoadoutFilesId, "Set aside",
            [group.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), .. paths.SelectMany(p => new[] { p.LocationId.ToString(), p.Path.ToString() })],
            "The file comes off disk now; its bytes are kept in the app, so turning the group on restores it.");

    /// <summary>
    /// Reads the arguments <see cref="SetAsideLoadoutFiles"/> wrote.
    /// </summary>
    public static (IReadOnlyList<GamePath> Paths, LoadoutItemGroupId Group) ParseSetAsideLoadoutFiles(ImmutableArray<string> arguments)
        => ParseGroupAndPaths(arguments, "The action names no files and group to set aside");

    /// <summary>
    /// Id of the action that moves a group to load after another one.
    /// </summary>
    public const string LoadGroupAfterId = "load-group-after";

    /// <summary>
    /// Moves the group with the entity id <paramref name="group"/> to load directly after the group with the entity id
    /// <paramref name="other"/>, so its files win over the other's. The arguments are the two ids in that order;
    /// <see cref="ParseLoadGroupAfter"/> reads them back.
    /// </summary>
    public static DiagnosticAction LoadGroupAfter(EntityId group, EntityId other)
        => new(LoadGroupAfterId, "Load after them",
            [group.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), other.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            "The group is moved to load directly after the other one. You can undo it from the loadout's revisions.");

    /// <summary>
    /// Reads the arguments <see cref="LoadGroupAfter"/> wrote.
    /// </summary>
    public static (LoadoutItemGroupId Group, LoadoutItemGroupId Other) ParseLoadGroupAfter(ImmutableArray<string> arguments)
    {
        if (arguments.Length != 2
            || !ulong.TryParse(arguments[0], System.Globalization.CultureInfo.InvariantCulture, out var group)
            || !ulong.TryParse(arguments[1], System.Globalization.CultureInfo.InvariantCulture, out var other))
            throw new ArgumentException("The action names no groups to move", nameof(arguments));
        return (LoadoutItemGroupId.From(EntityId.From(group)), LoadoutItemGroupId.From(EntityId.From(other)));
    }

    /// <summary>
    /// Id of the action that removes the game-file backups no loadout needs.
    /// </summary>
    public const string CleanGameFileBackupsId = "clean-game-file-backups";

    /// <summary>
    /// Removes the backups of the game's own files that no loadout needs to put the game folder back. The handler
    /// asks first and names what goes.
    /// </summary>
    public static DiagnosticAction CleanGameFileBackups()
        => new(CleanGameFileBackupsId, "Clean up backups", [], "Only backups no loadout needs are removed.");

    /// <summary>
    /// Id of the action that stops a loadout reporting a finding.
    /// </summary>
    public const string DismissDiagnosticSubjectsId = "dismiss-diagnostic-subjects";

    /// <summary>
    /// Stops the loadout reporting <paramref name="subjects"/> for the diagnostic <paramref name="id"/>. Each subject comes with
    /// the content identity it has now (null when it has none), so other content at the same subject is reported
    /// again. The arguments are the id's source and number, the diagnostic's <paramref name="title"/>, then a subject and an
    /// identity for each (an empty string for no identity); <see cref="ParseDismissDiagnosticSubjects"/> reads them back.
    /// </summary>
    public static DiagnosticAction DismissDiagnosticSubjects(DiagnosticId id, string title, IReadOnlyList<(string Subject, string? Identity)> subjects)
        => new(DismissDiagnosticSubjectsId, "Ignore",
            [id.Source, id.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), title, .. subjects.SelectMany(s => new[] { s.Subject, s.Identity ?? "" })],
            "Only this loadout, only this file as it is now. The Health Check page lists ignored findings at the bottom; Show again brings one back.");

    /// <summary>
    /// Reads the arguments <see cref="DismissDiagnosticSubjects"/> wrote.
    /// </summary>
    public static (DiagnosticId Id, string Title, IReadOnlyList<(string Subject, string? Identity)> Subjects) ParseDismissDiagnosticSubjects(ImmutableArray<string> arguments)
    {
        if (arguments.Length < 5 || arguments.Length % 2 == 0 || !ushort.TryParse(arguments[1], System.Globalization.CultureInfo.InvariantCulture, out var number))
            throw new ArgumentException("The action names no finding and subjects to ignore", nameof(arguments));
        var subjects = new List<(string, string?)>((arguments.Length - 3) / 2);
        for (var i = 3; i < arguments.Length; i += 2)
            subjects.Add((arguments[i], arguments[i + 1].Length == 0 ? null : arguments[i + 1]));
        return (new DiagnosticId(arguments[0], number), arguments[2], subjects);
    }
}
