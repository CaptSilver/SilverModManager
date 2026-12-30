using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Paths.Utilities;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.DataModel.Tests;

public class NxFileStoreBackupFailureTests : ACyberpunkIsolatedGameTest<NxFileStoreBackupFailureTests>
{
    private readonly IFileStore _fileStore;
    private readonly AbsolutePath[] _archiveLocations;

    public NxFileStoreBackupFailureTests(ITestOutputHelper helper) : base(helper)
    {
        _fileStore = ServiceProvider.GetRequiredService<IFileStore>();
        var settings = ServiceProvider.GetRequiredService<ISettingsManager>().Get<DataModelSettings>();
        _archiveLocations = settings.ArchiveLocations.Select(l => l.ToPath(FileSystem)).ToArray();
    }

    private AbsolutePath[] TempFilesInArchiveLocations() =>
        _archiveLocations.SelectMany(loc => loc.EnumerateFiles(KnownExtensions.Tmp)).ToArray();

    [Fact]
    public async Task BackupFiles_WhenSecondStreamFactoryThrows_DisposesFirstStreamAndLeavesNoTempFiles()
    {
        var firstBytes = "first entry payload"u8.ToArray();
        var secondBytes = "second entry payload"u8.ToArray();
        var firstStream = new TrackingStream(firstBytes);

        var firstEntry = new ArchivedFileEntry(
            new DelegateStreamFactory("first.bin", () => ValueTask.FromResult<Stream>(firstStream)),
            FileIdentity.XxHash3(firstBytes.xxHash3()),
            Size.FromLong(firstBytes.Length));
        var secondEntry = new ArchivedFileEntry(
            new DelegateStreamFactory("second.bin", () => ValueTask.FromException<Stream>(new IOException("Simulated open failure"))),
            FileIdentity.XxHash3(secondBytes.xxHash3()),
            Size.FromLong(secondBytes.Length));

        var act = async () => await _fileStore.BackupFiles([firstEntry, secondEntry], deduplicate: false, token: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();
        firstStream.IsDisposed.Should().BeTrue("already opened source streams must be disposed when a later StreamFactory throws");
        TempFilesInArchiveLocations().Should().BeEmpty();
    }

    [Fact]
    public async Task BackupFiles_WhenProgressThrowsDuringPack_DisposesStreamsAndDeletesTempFile()
    {
        var firstBytes = "first entry payload for progress fault"u8.ToArray();
        var firstStream = new TrackingStream(firstBytes);
        var firstEntry = new ArchivedFileEntry(
            new DelegateStreamFactory("first.bin", () => ValueTask.FromResult<Stream>(firstStream)),
            FileIdentity.XxHash3(firstBytes.xxHash3()),
            Size.FromLong(firstBytes.Length));

        var act = async () => await _fileStore.BackupFiles(
            [firstEntry],
            deduplicate: false,
            token: TestContext.Current.CancellationToken,
            progress: new ThrowingProgress());

        await act.Should().ThrowAsync<IOException>().WithMessage("Simulated pack failure");
        firstStream.IsDisposed.Should().BeTrue("opened source streams must be disposed when Build fails");
        TempFilesInArchiveLocations().Should().BeEmpty("a failed Build must not leave an orphaned .tmp archive");
    }

    [Fact]
    public async Task ReloadCaches_DeletesOrphanGuidTempArchivesOlderThanProcessStartAndKeepsFreshOrUnrelatedOnes()
    {
        var archiveDir = _archiveLocations.First();
        var oldOrphan = archiveDir.Combine(Guid.NewGuid().ToString()).AppendExtension(KnownExtensions.Tmp);
        var freshTemp = archiveDir.Combine(Guid.NewGuid().ToString()).AppendExtension(KnownExtensions.Tmp);
        var unrelatedTemp = archiveDir.Combine("not-a-guid").AppendExtension(KnownExtensions.Tmp);

        await oldOrphan.WriteAllTextAsync("stale-orphan", TestContext.Current.CancellationToken);
        await freshTemp.WriteAllTextAsync("in-progress", TestContext.Current.CancellationToken);
        await unrelatedTemp.WriteAllTextAsync("unrelated", TestContext.Current.CancellationToken);

        var oneHourAgo = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(oldOrphan.GetFullPath(), oneHourAgo);
        File.SetLastWriteTimeUtc(unrelatedTemp.GetFullPath(), oneHourAgo);

        _fileStore.ReloadCaches();

        oldOrphan.FileExists.Should().BeFalse("an orphaned <guid>.tmp older than this process should be swept");
        freshTemp.FileExists.Should().BeTrue("a <guid>.tmp created by the current process may still be in flight");
        unrelatedTemp.FileExists.Should().BeTrue("unrelated .tmp files must not be touched");
    }

    private sealed class DelegateStreamFactory(RelativePath fileName, Func<ValueTask<Stream>> factory) : IStreamFactory
    {
        public RelativePath FileName => fileName;
        public ValueTask<Stream> GetStreamAsync() => factory();
    }

    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return base.DisposeAsync();
        }
    }

    private sealed class ThrowingProgress : IProgress<double>
    {
        public void Report(double value) => throw new IOException("Simulated pack failure");
    }
}
