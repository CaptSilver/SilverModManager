using System.Collections.Concurrent;
using System.Diagnostics;
using DynamicData.Kernel;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Loadouts.Deployment;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;

/// <summary>
/// Deploys by copying files out of the file store into the game folders, and reads changes back
/// by hashing what is there.
/// </summary>
public sealed class CopyDeploymentBackend : IDeploymentBackend
{
    private readonly IFileStore _fileStore;
    private readonly IConnection _connection;
    private readonly ILogger<CopyDeploymentBackend> _logger;

    public CopyDeploymentBackend(IFileStore fileStore, IConnection connection, ILogger<CopyDeploymentBackend> logger)
    {
        _fileStore = fileStore;
        _connection = connection;
        _logger = logger;
    }

    /// <inheritdoc />
    public DeploymentBackendId Id => DeploymentBackendId.Copy;

    /// <inheritdoc />
    public bool UsesLooseStaging => false;

    /// <inheritdoc />
    public DeploymentPreflight Preflight(GameInstallation installation, GamePath root) => DeploymentPreflight.Accept("writes plain files");

    /// <inheritdoc />
    public IReadOnlyList<AbsolutePath> RequiredFilesystems(GameInstallation installation, GamePath root) => [];

    private static Loadout.ReadOnly RequireLoadout(DeploymentContext context, [System.Runtime.CompilerServices.CallerMemberName] string? phase = null)
    {
        return context.Loadout ?? throw new InvalidOperationException($"{phase} needs a loadout, but the context has none");
    }

    /// <inheritdoc />
    public async Task Backup(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var installation = context.Installation;
        var installMetadataId = context.MetadataId;
        // During ingest, new files that haven't been seen before are fed into the game's synchronizer to convert a
        // DiskStateEntry (hash, size, path) into some sort of LoadoutItem. By default, these are converted into a "LoadoutFile".
        // All Loadoutfile does, is say that this file is copied from the downloaded archives, that is, it's not generated
        // by any extension system.
        //
        // So the problem is, the ingest process has tagged all these new files as coming from the downloads, but likely
        // they've never actually been copied/compressed into the download folders. So if we need to restore them they won't exist.
        //
        // If a game wants other types of files to be backed up, they could do so with their own logic. But backing up a
        // IGeneratedFile is pointless, since when it comes time to restore that file we'll call file.Generate on it since
        // it's a generated file.

        // TODO: This may be slow for very large games when other games/mods already exist.
        // Backup the files that are new or changed
        var archivedFiles = new ConcurrentBag<ArchivedFileEntry>();
        var toRoot = new ConcurrentBag<FileIdentity>();
        // Nothing refers to a freshly packed copy until GameBackedUpFile.Root commits, and a collection that marks in
        // between would drop it before the apply deletes or overwrites the original. Each file is pinned before the
        // store is asked about it and the pins are released once the roots are committed.
        var pins = new ConcurrentBag<IDisposable>();

        var backupNodes = nodes.Where(static item => item.Value.Actions.HasFlag(Actions.BackupFile)).ToList();
        long filesChecked = 0;
        var totalFiles = backupNodes.Count;
        var totalBytes = backupNodes.Sum(static item => (long)item.Value.Disk.Size.Value);
        context.Job?.ReportProgress(SyncPhases.BackingUp, 0, totalFiles, 0, totalBytes);
        // Bytes only advance once a file is archived, so a file already in the store counts as done right away.
        long bytesAccountedFor = 0;

        try
        {
            await Parallel.ForEachAsync(backupNodes, async (item, _) =>
                {
                    var (gamePath, node) = item;

                    var path = installation.Locations.ToAbsolutePath(gamePath);
                    Debug.Assert(node.HaveDisk, "Node must have a disk entry to backup");

                    // The store is keyed by xxHash3, so a disk part of another kind throws here instead of being archived
                    // under a key that does not describe its bytes. A node the plan marks for backup has been read by then.
                    var diskIdentity = node.Disk.Identity;
                    pins.Add(FileStorePins.Pin(diskIdentity));
                    if (await _fileStore.HaveFile(diskIdentity))
                    {
                        // Already stored, but possibly only because something else referred to it for a while; the
                        // backup's pin is what keeps it once that goes.
                        toRoot.Add(diskIdentity);
                        context.Job?.ReportProgress(SyncPhases.BackingUp, Interlocked.Increment(ref filesChecked), totalFiles, Interlocked.Add(ref bytesAccountedFor, (long)node.Disk.Size.Value), totalBytes);
                        return;
                    }
                
                    var archivedFile = new ArchivedFileEntry(new NativeFileStreamFactory(path), diskIdentity, node.Disk.Size);

                    archivedFiles.Add(archivedFile);
                
                    // TODO: We should only pin game files, not override files as well.
                    // This check does not work as intended because the winning files is going to be a Loadout one, not a game one.
                    // if (node.SourceItemType == LoadoutSourceItemType.Game)
                    toRoot.Add(archivedFile.Identity);
                    context.Job?.ReportProgress(SyncPhases.BackingUp, Interlocked.Increment(ref filesChecked), totalFiles, Interlocked.Read(ref bytesAccountedFor), totalBytes);
                }
            );

            // PERFORMANCE: We deduplicate above with the HaveFile call.
            // The archive is written in one pass; the store reports how far it is, which fills the part of the bar the
            // files it already had did not.
            if (!archivedFiles.IsEmpty)
            {
                _logger.LogInformation("Archiving {Count} files ({Size}) into the file store", archivedFiles.Count,
                    BackupOverflow.FormatSize(Size.FromLong(archivedFiles.Sum(static file => (long)file.Size.Value))));
            }

            var packProgress = new BackupPackProgress(context.Job, _logger, totalFiles, totalBytes, Interlocked.Read(ref bytesAccountedFor));
            await _fileStore.BackupFiles(archivedFiles, deduplicate: false, progress: packProgress);
            context.Job?.ReportProgress(SyncPhases.BackingUp, totalFiles, totalFiles, totalBytes, totalBytes);

            await GameBackedUpFile.Root(_connection, installMetadataId, toRoot);
        }
        finally
        {
            foreach (var pin in pins) pin.Dispose();
        }
    }

