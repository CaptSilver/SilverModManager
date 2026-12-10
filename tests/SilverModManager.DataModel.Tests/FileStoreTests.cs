using System.Collections.Concurrent;
using System.Text;
using DynamicData.Kernel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.GC;
using SilverModManager.Abstractions.Library;
using SilverModManager.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Library;
using Xunit;

namespace SilverModManager.DataModel.Tests;

public class FileStoreTests : ACyberpunkIsolatedGameTest<FileStoreTests>
{
    private readonly ILibraryService _libraryService;
    private readonly IFileStore _fileStore;
    private readonly IConnection _connection;
    private readonly IGarbageCollectorRunner _gcRunner;
    private readonly ITestOutputHelper _output;

    public FileStoreTests(ITestOutputHelper helper) : base(helper)
    {
        _output = helper;
        _libraryService = ServiceProvider.GetRequiredService<ILibraryService>();
        _fileStore = ServiceProvider.GetRequiredService<IFileStore>();
        _connection = ServiceProvider.GetRequiredService<IConnection>();
        _gcRunner = ServiceProvider.GetRequiredService<IGarbageCollectorRunner>();
    }
    
    
    private sealed class RecordingProgress : IProgress<double>
    {
        public List<double> Reports { get; } = [];
        public void Report(double value) => Reports.Add(value);
    }

    private static ArchivedFileEntry RandomEntry(int seed, int length, out byte[] bytes)
    {
        bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return new ArchivedFileEntry(new MemoryStreamFactory($"random{seed}.bin", new MemoryStream(bytes)), FileIdentity.XxHash3(bytes.xxHash3()), Size.FromLong(length));
    }

    // Nothing subscribes here: the version has to count changes nobody was listening to.
    [Fact]
    public async Task BackingUpAFileMovesTheArchivesVersionWithNoSubscriber()
    {
        var before = _fileStore.ArchivesVersion;

        await _fileStore.BackupFiles([RandomEntry(99, 1024, out _)], token: TestContext.Current.CancellationToken);

        _fileStore.ArchivesVersion.Should().BeGreaterThan(before);
    }

    // A reload is also how a garbage collection tells the store it dropped files, and losing files makes nothing
    // available.
    [Fact]
    public async Task AReloadThatFindsNoNewFileLeavesTheArchivesVersion()
    {
        await _fileStore.BackupFiles([RandomEntry(98, 1024, out _)], token: TestContext.Current.CancellationToken);
        var before = _fileStore.ArchivesVersion;

        _fileStore.ReloadCaches();

        _fileStore.ArchivesVersion.Should().Be(before);
    }

    [Fact]
    public async Task AGarbageCollectionLeavesTheArchivesVersion()
    {
        await _fileStore.BackupFiles([RandomEntry(97, 1024, out _)], token: TestContext.Current.CancellationToken);
        var before = _fileStore.ArchivesVersion;

        await _gcRunner.RunAsync();

        _fileStore.ArchivesVersion.Should().Be(before);
    }

    [Fact]
    public async Task BackingUpFiles_ReportsProgressThatNeverGoesBackAndEndsAtOne()
    {
        var entries = Enumerable.Range(1, 12).Select(i => RandomEntry(i, 700 * 1024, out _)).ToList();
        var progress = new RecordingProgress();

        await _fileStore.BackupFiles(entries, deduplicate: false, token: TestContext.Current.CancellationToken, progress: progress);

        progress.Reports.Should().HaveCountGreaterThan(1, "the packer reports as its blocks finish, not only at the end");
        progress.Reports.Should().BeInAscendingOrder("a bar fed by it must not move backwards");
        progress.Reports.Should().OnlyContain(value => value >= 0 && value <= 1);
        progress.Reports.Last().Should().Be(1.0);
    }

    /// <summary>
    /// Bytes the calling thread allocated while <paramref name="work"/> ran. The per-thread counter only means
    /// something if the work finishes on the thread that took the first reading, so that is checked, not assumed:
    /// a continuation that hopped to a pool thread would subtract two different threads' counters, and the
    /// minimum-of-samples logic would then pick the bogus small delta and hide a regression.
    /// </summary>
    private static async Task<long> AllocatedOnThisThread(Func<Task> work)
    {
        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        await work();
        var after = GC.GetAllocatedBytesForCurrentThread();
        var finishedOn = Environment.CurrentManagedThreadId;
        finishedOn.Should().Be(thread, "the per-thread allocation counter is only comparable on the thread that took the first reading");
        (after - before).Should().BeGreaterThan(0, "a backup allocates something on its calling thread; zero or less means the readings came from different threads");
        return after - before;
    }

