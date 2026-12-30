using SilverModManager.Sdk.Hashes;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Sdk.Native;

namespace SilverModManager.Deployment.Vfs;

/// <summary>
/// The merged view of the game directory as an inode tree with case-insensitive lookup. Nothing
/// mounts it yet. Built with a <see cref="StagingDirectory"/>, every change lands there: a file from
/// the backing directory or the loadout is copied into staging the first time it is written, created
/// files and directories are made there, and names that are deleted or renamed away are recorded as
/// whiteouts. The backing directory and the loose store are only ever opened for reading. Built without
/// one the tree is read-only and changes fail with EROFS.
/// </summary>
public sealed class VfsTree : IVfsOperations, IDisposable
{
    // Served files that were not scanned (staged ones) are 0644; directories are 0755.
    private const uint RegularFileMode = 0x8000 | 0x1A4;
    private const uint DirectoryMode = 0x4000 | 0x1ED;
    private const ulong DirectorySize = 4096;

    private readonly object _gate = new();
    private readonly InodeTable _inodes = new();
    private readonly Dictionary<ulong, VfsNode> _byIno = new();
    private readonly VfsDirectory _root;
    private readonly DateTimeOffset _created = DateTimeOffset.UtcNow;
    private readonly VfsCachePolicy _policy;
    private StagingDirectory? _staging;
    private DirectoryHandle? _ownedBacking;
    private ulong _readOnlyBlocks;
    private readonly Dictionary<string, RelativePath> _whiteouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RelativePath> _directoryWhiteouts = new(StringComparer.OrdinalIgnoreCase);

    // Every spelling Lookup was asked for, per directory and folded name. The kernel caches a
    // negative or positive entry per exact spelling, so a change has to drop all of them.
    private const int MaxSpellingsPerName = 8;
    private readonly Dictionary<(ulong Parent, VfsNameKey Key), List<string>> _spellings = new();

    /// <summary>
    /// Told about every change the kernel's caches would not see on their own. Null until a mount sets
    /// it after the session is up; the mount clears it again on unmount.
    /// </summary>
    public IVfsInvalidationSink? Invalidation { get; set; }

    /// <summary>Where broken-invariant reports go. Nothing is logged until a mount sets it.</summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;

    private VfsTree(VfsCachePolicy policy)
    {
        _policy = policy;
        _root = NewDirectory(IVfsOperations.RootInode, IVfsOperations.RootInode, "", lower: true);
        _byIno[_root.Ino] = _root;
    }

    /// <summary>
    /// Builds the tree from the game's own directory, then lays <paramref name="sources"/> over it
    /// in order. Directory spellings come from the first insertion; a later source for the same name
    /// replaces the node, never its spelling. A <see cref="VfsSourceKind.Hidden"/> source removes
    /// what is there, and does nothing if nothing is.
    /// </summary>
    /// <param name="backingRoot">
    /// The directory <paramref name="backing"/> was scanned from; backing files are served from a handle the tree
    /// opens on it. That handle has no symlinks attached, so nothing under a symlinked directory or a symlinked file
    /// can be opened; a tree over a folder with links is built from a scanned <see cref="DirectoryHandle"/>.
    /// </param>
    /// <param name="backing">What the scanner found under <paramref name="backingRoot"/>.</param>
    public static VfsTree Build(AbsolutePath backingRoot, IReadOnlyList<BackingEntry> backing, IReadOnlyList<VfsFileSource> sources, VfsCachePolicy policy)
        => Build(backingRoot, backing, sources, null, policy);

    public static VfsTree Build(AbsolutePath backingRoot, IReadOnlyList<BackingEntry> backing, IReadOnlyList<VfsFileSource> sources, StagingDirectory? staging, VfsCachePolicy policy)
    {
        // The tree opens the folder itself and closes it with the tree; an empty folder needs no handle.
        var handle = backing.Count == 0 ? null : DirectoryHandle.Open(backingRoot);
        var tree = BuildCore(handle, backingRoot, backing, sources, staging, policy);
        tree._ownedBacking = handle;
        return tree;
    }

    /// <summary>
    /// Builds the tree over a directory held open by descriptor. The caller keeps the handle open for
    /// as long as the tree serves files, and closes it.
    /// </summary>
    public static VfsTree Build(DirectoryHandle backing, IReadOnlyList<BackingEntry> entries, IReadOnlyList<VfsFileSource> sources, StagingDirectory? staging, VfsCachePolicy policy)
        => BuildCore(backing, backing.Root, entries, sources, staging, policy);

    public static VfsTree Build(DirectoryHandle backing, IReadOnlyList<BackingEntry> entries, IReadOnlyList<VfsFileSource> sources, VfsCachePolicy policy)
        => BuildCore(backing, backing.Root, entries, sources, null, policy);

    private static VfsTree BuildCore(DirectoryHandle? backing, AbsolutePath backingRoot, IReadOnlyList<BackingEntry> entries, IReadOnlyList<VfsFileSource> sources, StagingDirectory? staging, VfsCachePolicy policy)
    {
        var tree = new VfsTree(policy)
        {
            _staging = staging,
            // Read-only trees may be mounted over backingRoot itself, so sample its block count before mounting.
            _readOnlyBlocks = staging is null ? QuerySpace(backingRoot, readOnly: true).Blocks : 0,
        };
        foreach (var entry in entries)
        {
            if (backing is null) throw new ArgumentException("Backing entries need the directory they were scanned from.", nameof(entries));
            tree.InsertBacking(backing, entry);
        }
        foreach (var source in sources) tree.Insert(source);
        if (staging is not null) tree.LayerStaging(staging);
        return tree;
    }

