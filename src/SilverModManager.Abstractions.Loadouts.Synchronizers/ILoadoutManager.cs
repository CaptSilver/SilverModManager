using DynamicData.Kernel;
using JetBrains.Annotations;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.GC;
using SilverModManager.Abstractions.Library.Installers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Loadouts.Synchronizers;

[PublicAPI]
public interface ILoadoutManager
{
    /// <summary>
    /// Manages the installation without creating a loadout.
    /// </summary>
    ValueTask<GameInstallMetadata.ReadOnly> ManageInstallation(GameInstallation installation);

    /// <summary>
    /// Creates a loadout for a game, managing the game if it has not previously been managed.
    /// </summary>
    IJobTask<CreateLoadoutJob, Loadout.ReadOnly> CreateLoadout(GameInstallation installation, string? suggestedName = null, BackupOverflowChoice? largeFiles = null);

    /// <summary>
    /// Copies a loadout.
    /// </summary>
    ValueTask<Loadout.ReadOnly> CopyLoadout(LoadoutId loadoutId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames a loadout. Names are unique per installation (ignoring case and surrounding whitespace), so a taken
    /// name gets a numeric suffix. Returns the loadout with its final name.
    /// </summary>
    ValueTask<Loadout.ReadOnly> RenameLoadout(LoadoutId loadoutId, string newName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the loadout for the game. If the loadout is the currently active loadout,
    /// the game's folder will be reset to its initial state.
    /// </summary>
    ValueTask DeleteLoadout(LoadoutId loadoutId, GarbageCollectorRunMode gcRunMode = GarbageCollectorRunMode.DoNotRun, bool deactivateIfActive = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the loadout as the active loadout for the game, applying the changes to the game folder.
    /// </summary>
    ValueTask ActivateLoadout(LoadoutId loadoutId, CancellationToken cancellationToken = default, BackupOverflowChoice? largeFiles = null);

    /// <summary>
    /// Resets a game back to its initial state, any applied loadouts will be unapplied.
    /// </summary>
    /// <param name="discardBackups">
    /// True when the caller drops every copy the reset would make (an unmanage). The loadout is then not synced first,
    /// and no copy is made or asked about.
    /// </param>
    ValueTask DeactivateCurrentLoadout(GameInstallation installation, CancellationToken cancellationToken = default, BackupOverflowChoice? largeFiles = null, bool discardBackups = false);

    /// <summary>
    /// Moves the loadout's External Changes into the switched-off <see cref="SilverModManager.Abstractions.Loadouts.DefaultCollection.FoundInGameFolderName"/>
    /// group in My Mods and synchronizes, which takes those files out of the game folder; switching the group back on
    /// restores them. Throws <see cref="SynchronizerPreflightException"/>, before any row is deleted, when the file hashes data does
    /// not cover the installed build and the game's own files could not be told from the added ones.
    /// A clean that fails before the Apply finishes, such as a refusal at the backup-cap question or a cancellation,
    /// puts the External Changes back.
    /// </summary>
    Task CleanGameFolder(Loadout.ReadOnly loadout, BackupOverflowChoice? largeFiles = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-reads the game folder and drops the External Changes of <paramref name="loadout"/> whose files are no longer
    /// there, so the page matches the disk after something outside a sync changed the folder. Nothing is written to
    /// the game folder, and an External Change that was never on disk (still waiting to be deployed) is kept.
    /// </summary>
    Task RescanGameFolder(Loadout.ReadOnly loadout);

    /// <summary>
    /// Counts the files of every visible loadout on <paramref name="installation"/> that the file store holds no
    /// copy of, once per distinct content. That is what adopting files in place leaves behind, and also a mod whose
    /// download was deleted and collected, so callers say "no backup copy" rather than "adopted". Reads the
    /// database and the file store; callers run it off the UI thread.
    /// </summary>
    Task<UnbackedFiles> CountUnbackedFiles(GameInstallation installation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the currently active loadout for the game, if any.
    /// </summary>
    Optional<LoadoutId> GetCurrentlyActiveLoadout(GameInstallation installation);

    /// <summary>
    /// Removes all the loadouts for a game, and resets the game folder to its initial state.
    /// </summary>
    IJobTask<UnmanageGameJob, GameInstallation> UnManage(GameInstallation installation, bool runGc = true, bool cleanGameFolder = true, CancellationToken cancellationToken = default, BackupOverflowChoice? largeFiles = null);

    /// <summary>
    /// Wrapper for item installations.
    /// </summary>
    Task<LoadoutItemGroup.ReadOnly> InstallItemWrapper(LoadoutId targetLoadout, Func<ITransaction, Task<LoadoutItemGroupId>> func);

    /// <summary>
    /// Installs a library item into a target loadout.
    /// </summary>
    /// <param name="libraryItem">The item to install.</param>
    /// <param name="targetLoadout">The target loadout.</param>
    /// <param name="parent">If specified the installed item will be placed in this group, otherwise it will default to the user's local collection</param>
    /// <param name="installer">The Library will use this installer to install the item</param>
    /// <param name="fallbackInstaller">The installer to use if the default installer fails</param>
    /// <param name="unattended">
    /// Never ask anyone: a mod no installer claims, or a FOMOD with choices to make, throws
    /// <see cref="ReviewRequiredException"/> instead of opening an installer window.
    /// </param>
    /// <remarks>
    /// Job returns a result with null <see cref="LoadoutItemGroup.ReadOnly"/> after
    /// if supplied an external transaction via <paramref name="transaction"/>,
    /// since it is the caller's responsibility to complete that transaction.
    /// </remarks>
    IJobTask<IInstallLoadoutItemJob, InstallLoadoutItemJobResult> InstallItem(
        LibraryItem.ReadOnly libraryItem,
        LoadoutId targetLoadout,
        Optional<LoadoutItemGroupId> parent = default,
        ILibraryItemInstaller? installer = null,
        ILibraryItemInstaller? fallbackInstaller = null,
        bool unattended = false);

    /// <summary>
    /// Installs several library items into one group in one transaction, in the order given, so they land together at
    /// the end of the load order and are one step in the database history. Default installers only: the advanced
    /// installer shows dialogs mid-install and keeps <see cref="InstallItem"/>. A failure in any item installs none of
    /// them, and the exception names that item.
    /// </summary>
    /// <param name="items">The items to install.</param>
    /// <param name="targetLoadout">The loadout to install into.</param>
    /// <param name="parent">The group to place them in; the user's local collection when omitted.</param>
    Task<LoadoutItemGroup.ReadOnly[]> InstallItems(IReadOnlyList<LibraryItem.ReadOnly> items, LoadoutId targetLoadout, Optional<LoadoutItemGroupId> parent = default);

    /// <summary>
    /// Removes the items from their Loadouts.
    /// </summary>
    ValueTask RemoveItems(LoadoutItemGroupId[] groupIds);

    /// <summary>
    /// Removes a collection.
    /// </summary>
    ValueTask RemoveCollection(CollectionGroupId collection);

    /// <summary>
    /// Clones a collection.
    /// </summary>
    ValueTask<CollectionGroup.ReadOnly> CloneCollection(CollectionGroupId collection);

    /// <summary>
    /// Applies the collection download rules for an installed collection.
    /// </summary>
    ValueTask ApplyCollectionDownloadRules(NexusCollectionLoadoutGroupId collectionId);

    /// <summary>
    /// Adds one ApplyGroupRulesTxFunc to <paramref name="tx"/> whose delta reorders <paramref name="winnerToLoser"/>
    /// (highest priority first) within the slots those groups already occupy (a group without a row takes its listed
    /// place in the block, which grows by one slot per such group; with no row among them the block goes above every
    /// row, the rule for new groups) and then re-applies the loadout's stored rules, so where the requested order breaks
    /// a stored rule the rule wins; those cases are computed before the transaction and come back as Overridden. Writes
    /// no rule rows. The transaction must not already hold a priority writer for this loadout (see ClaimPriorityRows).
    /// Groups in <paramref name="newGroups"/> were just installed: their own rows are not slots of the block, so they go
    /// in at their listed place the way a group without a row does, and a block's winner never takes the top slot a new
    /// install was given above the user's later mods.
    /// A group that has no place yet (new, or without a row) is kept below any generated output group it did not
    /// outrank before: where the request lists it above one, it goes directly below that output, and
    /// <see cref="GroupOrderResult.LoweredBelowOutputs"/> names the pair. <see cref="GroupOrderResult.Resolved"/> is the
    /// order the transaction writes, with that applied.
    /// </summary>
    GroupOrderResult SetGroupOrder(LoadoutId loadoutId, IReadOnlyList<LoadoutItemGroupId> winnerToLoser, ITransaction tx, IReadOnlySet<LoadoutItemGroupId>? newGroups = null);

    /// <summary>
    /// Removes all groups and installs the new library item. With <paramref name="keepPlace"/> the new group goes
    /// under the parent of the first group removed and starts disabled when every removed group was; otherwise it goes
    /// into the loadout's default collection, enabled.
    /// </summary>
    ValueTask ReplaceItems(LoadoutId loadoutId, LoadoutItemGroupId[] groupsToRemove, LibraryItem.ReadOnly libraryItemToInstall, bool keepPlace = false);

    /// <summary>
    /// Re-parents mod groups into a collection of the same loadout, in one transaction. The items' own Disabled and
    /// their priority rows are kept; the order only changes where a rule naming a collection now demands it. What can
    /// move is decided by <see cref="CollectionMovePlan"/>; nothing movable commits nothing. Throws, and moves nothing,
    /// when the new membership makes the stored group rules contradict each other.
    /// </summary>
    ValueTask<CollectionMoveResult> MoveItemsToCollection(IReadOnlyList<LoadoutItemId> items, CollectionGroupId target);

    /// <summary>
    /// Resolves file conflicts by making items in <paramref name="winnerIds"/> win over <paramref name="loserId"/>.
    /// The move is refused, and nothing is written, when the resulting order would break a group rule.
    /// </summary>
    ValueTask<ConflictMoveResult> ResolveFileConflicts(LoadoutItemGroupPriorityId[] winnerIds, LoadoutItemGroupPriorityId loserId);

    /// <summary>
    /// What <see cref="ResolveFileConflicts"/> would answer for the same arguments, without writing anything: the rule
    /// the move would break, or <see cref="ConflictMoveResult.Moved"/> when it would go through.
    /// </summary>
    ConflictMoveResult CheckFileConflictMove(LoadoutItemGroupPriorityId[] winnerIds, LoadoutItemGroupPriorityId loserId);

    /// <summary>
    /// Make items in <paramref name="loserIds"/> lose all file conflicts.
    /// Refused, with nothing written, when the resulting order would break a group rule.
    /// </summary>
    ValueTask<ConflictMoveResult> LoseAllFileConflicts(LoadoutItemGroupPriorityId[] loserIds);

    /// <summary>
    /// Make items in <paramref name="winnerIds"/> win all file conflicts.
    /// Refused, with nothing written, when the resulting order would break a group rule.
    /// </summary>
    ValueTask<ConflictMoveResult> WinAllFileConflicts(LoadoutItemGroupPriorityId[] winnerIds);

    /// <summary>
    /// Adds an ordering rule between two top-level groups of a loadout and moves the priorities to satisfy it,
    /// together with every rule already stored. When the rule contradicts the stored ones the result names the
    /// conflicting groups and nothing is written.
    /// </summary>
    ValueTask<AddGroupRuleResult> AddGroupRule(LoadoutId loadoutId, LoadoutItemGroupId source, LoadoutItemGroupId other, GroupRuleKind kind);

    /// <summary>
    /// Deletes a group rule. Priorities stay where they are: removing a constraint never moves a group.
    /// </summary>
    ValueTask RemoveGroupRule(LoadoutGroupRuleId ruleId);

    /// <summary>
    /// Makes the file that <paramref name="winner"/> provides at <paramref name="path"/> win that path whatever the
    /// group priorities say. A loadout holds at most one pin per path; pinning again replaces it.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="winner"/> is not a group of this loadout.</exception>
    ValueTask PinFileWinner(LoadoutId loadoutId, GamePath path, LoadoutItemGroupId winner);

    /// <summary>
    /// Removes the pin on <paramref name="path"/>, so priority decides the winner again. Does nothing when the path
    /// has no pin.
    /// </summary>
    ValueTask ClearFileWinner(LoadoutId loadoutId, GamePath path);

    /// <summary>
    /// Switches the groups on or off. Groups the user cannot toggle (required collection items, game-installed
    /// content, items inside a disabled collection) are left alone and returned with the reason. A restore point
    /// is written first so <c>loadout revert</c> and the undo history can bring the old switches back. A request
    /// that changes nothing writes nothing.
    /// </summary>
    ValueTask<ToggleResult> SetGroupsEnabled(LoadoutId loadoutId, IReadOnlyList<LoadoutItemId> groups, bool enabled);
}

/// <summary>What <see cref="ILoadoutManager.SetGroupsEnabled"/> did.</summary>
/// <param name="Changed">The groups whose switch was written.</param>
/// <param name="Skipped">The groups left alone, with why.</param>
public record ToggleResult(IReadOnlyList<LoadoutItemId> Changed, IReadOnlyList<(LoadoutItemId Id, string Reason)> Skipped);
