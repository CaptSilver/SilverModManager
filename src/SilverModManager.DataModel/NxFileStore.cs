using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SilverModManager.Sdk.Settings;
using NexusMods.Archives.Nx.FileProviders;
using NexusMods.Archives.Nx.Headers;
using NexusMods.Archives.Nx.Headers.Managed;
using NexusMods.Archives.Nx.Interfaces;
using NexusMods.Archives.Nx.Packing;
using NexusMods.Archives.Nx.Packing.Unpack;
using NexusMods.Archives.Nx.Structs;
using NexusMods.Archives.Nx.Utilities;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Paths.Utilities;
using SilverModManager.Sdk.Threading;
using System.Diagnostics;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;

namespace SilverModManager.DataModel;

/// <summary>
/// A IFileStore implementation that uses the Nx format for storage.
/// </summary>
public class NxFileStore : IFileStore, IReadOnlyStreamSource
{
    private readonly AsyncFriendlyReaderWriterLock _lock = new(); // See details on struct.
    private readonly AbsolutePath[] _archiveLocations;
    private readonly ILogger<NxFileStore> _logger;
    /// <inheritdoc />
    public event Action? ArchivesChanged;

    private long _archivesVersion;

    /// <inheritdoc />
    public long ArchivesVersion => Interlocked.Read(ref _archivesVersion);

    private ArchiveIndex _index = ArchiveIndex.Empty;

    /// <summary>
    /// The zstd level backups are packed at, for both solid blocks and chunked files. Backups are read back rarely
    /// and are mostly game assets that do not compress much further, so the time at the default level (9) is not
    /// worth the few percent it saves.
    /// </summary>
    private const int BackupCompressionLevel = 3;

    /// <summary>
    /// The packer's solid block size (its default). Each packer thread holds buffers of about this size, so a pack
    /// gets no more threads than it has blocks of input; see <see cref="PackerThreads"/>.
    /// </summary>
    private const int PackBlockSize = 1024 * 1024;

    /// <summary>
    /// How many threads a pack of <paramref name="totalBytes"/> can use. The packer starts one thread per core
    /// whatever the input, and every thread allocates its block buffers up front, so packing a few KB used to
    /// allocate tens of MB. A list install packs one member at a time, thousands of times.
    /// </summary>
    internal static int PackerThreads(long totalBytes)
        => (int)Math.Clamp((totalBytes + PackBlockSize - 1) / PackBlockSize, 1, Environment.ProcessorCount);

    /// <summary>
    /// Passes on only reports that raise the fraction: the packer finishes its blocks in order, but nothing here
    /// should depend on that, and a bar fed from it must not move backwards.
    /// </summary>
    private sealed class NeverBackProgress(IProgress<double> inner) : IProgress<double>
    {
        private readonly object _sync = new();
        private double _highest = -1;

        public void Report(double value)
        {
            lock (_sync)
            {
                value = Math.Clamp(value, 0, 1);
                if (value <= _highest) return;
                _highest = value;
                inner.Report(value);
            }
        }
    }

    
    /// <summary>
    /// This is the hash of an empty byte sequence. Useful for determining if we're being asked
    /// to read an empty file (which is never going to be archived). 
    /// </summary>
    private static readonly Hash EmptyFile = Array.Empty<byte>().xxHash3();
    private static readonly DateTime ProcessStartUtc = GetProcessStartUtc();

    private static DateTime GetProcessStartUtc()
    {
        using var current = Process.GetCurrentProcess();
        return current.StartTime.ToUniversalTime();
    }

    /// <summary>
    /// Constructor
    /// </summary>
    public NxFileStore(
        ILogger<NxFileStore> logger,
        IConnection conn,
        ISettingsManager settingsManager,
        IFileSystem fileSystem)
    {
        var settings = settingsManager.Get<DataModelSettings>();

        _archiveLocations = settings.ArchiveLocations.Select(f => f.ToPath(fileSystem)).ToArray();
        foreach (var location in _archiveLocations)
        {
            if (!location.DirectoryExists())
                location.CreateDirectory();
        }

        _logger = logger;
        ReloadCaches();
    }
    