    // Whiteouts hide what the lower layers provide; what the game has staged goes on top of that, so
    // a name that was deleted and then created again shows the new file.
    private void LayerStaging(StagingDirectory staging)
    {
        foreach (var whiteout in staging.ReadWhiteouts())
        {
            _whiteouts[whiteout.ToString()] = whiteout;
            Insert(new VfsFileSource(whiteout, VfsSourceKind.Hidden, null, Size.Zero, FileIdentity.None));
        }

        foreach (var whiteout in staging.ReadDirectoryWhiteouts())
        {
            _directoryWhiteouts[whiteout.ToString()] = whiteout;
            Insert(new VfsFileSource(whiteout, VfsSourceKind.Hidden, null, Size.Zero, FileIdentity.None));
        }

        foreach (var entry in staging.Scan())
        {
            if (entry.IsDirectory)
            {
                var directory = _root;
                var currentPath = "";
                foreach (var segment in entry.Path.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    currentPath = currentPath.Length == 0 ? segment : $"{currentPath}/{segment}";
                    directory = EnsureDirectory(directory, segment, lower: _directoryWhiteouts.ContainsKey(currentPath));
                    if (directory.DisplayName != segment) directory.StagedName ??= segment;
                }
            }
            else
            {
                Insert(new VfsFileSource(entry.Path, VfsSourceKind.Staged, entry.RealPath, entry.Size, FileIdentity.None, FromStaging: true));
            }
        }
    }

    private void InsertBacking(DirectoryHandle root, BackingEntry entry)
    {
        var segments = entry.Path.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new ArgumentException("A backing entry needs a non-empty path.", nameof(entry));

        if (!entry.IsDirectory)
        {
            Insert(VfsFileSource.FromBacking(root, entry), entry);
            return;
        }

        var directory = _root;
        foreach (var segment in segments) directory = EnsureDirectory(directory, segment, lower: true);
    }

    // The child directory called name, made if it is not there. A file standing in its place gives way, keeping its spelling.
    private VfsDirectory EnsureDirectory(VfsDirectory parent, string segment, bool lower)
    {
        var key = new VfsNameKey(segment);
        if (parent.Children.TryGetValue(key, out var child) && child is VfsDirectory existingDirectory) return existingDirectory;

        var name = child?.DisplayName ?? segment;
        if (child is not null) Unindex(child);
        var created = NewDirectory(_inodes.GetOrAdd(parent.Ino, key), parent.Ino, name, lower);
        parent.Children[key] = created;
        _byIno[created.Ino] = created;
        return created;
    }

    private void Insert(VfsFileSource source, BackingEntry? scanned = null)
    {
        var segments = source.Path.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new ArgumentException("A source needs a non-empty path.", nameof(source));

        var directory = _root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var key = new VfsNameKey(segments[i]);
            if (directory.Children.TryGetValue(key, out var child) && child is VfsDirectory childDirectory)
            {
                directory = childDirectory;
                continue;
            }

            // Hiding or retiming something below a directory that is not there touches nothing.
            if (source.Kind is VfsSourceKind.Hidden or VfsSourceKind.Retimed) return;

            directory = EnsureDirectory(directory, segments[i], lower: !source.FromStaging);
        }

        var leafKey = new VfsNameKey(segments[^1]);
        directory.Children.TryGetValue(leafKey, out var existing);

        if (source.Kind == VfsSourceKind.Hidden)
        {
            if (existing is null) return;
            Unindex(existing);
            directory.Children.Remove(leafKey);
            return;
        }

        // The real file keeps its node and its bytes; only the time it reports changes.
        if (source.Kind == VfsSourceKind.Retimed)
        {
            if (existing is VfsFile { Backing: not null } real) real.Source = real.Source with { MTime = source.MTime };
            return;
        }