    /// <inheritdoc />
    public void Ingest(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var loadout = RequireLoadout(context);
        var tx = context.Transaction;
        if (context.OverridesGroup is null)
            context.OverridesGroup = context.Synchronizer.GetOrCreateOverridesGroup(tx, loadout);
        var overridesGroupId = LoadoutOverridesGroupId.From(context.OverridesGroup.Value);

        foreach (var (path, node) in nodes)
        {
            if (!node.Actions.HasFlag(Actions.IngestFromDisk))
                continue;

            OverridesGroupItems.UpsertFile(tx, loadout, overridesGroupId, path, node.Disk.Identity, node.Disk.Size);
            tx.Add(node.Disk.EntityId, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
        }
    }

    /// <inheritdoc />
    public async Task AdaptLoadout(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var loadout = RequireLoadout(context);
        var intrinsicFiles = context.Synchronizer.IntrinsicFiles(loadout);
        foreach (var (path, node) in nodes)
        {
            if (!node.Actions.HasFlag(Actions.AdaptLoadout)) continue;
            if (node.SourceItemType != LoadoutSourceItemType.Intrinsic) throw new Exception("AdaptLoadout should only be called on intrinsic files");

            var instance = intrinsicFiles[path];
            var resolvedPath = context.Locations.ToAbsolutePath(path);
            await using var stream = resolvedPath.Read();
            await instance.Ingest(stream, loadout, context.SyncTree, context.Transaction);
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<GamePath> Delete(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var tx = context.Transaction;
        HashSet<GamePath> foldersWithDeletedFiles = [];
        var itemIndex = 0;
        
        var deleteFileCount = nodes.Sum(static x => x.Value.Actions.HasFlag(Actions.DeleteFromDisk) ? 1 : 0);
        
        // Delete files from disk
        foreach (var (path, node) in nodes)
        {
            if (!node.Actions.HasFlag(Actions.DeleteFromDisk))
                continue;

            context.Job?.ReportProgress(SyncPhases.Deleting, itemIndex, deleteFileCount);
            itemIndex++;

            var resolvedPath = context.Locations.ToAbsolutePath(path);
            _logger.LogTrace("Deleting {Path}", resolvedPath);
            resolvedPath.Delete();

            // Only delete the entry if we're not going to replace it
            if (!node.Actions.HasFlag(Actions.ExtractToDisk))
            {
                foldersWithDeletedFiles.Add(path.Parent);

                DiskStateEntries.Retract(tx, node);
            }
        }

        context.Job?.ReportProgress(SyncPhases.Deleting, deleteFileCount, deleteFileCount);
        return foldersWithDeletedFiles;
    }

    /// <inheritdoc />
    public async Task Extract(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var tx = context.Transaction;
        List<(FileIdentity Identity, AbsolutePath Path)> toExtract = [];
        
        foreach (var (path, node) in nodes)
        {
            if (!node.Actions.HasFlag(Actions.ExtractToDisk))
                continue;
            
            Debug.Assert(!node.Loadout.Identity.IsNone, "Loadout identity is empty, this should not happen");

            var resolvedPath = context.Locations.ToAbsolutePath(path);
            // Everything the app writes into a loadout is an xxHash3.
            toExtract.Add((node.Loadout.Identity, resolvedPath));
        }

        // Extract files to disk
        _logger.LogDebug("Extracting {Count} files to disk", toExtract.Count);
        
        if (toExtract.Count > 0)
        {
            await _fileStore.ExtractFiles(toExtract, CancellationToken.None, UpdateStatus);

            foreach (var (gamePath, node) in nodes)
            {
                if (!node.Actions.HasFlag(Actions.ExtractToDisk))
                    continue;

                var resolvedPath = context.Locations.ToAbsolutePath(gamePath);
                PlannedTimestamps.ApplyTo(context, gamePath, resolvedPath);
                var writeTimeUtc = new DateTimeOffset(resolvedPath.FileInfo.LastWriteTimeUtc);
                
                DeployedFileRows.Record(tx, context, gamePath, node, writeTimeUtc);
                ExecutableExtensions.ApplyTo(resolvedPath);
            }
        }

        void UpdateStatus((int Current, int Max) progress)
        {
            var (current, max) = progress;
            context.Job?.ReportProgress(SyncPhases.Deploying, current, max);
        }
    }

    /// <inheritdoc />
    public Task StampTimestamps(DeploymentContext context, IReadOnlyList<(GamePath Path, DateTimeOffset Mtime)> stamps)
    {
        PlannedTimestamps.Stamp(context, stamps);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task WriteIntrinsics(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var loadout = RequireLoadout(context);
        var intrinsicFiles = context.Synchronizer.IntrinsicFiles(loadout);
        foreach (var (path, node) in nodes)
        {
            if (!node.Actions.HasFlag(Actions.WriteIntrinsic)) continue;
            if (node.SourceItemType != LoadoutSourceItemType.Intrinsic) throw new Exception("WriteIntrinsic should only be called on intrinsic files");

            var instance = intrinsicFiles[path];
            // Rendered in memory first: a file that refuses to write must leave the previous one in place,
            // not an empty file (an empty Plugins.txt disables every plugin).
            using var rendered = new MemoryStream();
            await instance.Write(rendered, loadout, context.SyncTree);

            // Before the file is replaced: a store that refuses the bytes fails the apply with the previous file
            // still on disk. The record lands with the apply's transaction, so only for a write that landed.
            var bytes = rendered.ToArray();
            var hash = bytes.xxHash3();
            if (instance is IIntrinsicFileWithWriteRecord recording)
                await recording.RecordWrite(new IntrinsicWrite(bytes, loadout, context.Transaction));

            var resolvedPath = context.Locations.ToAbsolutePath(path);
            resolvedPath.Parent.CreateDirectory();

            // Replaced, not truncated: Create opens with O_TRUNC, which would truncate a staged file if the path is
            // still a link from an earlier state (a mod file that became a generated one, a loadout switch).
            // This happens after rendering so a generator can read the previous file; a missing file is fine.
            File.Delete(resolvedPath.ToString());
            await using (var stream = resolvedPath.Create())
            {
                stream.SetLength(0);
                rendered.Position = 0;
                await rendered.CopyToAsync(stream);
            }

            // Recorded like an extracted file. Without a row holding what was just written, the next index sees
            // a file that differs from the previous state, takes it for a change made outside the loadout and
            // ingests it instead of writing, so every other sync would be one behind.
            var writeTime = new DateTimeOffset(resolvedPath.FileInfo.LastWriteTimeUtc);
            DeployedFileRows.Record(context.Transaction, context, path, node, FileIdentity.XxHash3(hash), Size.FromLong(bytes.Length), writeTime);
        }
    }

    /// <inheritdoc />
    public void AddReifiedDeletes(DeploymentContext context, IReadOnlyDictionary<GamePath, SyncNode> nodes)
    {
        var loadout = RequireLoadout(context);
        var tx = context.Transaction;

        foreach (var (path, node) in nodes)
        {
            if (!node.Actions.HasFlag(Actions.AddReifiedDelete))
                continue;
            
            if (context.OverridesGroup is null)
                context.OverridesGroup = context.Synchronizer.GetOrCreateOverridesGroup(tx, loadout);

            OverridesGroupItems.AddReifiedDelete(tx, loadout, LoadoutOverridesGroupId.From(context.OverridesGroup.Value), path);
        }
    }

    /// <inheritdoc />
    public void CleanDirectories(DeploymentContext context, IReadOnlyCollection<GamePath> directoriesWithDeletions, Entities<DiskStateEntry.ReadOnly> newDiskState)
    {
        var processedDirectories = new HashSet<GamePath>();
        var directoriesToDelete = new HashSet<GamePath>();
        var directoriesInUse = new HashSet<GamePath>();
        
        // Build set of directories that are in use (are ancestors of at least one file)
        foreach (var fileEntry in newDiskState)
        {
            var path = (GamePath)fileEntry.Path;
            var parent = path.Parent;
            var rootComponent = parent.GetRootComponent;
        
            // Add all parent directories to the set
            while (parent != rootComponent)
            {
                directoriesInUse.Add(parent);
                parent = parent.Parent;
            }
        }
        
        // Find the highest directory not in use for each deletion 
        foreach (var dirWithDeletion in directoriesWithDeletions)
        {
            var rootComponent = dirWithDeletion.GetRootComponent;
            GamePath? highestEmptyDirectory = null;
            
            var currentParentDir = dirWithDeletion;

            while (currentParentDir != rootComponent)
            {
                if (processedDirectories.Contains(currentParentDir))
                {
                    highestEmptyDirectory = null;
                    break;
                }
                
                // Check if directory contains files or is a parent of directories with files
                if (directoriesInUse.Contains(currentParentDir))
                {
                    break;
                }

                processedDirectories.Add(currentParentDir);
                highestEmptyDirectory = currentParentDir;
                currentParentDir = currentParentDir.Parent;
            }

            if (highestEmptyDirectory != null)
                directoriesToDelete.Add(highestEmptyDirectory.Value);
        }

        foreach (var dir in directoriesToDelete)
        {
            var absolutePath = context.Locations.ToAbsolutePath(dir);
            if (!absolutePath.DirectoryExists()) continue;

            // Filtered files (saves, shader caches) never enter the disk state, so "no tracked file
            // underneath" does not mean "empty". Deleting recursively would take them with it.
            if (absolutePath.EnumerateFiles(recursive: true).Any()) continue;

            // Could have other empty directories as children, so we need to delete recursively
            absolutePath.DeleteDirectory(recursive: true);
            context.EmptyFoldersRemoved++;
            _logger.LogInformation("Removed the empty folder {Folder}", absolutePath);
        }
    }
}
