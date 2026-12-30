using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.Internals;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using NexusMods.Paths;
using RocksDbSharp;
using IWriteBatch = SilverModManager.MnemonicDB.Storage.Abstractions.IWriteBatch;

namespace SilverModManager.MnemonicDB.Storage.RocksDbBackend;

/// <summary>
/// Backend for the RocksDB storage engine.
/// </summary>
public class Backend : IStoreBackend
{
    internal RocksDb? Db = null!;
    private IntPtr _comparator;
    private readonly bool _isReadOnly;
    private Env? _env;
    private IntPtr _sliceTransform;
    private volatile bool _disposed;
    private bool _inMemory;
    private DbOptions? _options;
    private BlockBasedTableOptions? _tableOptions;

    /// <summary>
    /// The options the database was opened with. The backend keeps them until the database is closed, so the managed
    /// wrappers never free the native options while RocksDB's own threads may still read them.
    /// </summary>
    internal DbOptions? Options => _options;

    /// <summary>
    /// Native calls in progress. DuckDB scans run on pool threads and read through iterators, and the native
    /// database must not be freed while one of those calls is inside it.
    /// </summary>
    private int _activeUses;

    private volatile bool _closing;
    private volatile bool _dbClosed;
    private readonly object _useGate = new();

    /// <summary>
    /// How long <see cref="Dispose"/> waits for native calls in progress before it gives up on closing the database.
    /// </summary>
    internal TimeSpan UseWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Marks a native call on the database or one of its iterators as in progress, for as long as the returned lease
    /// lives. Refused with <see cref="ObjectDisposedException"/> once the backend is closing, so a query that runs
    /// after shutdown fails with an exception instead of reading freed memory.
    /// </summary>
    internal UseLease BeginUse()
    {
        if (_closing) throw new ObjectDisposedException(nameof(Backend));
        Interlocked.Increment(ref _activeUses);
        if (!_closing) return new UseLease(this);

        // Dispose began between the check and the increment.
        EndUse();
        throw new ObjectDisposedException(nameof(Backend));
    }

    private void EndUse()
    {
        if (Interlocked.Decrement(ref _activeUses) != 0 || !_closing) return;
        lock (_useGate) Monitor.PulseAll(_useGate);
    }

    internal readonly struct UseLease(Backend backend) : IDisposable
    {
        public void Dispose() => backend.EndUse();
    }

    // Backends whose database is open. The list holds them strongly on purpose: an open database that nothing
    // references would be finalized piecemeal (its RocksDb, its Env and its options each have a finalizer, in no fixed
    // order), and the Env can be freed under a database that is still running. A backend that is never disposed stays
    // here until the process-exit hook closes it.
    private static readonly object s_openLock = new();
    private static readonly HashSet<Backend> s_open = [];

    // Closing happens under this lock, so a late Dispose and the exit hook never close the same database twice.
    private readonly object _closeLock = new();

    static Backend()
    {
        // Native exit() with a database still open leaves RocksDB's background threads running into the teardown.
        // ProcessExit runs before it, on a normal return from Main and on Environment.Exit alike.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CloseAll(OpenBackends(), ExitBudget);
    }

    private static readonly TimeSpan ExitBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The backends whose database is currently open.
    /// </summary>
    internal static Backend[] OpenBackends()
    {
        lock (s_openLock) return s_open.ToArray();
    }

    /// <summary>
    /// Closes the given backends, spending at most about <paramref name="budget"/> in total waiting for native calls
    /// to finish. A backend that still has a call inside it when the budget runs out is left open, with its
    /// background work stopped; the ones after it are still closed.
    /// </summary>
    internal static void CloseAll(IEnumerable<Backend> backends, TimeSpan budget)
    {
        var deadline = DateTime.UtcNow + budget;
        foreach (var backend in backends)
        {
            var remaining = deadline - DateTime.UtcNow;
            try { backend.Close(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero); }
            catch (Exception) { /* the process is ending; one database failing to close must not stop the rest */ }
        }
    }