        if (existing is not null) Unindex(existing);
        var file = new VfsFile
        {
            Ino = _inodes.GetOrAdd(directory.Ino, leafKey),
            ParentIno = directory.Ino,
            DisplayName = existing?.DisplayName ?? segments[^1],
            Source = source,
            Backing = scanned,
            Shadows = source.FromStaging && (existing is not null || _whiteouts.ContainsKey(source.Path.ToString())),
        };
        directory.Children[leafKey] = file;
        _byIno[file.Ino] = file;
    }

    private static VfsDirectory NewDirectory(ulong ino, ulong parent, string name, bool lower) => new()
    {
        Lower = lower,
        Ino = ino,
        ParentIno = parent,
        DisplayName = name,
    };

    // Drops a replaced or hidden node and everything below it from the inode index; the
    // (parent, name) numbers stay in the table.
    private void Unindex(VfsNode node)
    {
        _byIno.Remove(node.Ino);
        if (node is not VfsDirectory directory) return;
        foreach (var child in directory.Children.Values) Unindex(child);
    }

    private VfsEntry EntryFor(VfsNode node)
    {
        var attr = AttrFor(node);
        return new VfsEntry(node.Ino, attr, _policy.EntryTtl, _policy.AttrTtl);
    }

    private VfsAttr AttrFor(VfsNode node)
    {
        if (node is not VfsFile file)
        {
            var directory = (VfsDirectory)node;
            var subdirectories = (uint)directory.Children.Values.Count(c => c is VfsDirectory);
            var mode = directory.Mode is { } set ? 0x4000 | (set & 0xFFF) : DirectoryMode;
            return new VfsAttr(node.Ino, mode, DirectorySize, directory.MTime ?? _created, _created, 2 + subdirectories);
        }

        // A staged file changes under the tree, so its numbers are read from disk each time.
        if (file.Source is { FromStaging: true, RealPath: { } staged }
            && LibcStat.TryStat(staged.ToString(), out var stat) == 0)
            return new VfsAttr(node.Ino, stat.Mode, (ulong)stat.Size, stat.MTime, stat.CTime, 1);

        if (file.Backing is { } scanned)
            return new VfsAttr(node.Ino, scanned.Mode, scanned.Size.Value, file.Source.MTime ?? scanned.MTime, file.Source.MTime ?? scanned.CTime, 1);

        var source = file.Source;
        var (mtime, ctime) = TimesOf(source);
        return new VfsAttr(node.Ino, RegularFileMode, source.Size.Value, mtime, ctime, 1);
    }

    // A served file's times are the real file's, unless the source carries a planned time (a game that orders
    // its plugins by file time). One with no real file behind it (or one that vanished) reports when the tree
    // was built.
    private (DateTimeOffset MTime, DateTimeOffset CTime) TimesOf(VfsFileSource source)
    {
        if (source.MTime is { } planned) return (planned, planned);
        if (source.Backing is { } backing)
            return backing.Stat(source.Path) is { } stat ? (stat.MTime, stat.CTime) : (_created, _created);
        if (source.RealPath is not { } real) return (_created, _created);
        var info = new FileInfo(real.ToString());
        if (!info.Exists) return (_created, _created);
        return (info.LastWriteTimeUtc, info.LastWriteTimeUtc);
    }

    public VfsResult<VfsEntry> Lookup(ulong parent, string name)
    {
        lock (_gate)
        {
            if (!TryGetDirectory(parent, out var directory, out var directoryError)) return VfsResult<VfsEntry>.Failure(directoryError);
            RecordSpelling(parent, name);
            // A missing name is a negative entry (inode 0), which the kernel may cache for NegativeTtl.
            return directory.Children.TryGetValue(new VfsNameKey(name), out var child)
                ? VfsResult<VfsEntry>.Success(EntryFor(child))
                : VfsResult<VfsEntry>.Success(new VfsEntry(0, default, _policy.NegativeTtl, TimeSpan.Zero));
        }
    }

    // Callers hold the lock.
    private void RecordSpelling(ulong parent, string name)
    {
        var key = (parent, new VfsNameKey(name));
        if (!_spellings.TryGetValue(key, out var seen)) _spellings[key] = seen = new List<string>();
        if (seen.Contains(name, StringComparer.Ordinal)) return;
        seen.Add(name);
        if (seen.Count > MaxSpellingsPerName) seen.RemoveAt(0);
    }

    // The name the kernel used is always dropped, even if Lookup never saw it. Callers hold the lock.
    private void InvalidateName(ulong parent, string name)
    {
        if (Invalidation is not { } sink) return;
        RecordSpelling(parent, name);
        foreach (var spelling in _spellings[(parent, new VfsNameKey(name))].ToArray()) sink.InvalidateEntry(parent, spelling);
    }

    // Callers hold the lock.
    private void InvalidateInode(ulong ino) => Invalidation?.InvalidateInode(ino);

    internal VfsNode? NodeForTesting(ulong ino)
    {
        lock (_gate) return _byIno.GetValueOrDefault(ino);
    }

    // Inode numbers are kept for the life of the tree, so there is no per-lookup count to release.
    public void Forget(ulong ino, ulong lookups) { }

    public TimeSpan AttrTtl => _policy.AttrTtl;

    public VfsResult<VfsAttr> GetAttr(ulong ino)
    {
        lock (_gate)
        {
            return _byIno.TryGetValue(ino, out var node)
                ? VfsResult<VfsAttr>.Success(AttrFor(node))
                : VfsResult<VfsAttr>.Failure(Errno.ENOENT);
        }
    }

    public VfsResult<VfsDirPage> ReadDirPlus(ulong ino, ulong offset, int maxEntries)
    {
        lock (_gate)
        {
            if (!TryGetDirectory(ino, out var directory, out var directoryError)) return VfsResult<VfsDirPage>.Failure(directoryError);

            // Offsets are positions in the name-sorted listing, so a page can resume where the last ended.
            var entries = directory.Children.Values
                .OrderBy(c => c.DisplayName, StringComparer.Ordinal)
                .Select((c, index) => new VfsDirEntry(c.DisplayName, EntryFor(c), (ulong)index + 1))
                .Skip((int)Math.Min(offset, int.MaxValue))
                .Take(Math.Max(maxEntries, 0))
                .ToArray();
            return VfsResult<VfsDirPage>.Success(new VfsDirPage(entries));
        }
    }

    public VfsResult<VfsOpenFile> Open(ulong ino, VfsOpenFlags flags)
    {
        var writing = (flags & (VfsOpenFlags.Write | VfsOpenFlags.Truncate | VfsOpenFlags.Append)) != 0;
        if (writing && _staging is null) return VfsResult<VfsOpenFile>.Failure(Errno.EROFS);

        VfsFile node;
        lock (_gate)
        {
            if (!_byIno.TryGetValue(ino, out var found)) return VfsResult<VfsOpenFile>.Failure(Errno.ENOENT);
            if (found is not VfsFile file) return VfsResult<VfsOpenFile>.Failure(Errno.EISDIR);
            node = file;
        }

        try
        {
            // Truncating throws the old bytes away, so there is nothing worth copying up.
            if (writing && EnsureStaged(node, copyContents: (flags & VfsOpenFlags.Truncate) == 0) is { } error)
                return VfsResult<VfsOpenFile>.Failure(error);

            VfsFileSource source;
            lock (_gate) source = node.Source;
            // Only a staged file is ever opened for writing; the backing directory and the loose store are read-only here.
            // A backing file is opened through the descriptor: its folder's path may lead to the mount by now.
            if (source.Backing is null && source.RealPath is null) return VfsResult<VfsOpenFile>.Failure(Errno.EIO);
            var handle = source.Backing is { } backing
                ? backing.OpenFile(source.Path, FileAccess.Read)
                : File.OpenHandle(source.RealPath.GetValueOrDefault().ToString(), FileMode.Open, writing ? FileAccess.ReadWrite : FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                if ((flags & VfsOpenFlags.Truncate) != 0) RandomAccess.SetLength(handle, 0);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            return VfsResult<VfsOpenFile>.Success(new VfsOpenFile
            {
                Ino = ino,
                Handle = handle,
                RealPath = source.RealPath.GetValueOrDefault(),
                Writable = writing,
                KeepCache = _policy.KeepCache,
                Node = node,
                FromStaging = source.FromStaging,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult<VfsOpenFile>.Failure(ErrnoOf(ex)); }
    }

    private static Errno ErrnoOf(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => Errno.ENOENT,
        UnauthorizedAccessException => Errno.EACCES,
        _ => Errno.EIO,
    };

    public VfsResult<VfsReadReply> Read(VfsOpenFile file, ulong offset, int size)
    {
        if (size < 0) return VfsResult<VfsReadReply>.Failure(Errno.EINVAL);

        try
        {
            var handle = RefreshReadHandle(file);
            var length = (ulong)RandomAccess.GetLength(handle);
            var available = offset >= length ? 0 : length - offset;
            return VfsResult<VfsReadReply>.Success(VfsReadReply.FromHandle(handle, offset, (int)Math.Min((ulong)size, available)));
        }
        catch (ObjectDisposedException)
        {
            return VfsResult<VfsReadReply>.Failure(Errno.EBADF);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return VfsResult<VfsReadReply>.Failure(ErrnoOf(ex));
        }
    }

    // If a read-only handle was opened before copy-on-write moved the inode to staging, switch it to
    // the staged copy so reads see subsequent writes through other handles to the same inode.
    private Microsoft.Win32.SafeHandles.SafeFileHandle RefreshReadHandle(VfsOpenFile file)
    {
        if (file.Writable) return file.Handle;

        Microsoft.Win32.SafeHandles.SafeFileHandle currentHandle;
        AbsolutePath? stagedPath = null;
        lock (_gate)
        {
            currentHandle = file.Handle;
            if (!file.Released
                && !file.FromStaging
                && _byIno.TryGetValue(file.Ino, out var found)
                && found is VfsFile node
                && (file.Node is null || ReferenceEquals(file.Node, node))
                && node.Source is { FromStaging: true, RealPath: { } real }
                && file.RealPath != real)
            {
                stagedPath = real;
            }
        }

        if (stagedPath is not { } target) return currentHandle;

        var reopened = File.OpenHandle(target.ToString(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var switched = false;
        try
        {
            lock (_gate)
            {
                if (!file.Released && !file.FromStaging && file.RealPath != target)
                {
                    file.SwitchHandle(reopened, target);
                    switched = true;
                    return reopened;
                }
                return file.Handle;
            }
        }
        finally
        {
            if (!switched) reopened.Dispose();
        }
    }

    public VfsResult Release(VfsOpenFile file)
    {
        List<Microsoft.Win32.SafeHandles.SafeFileHandle> handles;
        lock (_gate) handles = file.TakeHandlesForRelease();
        foreach (var handle in handles) handle.Dispose();
        return VfsResult.Success;
    }

    public VfsResult<VfsStatFs> StatFs()
    {
        ulong files;
        lock (_gate) files = (ulong)_byIno.Count;

        var (blocks, blocksFree) = _staging is { } staging
            ? QuerySpace(staging.Root, readOnly: false)
            : (_readOnlyBlocks, 0UL);
        return VfsResult<VfsStatFs>.Success(new VfsStatFs(DirectorySize, blocks, blocksFree, files));
    }

    private static (ulong Blocks, ulong BlocksFree) QuerySpace(AbsolutePath path, bool readOnly)
    {
        var probe = FindExistingDirectory(path);
        if (probe is not { } directory) return (0, 0);

        try
        {
            var drive = new DriveInfo(directory.ToString());
            var totalBytes = (ulong)Math.Max(0L, drive.TotalSize);
            var blocks = totalBytes / DirectorySize;
            if (readOnly) return (blocks, 0);

            var freeBytes = (ulong)Math.Max(0L, drive.AvailableFreeSpace);
            return (blocks, Math.Min(freeBytes / DirectorySize, blocks));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (0, 0);
        }
    }

    private static AbsolutePath? FindExistingDirectory(AbsolutePath path)
    {
        if (path == default) return null;
        var probe = path;
        while (!probe.DirectoryExists())
        {
            var parent = probe.Parent;
            if (parent == probe) return null;
            probe = parent;
        }
        return probe;
    }

    public VfsResult<int> Write(VfsOpenFile file, ulong offset, ReadOnlySpan<byte> data)
    {
        if (!file.Writable) return VfsResult<int>.Failure(Errno.EACCES);
        Debug.Assert(_staging is not null && _staging.Contains(file.RealPath), "A write must only ever reach a file under the staging directory.");

        try
        {
            RandomAccess.Write(file.Handle, data, (long)offset);
            return VfsResult<int>.Success(data.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult<int>.Failure(ErrnoOf(ex)); }
    }

    public VfsResult<VfsAttr> SetAttr(ulong ino, VfsSetAttr change)
    {
        VfsFile node;
        lock (_gate)
        {
            if (!_byIno.TryGetValue(ino, out var found)) return VfsResult<VfsAttr>.Failure(Errno.ENOENT);
            var nothing = change is { Size: null, MTime: null, Mode: null };
            if (nothing) return VfsResult<VfsAttr>.Success(AttrFor(found));

            // A directory has no file to stage, so its mode and time are kept in the tree and served from there.
            if (found is VfsDirectory directory)
            {
                if (change.Size is not null) return VfsResult<VfsAttr>.Failure(Errno.EISDIR);
                if (change.Mode is { } directoryMode) directory.Mode = directoryMode;
                if (change.MTime is { } directoryTime) directory.MTime = directoryTime;
                InvalidateInode(ino);
                return VfsResult<VfsAttr>.Success(AttrFor(directory));
            }
            node = (VfsFile)found;
        }

        if (_staging is null) return VfsResult<VfsAttr>.Failure(Errno.EROFS);

        try
        {
            if (EnsureStaged(node, copyContents: true) is { } error) return VfsResult<VfsAttr>.Failure(error);

            lock (_gate)
            {
                if (!TryRealPath(node.Source, out var realPath)) return VfsResult<VfsAttr>.Failure(Errno.EIO);
                var real = realPath.ToString();
                if (change.Size is { } size)
                {
                    using var handle = File.OpenHandle(real, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    RandomAccess.SetLength(handle, (long)size);
                }
                if (change.Mode is { } mode) File.SetUnixFileMode(real, (UnixFileMode)(mode & 0xFFF));
                if (change.MTime is { } mtime) File.SetLastWriteTimeUtc(real, mtime.UtcDateTime);
                if (change.Size is not null) InvalidateInode(ino);
                return VfsResult<VfsAttr>.Success(AttrFor(node));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult<VfsAttr>.Failure(ErrnoOf(ex)); }
    }

    public VfsResult<(VfsEntry Entry, VfsOpenFile File)> Create(ulong parent, string name, uint mode, VfsOpenFlags flags)
    {
        if (_staging is null) return VfsResult<(VfsEntry, VfsOpenFile)>.Failure(Errno.EROFS);
        if (!IsValidName(name)) return VfsResult<(VfsEntry, VfsOpenFile)>.Failure(Errno.EINVAL);

        lock (_gate)
        {
            if (!TryGetDirectory(parent, out var directory, out var directoryError)) return VfsResult<(VfsEntry, VfsOpenFile)>.Failure(directoryError);
            var key = new VfsNameKey(name);
            if (directory.Children.ContainsKey(key)) return VfsResult<(VfsEntry, VfsOpenFile)>.Failure(Errno.EEXIST);

            var relative = PathOf(directory, name);
            var real = _staging.PathFor(StagedPathOf(directory, name));
            try
            {
                real.Parent.CreateDirectory();
                var handle = File.OpenHandle(real.ToString(), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                bool shadows;
                try
                {
                    File.SetUnixFileMode(real.ToString(), (UnixFileMode)(mode & 0xFFF));
                    shadows = RemoveWhiteout(_staging, relative);
                    RemoveDirectoryWhiteout(_staging, relative);
                }
                catch
                {
                    handle.Dispose();
                    try
                    {
                        if (real.FileExists) File.Delete(real.ToString());
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger.LogWarning(ex, "Could not remove partial staged file {Path} after Create failed", real);
                    }
                    throw;
                }

                var file = new VfsFile
                {
                    Ino = _inodes.GetOrAdd(directory.Ino, key),
                    ParentIno = directory.Ino,
                    DisplayName = name,
                    Source = new VfsFileSource(relative, VfsSourceKind.Staged, real, Size.Zero, FileIdentity.None, FromStaging: true),
                    Shadows = shadows,
                };
                directory.Children[key] = file;
                _byIno[file.Ino] = file;
                InvalidateName(directory.Ino, name);

                var open = new VfsOpenFile { Ino = file.Ino, Handle = handle, RealPath = real, Writable = true, KeepCache = _policy.KeepCache, Node = file, FromStaging = true };
                return VfsResult<(VfsEntry, VfsOpenFile)>.Success((EntryFor(file), open));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult<(VfsEntry, VfsOpenFile)>.Failure(ErrnoOf(ex)); }
        }
    }

    // The mode is not kept: a directory's attributes are the same for every directory the tree serves.
    public VfsResult<VfsEntry> MkDir(ulong parent, string name, uint mode)
    {
        if (_staging is null) return VfsResult<VfsEntry>.Failure(Errno.EROFS);
        if (!IsValidName(name)) return VfsResult<VfsEntry>.Failure(Errno.EINVAL);

        lock (_gate)
        {
            if (!TryGetDirectory(parent, out var directory, out var directoryError)) return VfsResult<VfsEntry>.Failure(directoryError);
            var key = new VfsNameKey(name);
            if (directory.Children.ContainsKey(key)) return VfsResult<VfsEntry>.Failure(Errno.EEXIST);

            var relative = PathOf(directory, name);
            bool lower;
            try
            {
                _staging.PathFor(StagedPathOf(directory, name)).CreateDirectory();
                lower = RemoveDirectoryWhiteout(_staging, relative);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult<VfsEntry>.Failure(ErrnoOf(ex)); }

            var created = NewDirectory(_inodes.GetOrAdd(directory.Ino, key), directory.Ino, name, lower: lower);
            directory.Children[key] = created;
            _byIno[created.Ino] = created;
            InvalidateName(directory.Ino, name);
            return VfsResult<VfsEntry>.Success(EntryFor(created));
        }
    }

    public VfsResult Unlink(ulong parent, string name)
    {
        if (_staging is null) return VfsResult.Failure(Errno.EROFS);

        lock (_gate)
        {
            if (!TryGetChild(parent, name, out var directory, out var node, out var error)) return VfsResult.Failure(error);
            if (node is not VfsFile file) return VfsResult.Failure(Errno.EISDIR);

            var source = file.Source;
            var relative = PathOf(node);
            // Looked up before the whiteout is written, so a broken source leaves nothing half done.
            AbsolutePath staged = default;
            if (source.FromStaging && !TryRealPath(source, out staged)) return VfsResult.Failure(Errno.EIO);
            try
            {
                // The name must stay gone after a remount, so the whiteout is written before anything is deleted.
                if (!source.FromStaging || file.Shadows) AddWhiteout(_staging, relative);
                if (source.FromStaging) File.Delete(staged.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult.Failure(ErrnoOf(ex)); }

            Detach(directory, node);
            InvalidateName(directory.Ino, name);
            return VfsResult.Success;
        }
    }

    public VfsResult RmDir(ulong parent, string name)
    {
        if (_staging is null) return VfsResult.Failure(Errno.EROFS);

        lock (_gate)
        {
            if (!TryGetChild(parent, name, out var directory, out var node, out var error)) return VfsResult.Failure(error);
            if (node is not VfsDirectory removed) return VfsResult.Failure(Errno.ENOTDIR);
            if (removed.Children.Count > 0) return VfsResult.Failure(Errno.ENOTEMPTY);

            var relative = PathOf(node);
            try
            {
                if (removed.Lower) AddDirectoryWhiteout(_staging, relative);
                var staged = _staging.PathFor(StagedPathOf(node));
                if (staged.DirectoryExists()) Directory.Delete(staged.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult.Failure(ErrnoOf(ex)); }

            Detach(directory, node);
            InvalidateName(directory.Ino, name);
            return VfsResult.Success;
        }
    }

    public VfsResult Rename(ulong parent, string name, ulong newParent, string newName)
    {
        if (_staging is null) return VfsResult.Failure(Errno.EROFS);
        if (!IsValidName(newName)) return VfsResult.Failure(Errno.EINVAL);

        // A file from below staging is copied up under its old name first, which takes the long copy
        // out of the lock; what is left to do is the same plain rename a staged file gets.
        VfsFile? toCopy = null;
        lock (_gate)
        {
            if (TryGetChild(parent, name, out _, out var found, out _) && found is VfsFile { Source.FromStaging: false } unstaged) toCopy = unstaged;
        }
        if (toCopy is not null)
        {
            try { if (EnsureStaged(toCopy, copyContents: true) is { } copyError) return VfsResult.Failure(copyError); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult.Failure(ErrnoOf(ex)); }
        }

        lock (_gate)
        {
            if (!TryGetChild(parent, name, out var fromDirectory, out var node, out var error)) return VfsResult.Failure(error);
            if (!TryGetDirectory(newParent, out var toDirectory, out var toError)) return VfsResult.Failure(toError);

            var fromKey = new VfsNameKey(node.DisplayName);
            var toKey = new VfsNameKey(newName);
            toDirectory.Children.TryGetValue(toKey, out var target);
            var sameNode = target == node;
            if (sameNode) target = null;

            var movedDirectory = node as VfsDirectory;
            var movedFile = node as VfsFile;
            if (movedDirectory is not null)
            {
                // Files below staging cannot move between directories in place and the error that tells a tool to copy instead is EXDEV.
                if (!IsStagedOnly(movedDirectory)) return VfsResult.Failure(Errno.EXDEV);
                for (VfsNode up = toDirectory; ; up = _byIno[up.ParentIno])
                {
                    if (up == node) return VfsResult.Failure(Errno.EINVAL);
                    if (up.Ino == IVfsOperations.RootInode) break;
                }
                if (target is VfsFile) return VfsResult.Failure(Errno.ENOTDIR);
                if (target is VfsDirectory { Children.Count: > 0 }) return VfsResult.Failure(Errno.ENOTEMPTY);
            }
            else if (target is VfsDirectory)
            {
                return VfsResult.Failure(Errno.EISDIR);
            }

            var oldPath = PathOf(node);
            var newPath = PathOf(toDirectory, newName);
            if (string.Equals(oldPath.ToString(), newPath.ToString(), StringComparison.Ordinal)) return VfsResult.Success;

            // A staged file knows where it is on disk. A staged directory is looked for at its display
            // path, which is not where it is when staging spells a parent differently from the tree
            // (staged data/ under a backing Data/); moving it in place would leave its files behind,
            // so that is refused like a directory with files from below.
            AbsolutePath from;
            if (movedFile is null)
            {
                from = _staging.PathFor(oldPath);
                if (!from.DirectoryExists()) return VfsResult.Failure(Errno.EXDEV);
            }
            else if (!TryRealPath(movedFile.Source, out from))
            {
                return VfsResult.Failure(Errno.EIO);
            }
            // Into the parent's staged spelling, where Create would have put it.
            var to = _staging.PathFor(StagedPathOf(toDirectory, newName));
            var needsWhiteout = !sameNode && movedFile is { Shadows: true };
            var hadDestFileWhiteout = movedFile is not null && _whiteouts.ContainsKey(newPath.ToString());
            var hadDestDirWhiteout = _directoryWhiteouts.ContainsKey(newPath.ToString());
            var shadowsAfter = sameNode
                ? movedFile is { Shadows: true } || hadDestFileWhiteout
                : target switch
                {
                    null => hadDestFileWhiteout,
                    VfsFile file => !file.Source.FromStaging || file.Shadows || hadDestFileWhiteout,
                    _ => true,
                };
            try
            {
                // Written first, as Unlink does: staged files go over whiteouts when the tree is rebuilt,
                // so if the move then fails the old name still shows its staged copy.
                if (needsWhiteout) AddWhiteout(_staging, oldPath);
                to.Parent.CreateDirectory();
                if (!string.Equals(from.ToString(), to.ToString(), StringComparison.Ordinal))
                {
                    if (movedFile is null)
                    {
                        if (to.DirectoryExists()) Directory.Delete(to.ToString());
                        Directory.Move(from.ToString(), to.ToString());
                    }
                    else
                    {
                        File.Move(from.ToString(), to.ToString(), overwrite: true);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return VfsResult.Failure(ErrnoOf(ex)); }

            try
            {
                if (movedFile is not null) RemoveWhiteout(_staging, newPath);
                RemoveDirectoryWhiteout(_staging, newPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.LogWarning(ex, "Could not clear whiteout for renamed path {Path}", newPath);
            }

            if (target is not null)
            {
                Unindex(target);
                toDirectory.Children.Remove(toKey);
                // The emptied lower directory is still there underneath, so removing this one later must whiteout it.
                if (target is VfsDirectory) node.Lower = target.Lower;
            }
            else if (movedDirectory is not null && hadDestDirWhiteout)
            {
                node.Lower = true;
            }
            fromDirectory.Children.Remove(fromKey);
            var moved = _inodes.Move(fromDirectory.Ino, fromKey, toDirectory.Ino, toKey);
            Debug.Assert(moved, "Every node in the tree has an inode number under its parent and name.");
            node.ParentIno = toDirectory.Ino;
            node.DisplayName = newName;
            toDirectory.Children[toKey] = node;

            if (movedDirectory is not null)
            {
                // Moved on disk under its new name, which is now also how the tree spells it.
                movedDirectory.StagedName = null;
                Relocate(movedDirectory, _staging);
            }
            if (movedFile is not null)
            {
                movedFile.Shadows = shadowsAfter;
                movedFile.Source = movedFile.Source with { Path = newPath, RealPath = to };
            }
            InvalidateName(fromDirectory.Ino, name);
            InvalidateName(toDirectory.Ino, newName);
            return VfsResult.Success;
        }
    }

    private static bool IsValidName(string name) => name.Length > 0 && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\0');

    // Callers hold the lock.
    private bool TryGetChild(ulong parent, string name, [MaybeNullWhen(false)] out VfsDirectory directory, [MaybeNullWhen(false)] out VfsNode node, out Errno error)
    {
        node = default;
        if (!TryGetDirectory(parent, out directory, out error)) return false;
        if (!directory.Children.TryGetValue(new VfsNameKey(name), out node)) { error = Errno.ENOENT; return false; }
        error = default;
        return true;
    }

    // Callers hold the lock. ENOENT when nothing has this inode, ENOTDIR when it is a file.
    private bool TryGetDirectory(ulong ino, [MaybeNullWhen(false)] out VfsDirectory directory, out Errno error)
    {
        directory = default;
        error = default;
        if (!_byIno.TryGetValue(ino, out var node)) { error = Errno.ENOENT; return false; }
        if (node is not VfsDirectory found) { error = Errno.ENOTDIR; return false; }
        directory = found;
        return true;
    }

    // A staged or copied file gets its real path when the source is made, so a missing one is a
    // broken tree. Operations never throw, so the caller answers EIO.
    private bool TryRealPath(in VfsFileSource source, out AbsolutePath real)
    {
        if (source.RealPath is { } found)
        {
            real = found;
            return true;
        }

        Logger.LogTrace("Source for {Path} ({Kind}) has no real path", source.Path, source.Kind);
        real = default;
        return false;
    }

    private void Detach(VfsDirectory directory, VfsNode node)
    {
        directory.Children.Remove(new VfsNameKey(node.DisplayName));
        Unindex(node);
    }

    private RelativePath PathOf(VfsNode node)
    {
        var names = new List<string>();
        for (var current = node; current.Ino != IVfsOperations.RootInode; current = _byIno[current.ParentIno]) names.Add(current.DisplayName);
        names.Reverse();
        return RelativePath.FromUnsanitizedInput(string.Join('/', names));
    }

    // Where staging keeps the node: the same path, except that a directory staging spells differently
    // keeps its own spelling. Callers hold the lock.
    private RelativePath StagedPathOf(VfsNode node)
    {
        var names = new List<string>();
        for (var current = node; current.Ino != IVfsOperations.RootInode; current = _byIno[current.ParentIno])
            names.Add((current as VfsDirectory)?.StagedName ?? current.DisplayName);
        names.Reverse();
        return RelativePath.FromUnsanitizedInput(string.Join('/', names));
    }

    private RelativePath StagedPathOf(VfsNode directory, string name)
    {
        var parent = StagedPathOf(directory).ToString();
        return RelativePath.FromUnsanitizedInput(parent.Length == 0 ? name : $"{parent}/{name}");
    }

    private RelativePath PathOf(VfsNode directory, string name)
    {
        var parent = PathOf(directory).ToString();
        return RelativePath.FromUnsanitizedInput(parent.Length == 0 ? name : $"{parent}/{name}");
    }

    // A directory can be moved by renaming its staging directory only when everything under it lives there.
    private static bool IsStagedOnly(VfsDirectory directory)
    {
        if (directory.Lower) return false;
        return directory.Children.Values.All(child => child switch
        {
            VfsDirectory subdirectory => IsStagedOnly(subdirectory),
            VfsFile file => file.Source.FromStaging && !file.Shadows,
            _ => false,
        });
    }

    // After a directory moved, the files below it are somewhere else on disk.
    private void Relocate(VfsDirectory directory, StagingDirectory staging)
    {
        foreach (var child in directory.Children.Values)
        {
            switch (child)
            {
                case VfsDirectory subdirectory:
                    var subdirectoryPath = PathOf(subdirectory);
                    try
                    {
                        if (RemoveDirectoryWhiteout(staging, subdirectoryPath)) subdirectory.Lower = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger.LogWarning(ex, "Could not clear directory whiteout for relocated path {Path}", subdirectoryPath);
                    }
                    Relocate(subdirectory, staging);
                    break;
                case VfsFile file:
                    var filePath = PathOf(file);
                    try
                    {
                        if (RemoveWhiteout(staging, filePath)) file.Shadows = true;
                        RemoveDirectoryWhiteout(staging, filePath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger.LogWarning(ex, "Could not clear whiteout for relocated path {Path}", filePath);
                    }
                    file.Source = file.Source with { Path = filePath, RealPath = staging.PathFor(StagedPathOf(file)) };
                    break;
            }
        }
    }

    // Callers hold the lock.
    private void AddWhiteout(StagingDirectory staging, RelativePath path) =>
        AddTrackedWhiteout(_whiteouts, path, staging.WriteWhiteouts);

    // Callers hold the lock.
    private bool RemoveWhiteout(StagingDirectory staging, RelativePath path) =>
        RemoveTrackedWhiteout(_whiteouts, path, staging.WriteWhiteouts);

    // Callers hold the lock.
    private void AddDirectoryWhiteout(StagingDirectory staging, RelativePath path) =>
        AddTrackedWhiteout(_directoryWhiteouts, path, staging.WriteDirectoryWhiteouts);

    // Callers hold the lock.
    private bool RemoveDirectoryWhiteout(StagingDirectory staging, RelativePath path) =>
        RemoveTrackedWhiteout(_directoryWhiteouts, path, staging.WriteDirectoryWhiteouts);

    private static void AddTrackedWhiteout(Dictionary<string, RelativePath> tracked, RelativePath path, Action<IEnumerable<RelativePath>> persist)
    {
        var key = path.ToString();
        if (tracked.ContainsKey(key)) return;
        tracked[key] = path;
        try { persist(tracked.Values); }
        catch
        {
            tracked.Remove(key);
            throw;
        }
    }

    private static bool RemoveTrackedWhiteout(Dictionary<string, RelativePath> tracked, RelativePath path, Action<IEnumerable<RelativePath>> persist)
    {
        var key = path.ToString();
        if (!tracked.Remove(key, out var previous)) return false;
        try { persist(tracked.Values); }
        catch
        {
            tracked[key] = previous;
            throw;
        }
        return true;
    }

    // A backing file is read through its descriptor; anything else by path.
    private static void CopyBytes(in VfsFileSource source, AbsolutePath destination)
    {
        if (source.Backing is not { } backing)
        {
            File.Copy(source.RealPath.GetValueOrDefault().ToString(), destination.ToString());
            return;
        }

        using var from = new FileStream(backing.OpenFile(source.Path, FileAccess.Read), FileAccess.Read);
        using var to = new FileStream(destination.ToString(), FileMode.CreateNew, FileAccess.Write);
        from.CopyTo(to);
    }

    // Puts the file's bytes under the staging directory, unless they already are, so a write has
    // somewhere to land that is not the backing directory or the loose store. Returns the error to
    // report, or null once the node's source is a staging file.
    private Errno? EnsureStaged(VfsFile node, bool copyContents)
    {
        if (_staging is null) return Errno.EROFS;

        lock (node.CowLock)
        {
            VfsFileSource source;
            AbsolutePath destination;
            lock (_gate)
            {
                if (!_byIno.TryGetValue(node.Ino, out var live) || live != node) return Errno.ENOENT;
                source = node.Source;
                if (source.FromStaging) return null;
                if (source.RealPath is null && source.Backing is null) return Errno.EIO;
                destination = _staging.PathFor(StagedPathOf(_byIno[node.ParentIno], node.DisplayName));
            }

            // Built beside the staging directory and renamed in, so a scan never sees half a copy.
            var temp = _staging.NewTempPath();
            try
            {
                if (copyContents) CopyBytes(source, temp);
                else File.WriteAllBytes(temp.ToString(), []);
                // Whatever the original's mode, the copy must be one the daemon can open for writing.
                File.SetUnixFileMode(temp.ToString(), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                destination.Parent.CreateDirectory();

                lock (_gate)
                {
                    // Unlinked while it was being copied.
                    if (!_byIno.TryGetValue(node.Ino, out var live) || live != node) return Errno.ENOENT;
                    File.Move(temp.ToString(), destination.ToString());
                    node.Source = source with { Kind = VfsSourceKind.Staged, RealPath = destination, FromStaging = true, Backing = null };
                    node.Backing = null;
                    node.Shadows = true;
                    // Same inode number, different file: size, times and link count under the attribute TTL are stale.
                    InvalidateInode(node.Ino);
                }
                return null;
            }
            finally
            {
                if (temp.FileExists) temp.Delete();
            }
        }
    }

    /// <summary>Closes the backing directory the tree opened itself. A handle passed in is left to its owner.</summary>
    public void Dispose() => _ownedBacking?.Dispose();
}