    [Fact]
    public async Task BackingUpOneFile_AllocatesNoMoreWhenTheStoreAlreadyHoldsManyFiles()
    {
        // A list install makes thousands of backups against a store that already holds hundreds of thousands of
        // entries; each one used to copy and re-freeze the whole index, so the garbage grew with the store.
        var token = TestContext.Current.CancellationToken;
        var seed = 100_000;

        async Task<long> OneBackup()
        {
            var least = long.MaxValue;
            for (var sample = 0; sample < 5; sample++)
            {
                var entry = RandomEntry(seed++, 2048, out _);
                least = Math.Min(least, await AllocatedOnThisThread(() => _fileStore.BackupFiles([entry], token: token)));
            }
            return least;
        }

        var small = await OneBackup();

        for (var archive = 0; archive < 150; archive++)
        {
            var entries = Enumerable.Range(0, 1000).Select(n => RandomEntry(seed++, 32, out _)).ToList();
            await _fileStore.BackupFiles(entries, deduplicate: false, token: token);
        }

        var large = await OneBackup();
        _output.WriteLine($"one backup allocates {small:N0} bytes in a small store, {large:N0} in a store of 150,000 entries");

        (large - small).Should().BeLessThan(1024 * 1024);
    }

    [Fact]
    public async Task BackingUpASmallFile_DoesNotAllocateBuffersForEveryCore()
    {
        // The packer sizes its buffers by its thread count, which defaults to the core count; a few KB of payload
        // must not cost that many megabytes, because a list install makes one backup per archive member.
        var seed = 1000;
        await _fileStore.BackupFiles([RandomEntry(seed++, 2048, out _)], token: TestContext.Current.CancellationToken);

        // The least of several samples. Counted per thread: the process-wide counter also takes in whatever other
        // tests allocate on their own threads, which pushed a clean run past the bound.
        var perBackup = long.MaxValue;
        for (var sample = 0; sample < 5; sample++)
        {
            var entries = Enumerable.Range(0, 4).Select(n => RandomEntry(seed++, 2048, out _)).ToList();
            var allocated = await AllocatedOnThisThread(async () =>
            {
                foreach (var entry in entries)
                    await _fileStore.BackupFiles([entry], token: TestContext.Current.CancellationToken);
            });
            perBackup = Math.Min(perBackup, allocated / 4);
        }

        perBackup.Should().BeLessThan(4 * 1024 * 1024);
    }