    /// <summary>
    /// Default constructor
    /// </summary>
    public Backend(bool readOnly = false)
    {
        _disposed = false;
        _isReadOnly = readOnly;
        AttributeCache = new AttributeCache();
    }

    /// <inheritdoc />
    public AttributeCache AttributeCache { get; }

    /// <inheritdoc />
    public IWriteBatch CreateBatch()
    {
        return new Batch(this);
    }

    /// <inheritdoc />
    public ISnapshot GetSnapshot()
    {
        using var _ = BeginUse();
        var snapShot = Db!.CreateSnapshot();
        var readOptions = new ReadOptions()
            .SetTotalOrderSeek(false)
            .SetSnapshot(snapShot)
            .SetPinData(true);
        var snapshot = new Snapshot(this, AttributeCache, readOptions, snapShot);
        return snapshot;
    }

    /// <inheritdoc />
    public void Init(DatomStoreSettings settings)
    {
        _comparator = Native.Instance.rocksdb_comparator_create(IntPtr.Zero, 
            NativeComparators.GetDestructorPtr(),
            NativeComparators.GetNativeFnPtr(),
            NativeComparators.GetNamePtr());

        _sliceTransform = NativePrefixExtractor.MakeSliceTransform();
        
        _inMemory = settings.IsInMemory;
        if (_inMemory)
            _env = Env.CreateMemEnv();
        else
            _env = Env.CreateDefaultEnv();

        // The backend frees the environment itself, after the database that uses it is closed. Left to its finalizer
        // it could be freed while the database is open, or while the database's own threads are still running.
        GC.SuppressFinalize(_env);
        
        var options = _options = new DbOptions()
            .SetCreateIfMissing()
            .SetCreateMissingColumnFamilies()
            .SetCompression(Compression.Zstd)
            .SetComparator(_comparator)
            .SetPrefixExtractor(_sliceTransform)
            .SetEnv(_env.Handle);

        var tableOptions = _tableOptions = new BlockBasedTableOptions()
            .SetFilterPolicy(BloomFilterPolicy.Create(10,true));

        options.SetBlockBasedTableFactory(tableOptions);
        
        Native.Instance.rocksdb_options_set_bottommost_compression(options.Handle, (int)Compression.Zstd);

        // Nothing reads the statistics dumps in the info log or the persisted stats column family. Left on, a timer
        // thread inside RocksDB wakes up every few minutes to produce them for as long as the database is open.
        Native.Instance.rocksdb_options_set_stats_dump_period_sec(options.Handle, 0);
        Native.Instance.rocksdb_options_set_stats_persist_period_sec(options.Handle, 0);

        var nativePath = settings.Path?.ToString() ?? "/dev/in-memory";
        
        try
        {
            if (_isReadOnly)
                Db = RocksDb.OpenReadOnly(options, nativePath, false);
            else
                Db = RocksDb.Open(options, nativePath);
        }
        catch
        {
            DestroyEnv();
            throw;
        }

        lock (s_openLock) s_open.Add(this);
    }

    /// <summary>
    /// The database's own memory counters, or null before it is opened and once it is closing or closed. Takes a use lease, so
    /// the native database is never freed under the property reads.
    /// </summary>
    public RocksDbMemoryReport? Sample()
    {
        UseLease lease;
        try { lease = BeginUse(); }
        catch (ObjectDisposedException) { return null; }

        using (lease)
        {
            if (Db is not { } db || _dbClosed) return null;

            var memTables = Property(db, "rocksdb.cur-size-all-mem-tables");
            var readers = Property(db, "rocksdb.estimate-table-readers-mem");
            var usage = Property(db, "rocksdb.block-cache-usage");
            var pinned = Property(db, "rocksdb.block-cache-pinned-usage");
            var capacity = Property(db, "rocksdb.block-cache-capacity");
            return new RocksDbMemoryReport(memTables, readers, usage, pinned, capacity, memTables + readers + usage);
        }
    }