    /// <inheritdoc />
    public void ReloadCaches()
    {
        SweepOrphanTempArchives();

        var oldIndex = _index;

        var archives = _archiveLocations
            .SelectMany(folder => folder.EnumerateFiles(KnownExtensions.Nx))
            .AsParallel()
            .Select(file =>
                {
                    var info = file.FileInfo;
                    if (oldIndex.TryGetArchive(file, out var oldArchive) && oldArchive.LastModified == info.LastWriteTimeUtc && oldArchive.Size == info.Size)
                        return oldArchive;
                
                    using var stream = file.Read();
                    var provider = new FromStreamProvider(stream);
                    var header = HeaderParser.ParseHeader(provider);
                    Dictionary<Hash, FileEntry> entries = new();
                    foreach (var entry in header.Entries)
                        entries[Hash.From(entry.Hash)] = entry;
                    return new ArchiveContents(file, info.Size, info.LastWriteTimeUtc, entries.ToFrozenDictionary());
                }
            ).ToList();

        _index = ArchiveIndex.Of(archives);
        RaiseArchivesChanged(GainedFiles(oldIndex, archives));
    }

    /// <summary>
    /// Deletes orphaned <c>&lt;guid&gt;.tmp</c> archives left behind by an earlier process that died mid-write.
    /// Files modified at or after this process started are left untouched so live writes cannot be raced.
    /// </summary>
    private void SweepOrphanTempArchives()
    {
        foreach (var folder in _archiveLocations)
        {
            if (!folder.DirectoryExists()) continue;

            foreach (var file in folder.EnumerateFiles(KnownExtensions.Tmp))
            {
                if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file.FileName), out _)) continue;
                try
                {
                    if (file.FileInfo.LastWriteTimeUtc >= ProcessStartUtc) continue;
                    file.Delete();
                    _logger.LogInformation("Deleted orphaned temporary archive {TempPath} left by an earlier process", file);
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Failed to delete orphaned temporary archive {TempPath}", file);
                }
            }
        }
    }

    /// <summary>
    /// Tells the subscribers one by one. The archive is already written and indexed by now, so a subscriber that fails
    /// (the app can be shutting down under it) must not turn a stored backup into a failed one.
    /// </summary>
    private void RaiseArchivesChanged(bool gainedFiles)
    {
        if (gainedFiles) Interlocked.Increment(ref _archivesVersion);
        var handlers = ArchivesChanged;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch (Exception e) { _logger.LogWarning(e, "A subscriber to archive changes failed"); }
        }
    }

    /// <summary>
    /// Adds a newly created archive to the caches
    /// Accesses the new archive's header to get the list of files
    /// Uses a lock-free compare-and-swap approach to handle concurrent updates to the caches
    /// </summary>
    private void AddArchiveToCache(AbsolutePath archivePath, Dictionary<Hash, (ArchivedFileEntry, Stream)> filesToBackup)
    {
        // Read the new archive's header
        using var stream = archivePath.Read();
        var provider = new FromStreamProvider(stream);
        var header = HeaderParser.ParseHeader(provider);

        var entries = header.Entries.ToFrozenDictionary(x => Hash.From(x.Hash), x => x);
        ArchiveValidation(entries, filesToBackup);

        var info = archivePath.FileInfo;
        var newArchive = new ArchiveContents(archivePath, info.Size, info.LastWriteTimeUtc, entries);
        
        // Compare-and-swap with retry for concurrent additions; adding is cheap, so a lost race costs little.
        while (true)
        {
            var current = _index;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _index, current.With(newArchive), current), current))
                break;
        }

        RaiseArchivesChanged(gainedFiles: true);
    }

    /// <summary>
    /// Whether a reload found a file the old index did not hold. An archive the reload kept is the same object as
    /// before, so only new or rewritten archives are looked at. A garbage collection removes files and repacks the
    /// rest, so it gains nothing.
    /// </summary>
    private static bool GainedFiles(ArchiveIndex oldIndex, IReadOnlyList<ArchiveContents> archives)
        => archives.Any(archive => !(oldIndex.TryGetArchive(archive.ArchivePath, out var old) && ReferenceEquals(old, archive))
                                   && archive.Entries.Keys.Any(hash => !oldIndex.ContainsFile(hash)));

    private static void ArchiveValidation(FrozenDictionary<Hash, FileEntry> actualFiles, Dictionary<Hash, (ArchivedFileEntry, Stream)> expectedFiles)
    {
        // NOTE(erri120): If you land here, congratulation you just made an invalid archive. Reasons why this might happen:
        // - Hashes don't match, the hash for a file was calculated wrong
        if (actualFiles.Count != expectedFiles.Count) throw new InvalidOperationException($"Expected created archive to contain {expectedFiles.Count} files but found {actualFiles.Count}");

        foreach (var kv in expectedFiles)
        {
            if (!actualFiles.ContainsKey(kv.Key)) throw new KeyNotFoundException($"Expected created archive to contain file {kv.Key}");
        }

        foreach (var kv in actualFiles)
        {
            if (!expectedFiles.ContainsKey(kv.Key)) throw new InvalidOperationException($"Unknown file found in created archive, files wasn't requested to be backed up: {kv.Key}");
        }
    }

    /// <inheritdoc />
    public virtual ValueTask<bool> HaveFile(FileIdentity identity)
    {
        var key = identity.XxHash3();
        return ValueTask.FromResult(_index.ContainsFile(key));
    }

    /// <inheritdoc />
    public ValueTask<Size?> SizeOf(FileIdentity identity)
    {
        var key = identity.XxHash3();
        if (!_index.TryGetArchiveOf(key, out var archive) || !archive.Entries.TryGetValue(key, out var entry))
            return ValueTask.FromResult<Size?>(null);
        return ValueTask.FromResult<Size?>(Size.From(entry.DecompressedSize));
    }

    /// <inheritdoc />
    public async Task BackupFiles(IEnumerable<ArchivedFileEntry> enumerable, bool deduplicate = true, CancellationToken token = default, IProgress<double>? progress = null)
    {
        // NOTE(AL12rs): We take a read lock here to prevent write access to the archives being read
        // While this is also creating an archive, we don't take the write lock, as the archive new and thus not known yet
        using var _ = _lock.ReadLock();

        var forward = progress is null ? null : new NeverBackProgress(progress);
        var builder = new NxPackerBuilder()
            .WithProgress(forward)
            .WithChunkedLevel(BackupCompressionLevel)
            .WithSolidCompressionLevel(BackupCompressionLevel);
        Dictionary<Hash, (ArchivedFileEntry, Stream)> filesToBackup;

        enumerable = enumerable.DistinctBy(x => x.Identity.XxHash3());
        if (deduplicate)
        {
            filesToBackup = await enumerable
                .ToAsyncEnumerable()
                .WhereAwait(async x => !(await HaveFile(x.Identity)))
                .ToDictionaryAsync(fileToBackUp => fileToBackUp.Identity.XxHash3(), fileToBackUp => (fileToBackUp, Stream.Null), cancellationToken: token);
        }
        else
        {
            filesToBackup = enumerable.ToDictionary(fileToBackUp => fileToBackUp.Identity.XxHash3(), fileToBackUp => (fileToBackUp, Stream.Null));
        }

        if (filesToBackup.Count == 0)
        {
            progress?.Report(1.0);
            return;
        }

        var openedStreams = new List<Stream>(filesToBackup.Count);
        AbsolutePath outputPath = default;
        try
        {
            foreach (var kv in filesToBackup)
            {
                var (hash, (fileToBackup, _)) = kv;

                var stream = await fileToBackup.StreamFactory.GetStreamAsync();
                openedStreams.Add(stream);
                filesToBackup[hash] = (fileToBackup, stream);

                builder.AddFile(stream, new AddFileParams
                {
                    RelativePath = fileToBackup.Identity.XxHash3().ToHex(),
                });
            }

            builder.WithMaxNumThreads(PackerThreads(filesToBackup.Sum(kv => (long)kv.Value.Item1.Size.Value)));
            _logger.LogDebug("Backing up {Count} files of {Size} in size", filesToBackup.Count, filesToBackup.Sum(kv => kv.Value.Item1.Size));
            var guid = Guid.NewGuid();
            var id = guid.ToString();
            outputPath = _archiveLocations.First().Combine(id).AppendExtension(KnownExtensions.Tmp);

            await using (var outputStream = outputPath.Create())
            {
                builder.WithOutput(outputStream);
                builder.Build();
            }

            forward?.Report(1.0);

            foreach (var stream in openedStreams)
            {
                if (!ReferenceEquals(stream, Stream.Null))
                    await stream.DisposeAsync();
            }
            openedStreams.Clear();

            var finalPath = outputPath.ReplaceExtension(KnownExtensions.Nx);
            await outputPath.MoveToAsync(finalPath, token: token);

            AddArchiveToCache(finalPath, filesToBackup);
        }
        finally
        {
            foreach (var stream in openedStreams)
            {
                if (ReferenceEquals(stream, Stream.Null)) continue;
                try
                {
                    await stream.DisposeAsync();
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Failed to dispose backup source stream during cleanup");
                }
            }

            if (outputPath != default && outputPath.FileExists)
            {
                try
                {
                    outputPath.Delete();
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Failed to delete temporary archive {TempPath}", outputPath);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task ExtractFiles(IEnumerable<(FileIdentity Identity, AbsolutePath Dest)> files, CancellationToken token = default, Action<(int Current, int Max)>? progressUpdater = null)
    {
        using var lck = _lock.ReadLock();

        // Group the files by archive.
        // In almost all cases, everything will go in one archive, except for cases
        // of duplicate files between different mods.
        var groupedFiles = new ConcurrentDictionary<AbsolutePath, List<(Hash Hash, FileEntry FileEntry, AbsolutePath Dest)>>(Environment.ProcessorCount, 1);
        var createdDirectories = new ConcurrentDictionary<AbsolutePath, byte>();

#if DEBUG
        var destPaths = new ConcurrentDictionary<AbsolutePath, byte>(); // Sanity test. Test code had this issue.
#endif

        // Capacity is set to 'expected archive count' + 1.
        Parallel.ForEach(files, file =>
        {
            // Create the directory, this will speed up extraction in Nx
            // down the road. Usually the difference is negligible, but in
            // extra special with 100s of directories scenarios, it can
            // save a second or two.
            var containingDir = file.Dest.Parent;
            if (createdDirectories.TryAdd(containingDir, 0))
                containingDir.CreateDirectory();
            
#if DEBUG
            Debug.Assert(destPaths.TryAdd(file.Dest, 0), $"Duplicate destination path: {file.Dest}. Should not happen.");
#endif
            
            // Create empty files as empty
            var key = file.Identity.XxHash3();
            if (key == EmptyFile)
            {
                var parent = file.Dest.Parent;
                if (!parent.DirectoryExists())
                    parent.CreateDirectory();
                
                file.Dest.Create().Dispose();
                return;
            }

            if (TryGetLocation(file.Identity, out var archivePath, out var fileEntry))
            {
                var group = groupedFiles.GetOrAdd(archivePath, _ => new List<(Hash, FileEntry, AbsolutePath)>());
                lock (group)
                {
                    group.Add((key, fileEntry, file.Dest));
                }
            }
            else
            {
                throw new MissingArchiveException(file.Identity, file.Dest);
            }
        });

        var groupIdx = 0;
        // Extract from all source archives.
        foreach (var group in groupedFiles)
        {
            groupIdx++;
            progressUpdater?.Invoke((groupIdx, groupedFiles.Count));
            await using var file = group.Key.Read();
            var provider = new FromStreamProvider(file);
            var unpacker = new NxUnpacker(provider);

            // Make all output providers.
            var toExtract = GC.AllocateUninitializedArray<IOutputDataProvider>(group.Value.Count);
            Parallel.For(0, group.Value.Count, x =>
            {
                var entry = group.Value[x];
                toExtract[x] = new OutputFileProvider(entry.Dest.Parent.GetFullPath(), entry.Dest.FileName, entry.FileEntry);
            });

            try
            {
                unpacker.ExtractFiles(toExtract, new UnpackerSettings());
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to extract files");
                throw;
            }

            foreach (var toDispose in toExtract)
            {
                toDispose.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public Task<Dictionary<FileIdentity, byte[]>> ExtractFiles(IEnumerable<FileIdentity> files, CancellationToken token = default)
    {
        using var lck = _lock.ReadLock();

        // Group the files by archive.
        // In almost all cases, everything will go in one archive, except for cases
        // of duplicate files between different mods.
        var filesArr = files.ToArray();
        var results = new ConcurrentDictionary<FileIdentity, byte[]>(Environment.ProcessorCount, filesArr.Length);
        var groupedFiles = new ConcurrentDictionary<AbsolutePath, List<(FileIdentity Identity, FileEntry FileEntry)>>(Environment.ProcessorCount, 1);

#if DEBUG
        var processedHashes = new ConcurrentDictionary<FileIdentity, byte>();
#endif
        
        Parallel.ForEach(filesArr, identity =>
        {
            if (identity.XxHash3() == EmptyFile)
            {
                results.TryAdd(identity, []);
                return;
            }
#if DEBUG
            if (!processedHashes.TryAdd(identity, 0))
                throw new Exception($"Duplicate hash found: {identity.ToHex()}");
#endif

            if (TryGetLocation(identity,
                    out var archivePath, out var fileEntry))
            {
                var group = groupedFiles.GetOrAdd(archivePath, _ => new List<(FileIdentity, FileEntry)>());
                lock (group)
                {
                    group.Add((identity, fileEntry));
                }
            }
            else
            {
                throw new MissingArchiveException(identity);
            }
        });

        // Extract from all source archives.
        Parallel.ForEach(groupedFiles, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, group =>
        {
            using var file = group.Key.Read();
            var provider = new FromStreamProvider(file);
            var unpacker = new NxUnpacker(provider);

            var toExtract = new IOutputDataProvider[group.Value.Count];
            for (var i = 0; i < group.Value.Count; i++)
            {
                var entry = group.Value[i];
                toExtract[i] = new OutputArrayProvider("", entry.FileEntry);
            }

            unpacker.ExtractFiles(toExtract, new UnpackerSettings());
            for (var i = 0; i < group.Value.Count; i++)
            {
                var identity = group.Value[i].Identity;
                var output = (OutputArrayProvider)toExtract[i];
                results.TryAdd(identity, output.Data);
            }
        });

        return Task.FromResult(new Dictionary<FileIdentity, byte[]>(results));
    }

    /// <inheritdoc />
    public Task<Stream> GetFileStream(FileIdentity identity, CancellationToken token = default)
    {
        if (identity.XxHash3() == Hash.Zero)
        {
            return Task.FromResult(Stream.Null);
        }

        using var lck = _lock.ReadLock();
        if (!TryGetLocation(identity,
                out var archivePath, out var entry))
            throw new MissingArchiveException(identity);

        var file = archivePath.Read();

        var provider = new FromStreamProvider(file);
        var header = HeaderParser.ParseHeader(provider);

        return Task.FromResult<Stream>(
            new ChunkedStream<ChunkedArchiveStream>(new ChunkedArchiveStream(entry, header, file)));
    }

    public Task<byte[]> Load(FileIdentity identity, CancellationToken token = default)
    {
        if (identity.XxHash3() == Hash.Zero) throw new ArgumentNullException(nameof(identity));

        using var lck = _lock.ReadLock();
        if (!TryGetLocation(identity, out var archivePath, out var entry))
            throw new MissingArchiveException(identity);

        using var file = archivePath.Read();

        var provider = new FromStreamProvider(file);
        var unpacker = new NxUnpacker(provider);

        var output = new OutputArrayProvider("", entry);

        unpacker.ExtractFiles([output], new UnpackerSettings()
        {
            MaxNumThreads = 1,
        });

        return Task.FromResult(output.Data);
    }
    
    /// <inheritdoc />
    public AsyncFriendlyReaderWriterLock.WriteLockDisposable WriteLock() => _lock.WriteLock();
    

    private class ChunkedArchiveStream : IChunkedStreamSource
    {
        private FileEntry _entry;
        private readonly ParsedHeader _header;
        private readonly List<ExtractableBlock> _blocks;
        private readonly Stream _stream;

        public ChunkedArchiveStream(FileEntry entry, ParsedHeader header, Stream stream)
        {
            _entry = entry;
            _header = header;
            _stream = stream;
            _blocks = new List<ExtractableBlock>();
            MakeBlocks(_header.Header.ChunkSizeBytes);
        }

        public Size Size => Size.From(_entry.DecompressedSize);
        public Size ChunkSize => Size.From((ulong)_header.Header.ChunkSizeBytes);
        public ulong ChunkCount => (ulong)_entry.GetChunkCount(_header.Header.ChunkSizeBytes);

        public ulong GetOffset(ulong chunkIndex)
        {
            return (ulong)_header.Header.ChunkSizeBytes * chunkIndex;
        }

        public int GetChunkSize(ulong chunkIndex)
        {
            return _header.Header.ChunkSizeBytes;
        }

        public async Task ReadChunkAsync(Memory<byte> buffer, ulong localIndex, CancellationToken token = default)
        {
            var extractable =
                PreProcessBlock(localIndex, out var blockIndex, out var compressedBlockSize,
                    out var offset);
            _stream.Position = (long)offset;
            using var compressedBlock = MemoryPool<byte>.Shared.Rent(compressedBlockSize);
            await _stream.ReadExactlyAsync(compressedBlock.Memory[..compressedBlockSize], token);
            ProcessBlock(buffer.Span, blockIndex, extractable,
                compressedBlock.Memory.Span, compressedBlockSize);
        }

        public void ReadChunk(Span<byte> buffer, ulong localIndex)
        {
            var extractable =
                PreProcessBlock(localIndex, out var blockIndex, out var compressedBlockSize,
                    out var offset);
            _stream.Position = (long)offset;
            using var compressedBlock = MemoryPool<byte>.Shared.Rent(compressedBlockSize);
            _stream.ReadExactly(compressedBlock.Memory.Span[..compressedBlockSize]);
            ProcessBlock(buffer, blockIndex, extractable,
                compressedBlock.Memory.Span, compressedBlockSize);
        }

        /// <summary>
        /// Performs all the pre-processing logic for a block, which means calculating offsets and the like
        /// </summary>
        /// <param name="localIndex"></param>
        /// <param name="blockIndex"></param>
        /// <param name="compressedBlockSize"></param>
        /// <param name="offset"></param>
        /// <returns></returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ExtractableBlock PreProcessBlock(ulong localIndex, out int blockIndex, out int compressedBlockSize,
            out ulong offset)
        {
            var extractable = _blocks[(int)localIndex];
            blockIndex = extractable.BlockIndex;
            compressedBlockSize = _header.Blocks[blockIndex].CompressedSize;
            offset = _header.BlockOffsets[blockIndex];
            return extractable;
        }

        /// <summary>
        /// All the post-processing logic for a block, including decompression, this is put in a function so it
        /// can be called from both sync and async methods.
        /// </summary>
        /// <param name="buffer"></param>
        /// <param name="blockIndex"></param>
        /// <param name="extractable"></param>
        /// <param name="compressedBlock"></param>
        /// <param name="blockSize"></param>
        private unsafe void ProcessBlock(Span<byte> buffer, int blockIndex, ExtractableBlock extractable,
            Span<byte> compressedBlock,
            int blockSize)
        {
            var chunkSize = _header.Header.ChunkSizeBytes;
            var method = _header.BlockCompressions[blockIndex];


            var canFastDecompress = true;
        fallback:
            if (canFastDecompress)
            {
                // This is a hot path in case of 1 output which starts at offset 0.
                // This is common in the case of chunked files extracted to disk.

                if (_entry.DecompressedBlockOffset != 0)
                {
                    // This mode is only supported if start of decompressed data is at offset 0 of decompressed buffer.
                    // If this is unsupported (rarely in this hot path) we go back to 'slow' approach.
                    canFastDecompress = false;
                    goto fallback;
                }

                // Get block index.
                var blockIndexOffset = extractable.BlockIndex - _entry.FirstBlockIndex;
                var start = (long)chunkSize * blockIndexOffset;
                var decompSizeInChunk = _entry.DecompressedSize - (ulong)start;
                var length = Math.Min((long)decompSizeInChunk, chunkSize);

                fixed (byte* compressedPtr = compressedBlock)
                fixed (byte* ptr = buffer)
                {
                    Compression.Decompress(method, compressedPtr, blockSize,
                        ptr, (int)length);
                }

                return;
            }

            // This is the logic in case of multiple outputs, e.g. if user specifies an Array + File output.
            // It incurs additional memory copies, which may bottleneck when extraction is done purely in RAM.
            // Decompress the needed bytes.
            using var extractedBlock = MemoryPool<byte>.Shared.Rent(extractable.DecompressSize);

            fixed (byte* compressedPtr = compressedBlock)
            fixed (byte* extractedPtr = extractedBlock.Memory.Span)
            {
                // Decompress all.
                Compression.Decompress(method, compressedPtr, blockSize,
                    extractedPtr,
                    extractable.DecompressSize);


                // Get block index.
                var blockIndexOffset = extractable.BlockIndex - _entry.FirstBlockIndex;
                var start = (long)chunkSize * blockIndexOffset;
                var decompSizeInChunk = _entry.DecompressedSize - (ulong)start;
                var length = Math.Min((long)decompSizeInChunk, chunkSize);

                fixed (byte* ptr = buffer)
                {
                    Buffer.MemoryCopy(extractedPtr + _entry.DecompressedBlockOffset, ptr, length,
                        length);
                }
            }
        }

        private void MakeBlocks(int chunkSize)
        {
            // Slow due to copy to stack, but not that big a deal here.
            var chunkCount = _entry.GetChunkCount(chunkSize);
            var remainingDecompSize = _entry.DecompressedSize;

            for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
            {
                var blockIndex = _entry.FirstBlockIndex + chunkIndex;
                var block = new ExtractableBlock
                {
                    BlockIndex = blockIndex,
                    DecompressSize = _entry.DecompressedBlockOffset +
                                     (int)Math.Min(remainingDecompSize, (ulong)chunkSize),
                };

                _blocks.Add(block);

                remainingDecompSize -= (ulong)chunkSize;
            }
        }
    }

    internal struct ExtractableBlock
    {
        /// <summary>
        ///     Index of block to decompress.
        /// </summary>
        public required int BlockIndex { get; init; }

        /// <summary>
        ///     Amount of data to decompress in this block.
        ///     This is equivalent to largest <see cref="FileEntry.DecompressedBlockOffset" /> +
        ///     <see cref="FileEntry.DecompressedSize" /> for a file within the block.
        /// </summary>
        public required int DecompressSize { get; set; }
    }

    internal bool TryGetLocation(FileIdentity identity, out AbsolutePath archivePath, out FileEntry fileEntry)
    {
        var hash = identity.XxHash3();
        archivePath = default(AbsolutePath);
        fileEntry = default(FileEntry);
        
        if (!_index.TryGetArchiveOf(hash, out var archive))
            return false;
        archivePath = archive.ArchivePath;
        if (!archive.Entries.TryGetValue(hash, out fileEntry))
            throw new KeyNotFoundException("Missing file entry: " + hash.ToHex() + "this should never happen");
        return true;
    }

#region IReadOnlyStreamSource
    public async ValueTask<Stream?> OpenAsync(FileIdentity identity, CancellationToken cancellationToken = default)
    {
        // The store is keyed by xxHash3; a SHA-1 or other name for the bytes is not one of its entries.
        if (!identity.TryXxHash3(out _) || !(await HaveFile(identity)))
            return null;

        return await GetFileStream(identity, cancellationToken);
    }

    public bool Exists(FileIdentity identity)
    {
        return identity.TryXxHash3(out var hash) && _index.ContainsFile(hash);
    }

    public SourcePriority Priority => SourcePriority.Backup;
#endregion
    
}