    [Fact]
    public async Task BackingUpFiles_StoresBytesThatReadBackIdenticallyAtTheBackupCompressionLevel()
    {
        // One file past the chunk size and several below it, so both the chunked and the solid path are used.
        var big = RandomEntry(100, 6 * 1024 * 1024 + 123, out var bigBytes);
        var smallBytes = new Dictionary<FileIdentity, byte[]>();
        var small = Enumerable.Range(1, 5).Select(i =>
        {
            var entry = RandomEntry(i, 40 * 1024 + i, out var bytes);
            smallBytes[entry.Identity] = bytes;
            return entry;
        }).ToList();
        var compressible = new ArchivedFileEntry(new MemoryStreamFactory("text.txt", new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("silver ", 100_000))))),
            FileIdentity.XxHash3(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("silver ", 100_000))).xxHash3()), Size.FromLong("silver ".Length * 100_000));

        await _fileStore.BackupFiles([big, compressible, .. small], deduplicate: false, token: TestContext.Current.CancellationToken);

        (await _fileStore.Load(big.Identity, TestContext.Current.CancellationToken)).Should().Equal(bigBytes);
        (await _fileStore.Load(compressible.Identity, TestContext.Current.CancellationToken)).Should().Equal(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("silver ", 100_000))));
        foreach (var entry in small) (await _fileStore.Load(entry.Identity, TestContext.Current.CancellationToken)).Should().Equal(smallBytes[entry.Identity]);
    }

    [Fact]
    public async Task BackingUpNothingNewReportsCompletion_WhenThereIsNothingToPack()
    {
        var progress = new RecordingProgress();
        await _fileStore.BackupFiles([], deduplicate: false, token: TestContext.Current.CancellationToken, progress: progress);
        progress.Reports.Should().Equal(1.0);
    }

    [Fact]
    public async Task BackingUpFilesAlreadyStoredReportsCompletion_WhenEverythingIsDeduplicated()
    {
        var entry = RandomEntry(7, 50 * 1024, out _);
        await _fileStore.BackupFiles([entry], deduplicate: false, token: TestContext.Current.CancellationToken);
        var again = RandomEntry(7, 50 * 1024, out _);
        var progress = new RecordingProgress();

        await _fileStore.BackupFiles([again], deduplicate: true, token: TestContext.Current.CancellationToken, progress: progress);

        progress.Reports.Should().Equal(1.0);
    }

    [Fact]
    public async Task AFileThatChangedAfterItWasHashedIsRejectedAndNotIndexed()
    {
        // The bytes a caller packs must be the bytes it hashed: a file rewritten in between would otherwise be
        // stored under a hash that names different content.
        var hashed = "bytes the caller hashed"u8.ToArray();
        var packed = "bytes that replaced them"u8.ToArray();
        var hash = hashed.xxHash3();
        var entry = new ArchivedFileEntry(new MemoryStreamFactory("changed.bin", new MemoryStream(packed)), FileIdentity.XxHash3(hash), Size.FromLong(packed.Length));

        var act = async () => await _fileStore.BackupFiles([entry]);

        await act.Should().ThrowAsync<KeyNotFoundException>();
        (await _fileStore.HaveFile(FileIdentity.XxHash3(hash))).Should().BeFalse();
        (await _fileStore.HaveFile(FileIdentity.XxHash3(packed.xxHash3()))).Should().BeFalse();
    }

    [Fact]
    [GithubIssue(2944)]
    public async Task DeletingModWithSharedFileDoesNotCorrupt()
    {
        // Arrange
        var pathA = FileSystem.GetKnownPath(KnownPath.CurrentDirectory).Combine("Resources").Combine("Lookup Anything 1.48.1-541-1-48-1-1739333325.zip");
        var pathB = FileSystem.GetKnownPath(KnownPath.CurrentDirectory).Combine("Resources").Combine("Lookup Anything 1.49.0-541-1-49-0-1740624009.zip");

        var libraryItemA = await _libraryService.AddLocalFile(pathA, new GameAcquisition(GameInstallation.Game.GameId));
        var libraryItemB = await _libraryService.AddLocalFile(pathB, new GameAcquisition(GameInstallation.Game.GameId));

        // Get the hashes of the files in the library for item B
        var hashesBBefore = LibraryArchiveFileEntry.FindByParent(_connection.Db, libraryItemB)
            .Select(x => x.AsLibraryFile());
        var dataFileBBefore = hashesBBefore.FirstOrOptional(x => x.FileName == "data.json");
        dataFileBBefore.HasValue.Should().BeTrue();
        
        var dataFileBHashBefore = dataFileBBefore.Value.Hash;
        
        // Act
        await _libraryService.RemoveLibraryItems([libraryItemA.AsLibraryFile().AsLibraryItem()], GarbageCollectorRunMode.RunSynchronously);
        
        // Assert
        // Changing A should not affect B

        var hashesBAfter = LibraryArchiveFileEntry.FindByParent(_connection.Db, libraryItemB)
            .Select(x => x.AsLibraryFile());
        
        var dataFileBAfter = hashesBAfter.FirstOrOptional(x => x.FileName == "data.json");
        dataFileBAfter.HasValue.Should().BeTrue();
        
        dataFileBAfter.Value.Hash.Should().Be(dataFileBHashBefore, "Hash should be the same after changing A");

        {
            await using var dataFileBStreamAfter = await _fileStore.GetFileStream(FileIdentity.XxHash3(dataFileBAfter.Value.Hash));
            var dataFileBCheckedHashAfter = await dataFileBStreamAfter.xxHash3Async();
            dataFileBCheckedHashAfter.Should().Be(dataFileBHashBefore, "Hash should be the same after changing A");
        }
    }

    [Fact]
    public async Task Test_ArchiveValidation()
    {
        var bytes = "Hello World"u8.ToArray();
        var ms = new MemoryStream(buffer: bytes);
        var entry = new ArchivedFileEntry(new MemoryStreamFactory("", ms), FileIdentity.XxHash3(Hash.Zero), Size.FromLong(ms.Length));

        var act = async () => await _fileStore.BackupFiles([entry], deduplicate: false);
        await act.Should().ThrowAsync<KeyNotFoundException>(because: "file requested to be backed up doesn't exist in the archive due to bad hash");
    }

    [Fact]
    public async Task HaveFile_Sha1Identity_Throws()
    {
        var sha1 = FileIdentity.Sha1(Sha1Value.FromHex(new string('A', 40)));

        var act = async () => await _fileStore.HaveFile(sha1);

        await act.Should().ThrowAsync<InvalidOperationException>("the store is keyed by xxHash3 and a SHA-1 is not one of its keys");
    }

    [Fact]
    public async Task OpenAsync_Sha1Identity_AnswersNullInsteadOfThrowing()
    {
        var sha1 = FileIdentity.Sha1(Sha1Value.FromHex(new string('A', 40)));
        var source = (IReadOnlyStreamSource)_fileStore;

        var stream = await source.OpenAsync(sha1, TestContext.Current.CancellationToken);

        stream.Should().BeNull("a SHA-1 is not one of the store's xxHash3 keys, so it has nothing to open");
    }

    [Fact]
    public void Exists_Sha1Identity_AnswersFalseInsteadOfThrowing()
    {
        var sha1 = FileIdentity.Sha1(Sha1Value.FromHex(new string('A', 40)));
        var source = (IReadOnlyStreamSource)_fileStore;

        source.Exists(sha1).Should().BeFalse("a SHA-1 is not one of the store's xxHash3 keys");
    }

    [Fact]
    public void ArchivedFileEntry_RejectsANonXxHash3Identity()
    {
        var sha1 = FileIdentity.Sha1(Sha1Value.FromHex(new string('A', 40)));

        var act = () => new ArchivedFileEntry(new MemoryStreamFactory("a.bin", new MemoryStream([1])), sha1, Size.FromLong(1));

        act.Should().Throw<InvalidOperationException>();
    }

    // Entries are rebuilt per call because an ArchivedFileEntry's stream is consumed by the backup.
    [Fact]
    public async Task ConcurrentBackupFilesOnOneStoreKeepEveryFile()
    {
        _fileStore.Should().BeOfType<NxFileStore>();
        const int callers = 16;
        const int callsPerCaller = 3;
        var sizes = new[] { 512, 4096, 70_000 };

        // Seed 5000 is backed up by every caller, so the same hash is in flight many times at once.
        var expected = new ConcurrentDictionary<FileIdentity, byte[]>();
        ArchivedFileEntry Build(int seed, int length)
        {
            var entry = RandomEntry(seed, length, out var bytes);
            expected[entry.Identity] = bytes;
            return entry;
        }

        var gate = new Barrier(callers);
        var tasks = Enumerable.Range(0, callers).Select(caller => Task.Run(async () =>
        {
            gate.SignalAndWait(TestContext.Current.CancellationToken);
            for (var call = 0; call < callsPerCaller; call++)
            {
                var unique = 1000 + caller * 100 + call * 10;
                var batch = new List<ArchivedFileEntry>
                {
                    Build(unique, sizes[0]),
                    Build(unique + 1, sizes[1]),
                    Build(unique + 2, sizes[2]),
                    Build(5000, sizes[1]),
                    Build(5001 + call, sizes[0]),
                };
                await _fileStore.BackupFiles(batch, token: TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(tasks);

        expected.Should().NotBeEmpty();
        foreach (var (identity, bytes) in expected)
        {
            (await _fileStore.HaveFile(identity)).Should().BeTrue($"{identity} was backed up");
            (await _fileStore.Load(identity, TestContext.Current.CancellationToken)).Should().Equal(bytes);
        }
    }
}