    /// <summary>
    /// Writes a consistent copy of the open database into <paramref name="directory"/>, which must not exist yet.
    /// RocksDB hard-links the immutable table files when the folder is on the same filesystem and copies the rest, so
    /// writes in progress neither block nor leak into the copy: it holds whole transactions, up to some point.
    /// </summary>
    public void Checkpoint(AbsolutePath directory)
    {
        if (_inMemory) throw new InvalidOperationException("A database held in memory has no files to checkpoint.");

        using var _ = BeginUse();
        if (Db is not { } db || _dbClosed) throw new ObjectDisposedException(nameof(Backend));
        using var checkpoint = db.Checkpoint();
        checkpoint.Save(directory.ToString());
    }

    /// <summary>
    /// Throws unless <paramref name="directory"/> holds a database that opens read-only through the same comparator
    /// and prefix extractor the live one uses, and has data in it. A plain RocksDB open would refuse the comparator.
    /// </summary>
    public static void VerifyCheckpoint(AbsolutePath directory)
    {
        var folder = directory.ToString();
        if (!System.IO.File.Exists(System.IO.Path.Combine(folder, "CURRENT")) ||
            !System.IO.Directory.EnumerateFiles(folder, "MANIFEST-*").Any(file => new System.IO.FileInfo(file).Length > 0))
            throw new System.IO.InvalidDataException($"{folder} does not hold a RocksDB database.");

        using var backend = new Backend(readOnly: true);
        backend.Init(new DatomStoreSettings { Path = directory });
        using var _ = backend.BeginUse();
        if (backend.Db is not { } db) throw new System.IO.InvalidDataException($"The database in {folder} did not open.");
        using var iterator = db.NewIterator();
        iterator.SeekToFirst();
        if (!iterator.Valid()) throw new System.IO.InvalidDataException($"The database in {folder} opens but holds no data.");
    }

    private static long Property(RocksDb db, string name)
        => RocksDbMemoryReport.ParseProperty(db.GetProperty(name));

    private void CancelBackgroundWork()
    {
        if (Db is not null) Native.Instance.rocksdb_cancel_all_background_work(Db.Handle, true);
    }

    private void DestroyEnv()
    {
        if (_env is null || _env.Handle == IntPtr.Zero) return;
        Native.Instance.rocksdb_env_destroy(_env.Handle);
        _env = null;
    }

    /// <summary>
    /// Opens a native iterator. The caller releases it with <see cref="ReleaseIterator"/>.
    /// </summary>
    internal Iterator NewIterator(ReadOptions options)
    {
        using var _ = BeginUse();
        return Db!.NewIterator(null, options);
    }

    /// <summary>
    /// Frees an iterator from <see cref="NewIterator"/>. Once the database is closed the iterator is left alone: it
    /// belongs to a database that no longer exists, and destroying it would run native code on freed memory.
    /// </summary>
    internal void ReleaseIterator(Iterator iterator)
    {
        if (_dbClosed) return;
        UseLease lease;
        try { lease = BeginUse(); }
        catch (ObjectDisposedException) { return; }

        using (lease) iterator.Dispose();
    }

    /// <summary>
    /// Releases a native snapshot from <see cref="GetSnapshot"/>. Once the database is closing or closed the
    /// snapshot is left alone: closing the database frees its remaining snapshots, and releasing one after
    /// the database is gone would run native code on freed memory.
    /// </summary>
    internal void ReleaseSnapshot(RocksDbSharp.Snapshot snapshot)
    {
        if (_dbClosed) return;
        UseLease lease;
        try { lease = BeginUse(); }
        catch (ObjectDisposedException) { return; }

        using (lease) snapshot.Dispose();
    }

