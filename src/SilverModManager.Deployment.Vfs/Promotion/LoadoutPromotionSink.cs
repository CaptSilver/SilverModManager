using SilverModManager.Abstractions.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Deployment.Vfs;

/// <summary>
/// Puts staged files in the file store and records them, and the names the game deleted, in the
/// loadout's Overrides group with the same rules the copy backend uses for changes it finds on disk.
/// </summary>
/// <remarks>
/// A path relative to the mounted folder becomes a path under that folder's game path: a mount over <c>Game/Data</c>
/// promotes <c>textures/x.dds</c> to <c>Game/Data/textures/x.dds</c>.
/// </remarks>
public sealed class LoadoutPromotionSink : IPromotionSink
{
    private readonly IFileStore _fileStore;
    private readonly IConnection _connection;

    public LoadoutPromotionSink(IFileStore fileStore, IConnection connection)
    {
        _fileStore = fileStore;
        _connection = connection;
    }

    public async Task Backup(IReadOnlyList<(FileIdentity Identity, Size Size, IStreamFactory Stream)> files, CancellationToken token = default)
    {
        var missing = new List<ArchivedFileEntry>();
        var seen = new HashSet<FileIdentity>();
        foreach (var (identity, size, stream) in files)
        {
            if (!seen.Add(identity)) continue;
            if (await _fileStore.HaveFile(identity)) continue;
            missing.Add(new ArchivedFileEntry(stream, identity, size));
        }

        // The haves were filtered above and the caller verified the hashes, so the store has nothing to re-check.
        await _fileStore.BackupFiles(missing, deduplicate: false, token);
    }

    public async Task Record(LoadoutId loadoutId, GamePath root, IReadOnlyList<PromotedFile> files, IReadOnlyList<RelativePath> deleted, CancellationToken token = default)
    {
        var loadout = Loadout.Load(_connection.Db, loadoutId);
        if (!loadout.IsValid()) throw new InvalidOperationException($"Loadout {loadoutId} does not exist, so staged files cannot be recorded in it");

        var synchronizer = (ALoadoutSynchronizer)loadout.InstallationInstance.GetGame().Synchronizer;
        var promotedPaths = new HashSet<string>(files.Select(f => f.Path.ToString()), StringComparer.OrdinalIgnoreCase);

        using var tx = _connection.BeginTransaction();
        var overrides = synchronizer.GetOrCreateOverridesGroup(tx, loadout);
        foreach (var file in files)
        {
            var path = root / file.Path;

            // The game recreated a name it had deleted. Writing a hash onto the DeletedFile row, as
            // UpsertFile would, leaves a row that is still a delete, so the file would never deploy.
            var existing = OverridesGroupItems.FindAtPath(loadout, overrides, path);
            if (existing.HasValue && existing.Value.TryGetAsDeletedFile(out _))
            {
                tx.Delete(existing.Value, recursive: false);
                OverridesGroupItems.AddFile(tx, loadout, overrides, path, file.Identity, file.Size);
                continue;
            }

            OverridesGroupItems.UpsertFile(tx, loadout, overrides, path, file.Identity, file.Size);
        }
        foreach (var path in deleted)
        {
            if (promotedPaths.Contains(path.ToString())) continue;
            OverridesGroupItems.AddReifiedDelete(tx, loadout, overrides, root / path);
        }
        await tx.Commit();
    }
}