    /// <summary>
    /// Flushes all the logs to disk, and performs a compaction, recommended if you want to archive the database
    /// and move it somewhere else.
    /// </summary>
    public void FlushAndCompact(bool verify)
    {
        using var _ = BeginUse();
        if (verify)
            VerifyOrdering();
        Db?.Flush(new FlushOptions().SetWaitForFlush(true));
        Native.Instance.rocksdb_compact_range(Db!.Handle, IntPtr.Zero, 0, IntPtr.Zero, 0);
        Db?.Flush(new FlushOptions().SetWaitForFlush(true));
    }

    private unsafe void VerifyOrdering()
    {
        using var iterator = Db!.NewIterator();
        iterator.SeekToFirst();

        var prevPtrCache = new PtrCache();
        while (iterator.Valid())
        {
            var ptr = Native.Instance.rocksdb_iter_key(iterator.Handle, out var len);
            var thisPtr = new Ptr((byte*)ptr,(int)len);
            if (!prevPtrCache.IsNull)
            {
                var cmp= GlobalComparer.Compare(thisPtr.Base, thisPtr.Length, prevPtrCache.Ptr.Base, prevPtrCache.Ptr.Length);
                if (cmp <= 0)
                {
                    var prevPrefix = prevPtrCache.Ptr.Read<KeyPrefix>(0);
                    var thisPrefix = thisPtr.Read<KeyPrefix>(0);

                    var sb = new StringBuilder();
                    sb.Append($"Validation failed, ordering is not correct - result: {cmp}");
                    sb.AppendLine($"    this: {thisPrefix} - index: {thisPrefix.Index} - type: {thisPrefix.ValueTag} - length: {thisPtr.Length}");
                    sb.AppendLine($"    prev: {prevPrefix} - index: {prevPrefix.Index} - type: {prevPrefix.ValueTag} - length: {prevPtrCache.Ptr.Length}");
                    
                    throw new Exception(sb.ToString());
                }
            }
            prevPtrCache.CopyFrom(thisPtr);
            iterator.Next();
        } 
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close(UseWait);
    }

    /// <summary>
    /// Waits up to <paramref name="wait"/> for native calls in progress, then closes the database and frees its
    /// environment. If a call is still inside the database the database stays open, with its background work
    /// stopped, and a later call can close it.
    /// </summary>
    private void Close(TimeSpan wait)
    {
        if (!Monitor.TryEnter(_closeLock, wait)) return;
        try
        {
            if (_dbClosed) return;

            // A scan in the middle of a native call must finish before the database is freed. From here on no new
            // call starts, so the calls in progress can only drain; a scan that resumes later fails with an exception.
            // Iterators nobody released (DuckDB never tells a table function that its query is over) are not waited
            // for.
            lock (_useGate)
            {
                _closing = true;

                // BeginUse increments the count and then checks the flag; this side sets the flag and then reads the
                // count. Without a full fence the flag store can be ordered after the count load, and both sides then
                // see "not yet": the database would be freed under a call that has just started.
                Interlocked.MemoryBarrier();
                var deadline = DateTime.UtcNow + wait;
                while (Volatile.Read(ref _activeUses) > 0)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining > TimeSpan.Zero && Monitor.Wait(_useGate, remaining)) continue;

                    // A call that never returns is a hang elsewhere. Freeing the database under it would crash the
                    // process, so it stays open; stopping its background work keeps flushes and compactions from
                    // running into the exit.
                    CancelBackgroundWork();
                    return;
                }
            }

            // The order matters: RocksDB's own threads (flush, compaction, the info-log timer) stop first, then the
            // database goes, then the environment and options those threads were using.
            CancelBackgroundWork();
            _dbClosed = true;
            Db?.Dispose();
            DestroyEnv();
            GC.KeepAlive(_options);
            GC.KeepAlive(_tableOptions);
            lock (s_openLock) s_open.Remove(this);
        }
        finally
        {
            Monitor.Exit(_closeLock);
        }
    }
}
