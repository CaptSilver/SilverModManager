using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.DataModel.SchemaVersions;
using SilverModManager.MnemonicDB;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using RocksDbBackend = SilverModManager.MnemonicDB.Storage.RocksDbBackend.Backend;

namespace SilverModManager.DataModel.Tests;

/// <summary>
/// The backup keeps exactly one copy that it made itself: the new one is written and checked before the old one goes,
/// and nothing without the tool's marker is ever removed.
/// </summary>
public sealed class DatabaseBackupTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    private readonly string _folder = MakeFolder("db-backup-");

    private static string MakeFolder(string prefix)
    {
        var path = TestScratch.Combine(prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Home => Path.Combine(_folder, "DataModel");
    private string LivePath => Path.Combine(Home, "MnemonicDB.rocksdb");
    private string BackupPath => Path.Combine(Home, "MnemonicDB.backup");

    // Writes a file where RocksDB would write its files, so the verify step has something to look at.
    private sealed class FakeSource(string livePath) : IDatabaseBackupSource
    {
        public int SchemaVersion { get; set; } = 3;
        public long Free { get; set; } = long.MaxValue;
        public Exception? CheckpointFails { get; set; }
        public bool VerifyFails { get; set; }
        public Action? DuringCheckpoint { get; set; }
        public int Checkpoints { get; private set; }
        public AbsolutePath DatabasePath => FileSystem.Shared.FromUnsanitizedFullPath(livePath);

        public void Checkpoint(AbsolutePath destination)
        {
            Checkpoints++;
            DuringCheckpoint?.Invoke();
            Directory.CreateDirectory(destination.ToString());
            File.WriteAllText(Path.Combine(destination.ToString(), "data.sst"), $"copy {Checkpoints}");
            if (CheckpointFails is { } failure) throw failure;
        }

        public void Verify(AbsolutePath checkpoint)
        {
            if (VerifyFails) throw new InvalidDataException("the copy does not open");
        }

        public long FreeSpace(AbsolutePath folder) => Free;
    }

    private FakeSource NewSource()
    {
        Directory.CreateDirectory(LivePath);
        File.WriteAllBytes(Path.Combine(LivePath, "live.sst"), new byte[1000]);
        return new FakeSource(LivePath);
    }

    private static DatabaseBackupResult Take(DatabaseBackup backup, DateTimeOffset? now = null, DatabaseBackupReason reason = DatabaseBackupReason.Manual, bool replacePreMigration = false)
        => backup.Take(reason, "0.9.1", now ?? T0, replacePreMigration);

    private string[] Siblings() => Directory.GetFileSystemEntries(Home).Select(Path.GetFileName).Order().ToArray()!;

    [Fact]
    public void ABackup_RecordsItsVersionTimeAndSource_AndCanBeReadBack()
    {
        var backup = new DatabaseBackup(NewSource());

        var result = Take(backup);

        result.Removed.Should().BeNull();
        var info = backup.Current();
        info.Should().NotBeNull();
        info!.Folder.Should().Be(BackupPath);
        info.AppVersion.Should().Be("0.9.1");
        info.SchemaVersion.Should().Be(3);
        info.TakenAt.Should().Be(T0);
        info.Source.Should().Be(LivePath);
        info.Reason.Should().Be(DatabaseBackupReason.Manual);
        info.SizeBytes.Should().BeGreaterThan(0);
        result.Backup.Should().Be(info);
    }

    [Fact]
    public void WithNoBackupYet_CurrentIsNull()
    {
        new DatabaseBackup(NewSource()).Current().Should().BeNull();
    }

    [Fact]
    public void ASecondBackup_ReplacesTheFirst_AndLeavesExactlyOneFolder()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);

        var second = Take(backup, T0.AddHours(1));

        second.Removed.Should().Be(BackupPath, "the earlier backup is reported as removed");
        second.RemovedSizeBytes.Should().BeGreaterThan(0);
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
        File.ReadAllText(Path.Combine(BackupPath, "MnemonicDB.rocksdb", "data.sst")).Should().Be("copy 2");
        backup.Current()!.TakenAt.Should().Be(T0.AddHours(1));
    }

    [Fact]
    public void AVerifyFailure_KeepsTheOldBackup_LeavesNothingBehind_AndSaysWhy()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        source.VerifyFails = true;

        var second = () => Take(backup, T0.AddHours(1));

        second.Should().Throw<DatabaseBackupException>().WithMessage("*does not open*").And.Message.Should().Contain("previous backup was kept");
        File.ReadAllText(Path.Combine(BackupPath, "MnemonicDB.rocksdb", "data.sst")).Should().Be("copy 1");
        backup.Current()!.TakenAt.Should().Be(T0);
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
    }

    [Fact]
    public void ACheckpointFailure_KeepsTheOldBackup_AndLeavesNothingBehind()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        source.CheckpointFails = new IOException("disk went away");

        var second = () => Take(backup, T0.AddHours(1));

        second.Should().Throw<DatabaseBackupException>().WithMessage("*disk went away*");
        File.ReadAllText(Path.Combine(BackupPath, "MnemonicDB.rocksdb", "data.sst")).Should().Be("copy 1");
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
    }

    [Fact]
    public void AFolderWithoutTheMarker_IsNeverRemovedOrWrittenInto()
    {
        var source = NewSource();
        Directory.CreateDirectory(BackupPath);
        File.WriteAllText(Path.Combine(BackupPath, "mine.txt"), "hand made");
        var backup = new DatabaseBackup(source);

        var take = () => Take(backup);

        take.Should().Throw<DatabaseBackupException>().WithMessage("*not made by*");
        File.ReadAllText(Path.Combine(BackupPath, "mine.txt")).Should().Be("hand made");
        Directory.GetFileSystemEntries(BackupPath).Should().HaveCount(1);
        source.Checkpoints.Should().Be(0);
        backup.Current().Should().BeNull("a folder the tool did not make is not its backup");
    }

    [Fact]
    public void AStagingFolderWithoutTheMarker_IsNeverRemoved()
    {
        var source = NewSource();
        Directory.CreateDirectory(BackupPath + ".new");
        File.WriteAllText(Path.Combine(BackupPath + ".new", "mine.txt"), "hand made");

        var take = () => Take(new DatabaseBackup(source));

        take.Should().Throw<DatabaseBackupException>().WithMessage("*not made by*");
        File.ReadAllText(Path.Combine(BackupPath + ".new", "mine.txt")).Should().Be("hand made");
    }

    [Fact]
    public async Task TwoBackupsAtOnce_RunOneAfterTheOther()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        using var inCheckpoint = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        source.DuringCheckpoint = () =>
        {
            source.DuringCheckpoint = null;
            inCheckpoint.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };

        var first = Task.Run(() => Take(backup, T0.AddHours(1)));
        inCheckpoint.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        var second = Task.Run(() => Take(backup, T0.AddHours(2)));
        await Task.Delay(200);
        release.Set();

        await first;
        await second;
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
        backup.Current()!.TakenAt.Should().Be(T0.AddHours(2));
    }

    [Fact]
    public void AMarkerThatCannotBeRead_IsRefusedReadablyNotWithARawException()
    {
        if (OperatingSystem.IsWindows()) return;
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        var marker = Path.Combine(BackupPath, "backup.json");
        File.SetUnixFileMode(marker, UnixFileMode.None);
        try
        {
            if (Environment.UserName == "root") return;
            var take = () => Take(backup, T0.AddHours(1));

            take.Should().Throw<DatabaseBackupException>();
        }
        finally
        {
            File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void HandMadeBackupsBesideTheDatabase_AreLeftAlone()
    {
        var source = NewSource();
        var handMade = Path.Combine(Home, "SilverModManager-backup-2026-12-01");
        Directory.CreateDirectory(handMade);
        File.WriteAllText(Path.Combine(handMade, "keep.txt"), "x");
        var backup = new DatabaseBackup(source);

        Take(backup);
        Take(backup, T0.AddHours(1));

        File.ReadAllText(Path.Combine(handMade, "keep.txt")).Should().Be("x");
    }

    [Fact]
    public void NotEnoughFreeSpaceForTheCopyAndTheOldBackup_RefusesBeforeWritingAnything()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        var oldSize = backup.Current()!.SizeBytes;
        source.Free = 1000 + oldSize - 1;

        var second = () => Take(backup, T0.AddHours(1));

        second.Should().Throw<DatabaseBackupException>().WithMessage("*free space*");
        source.Checkpoints.Should().Be(1);
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
        backup.Current()!.TakenAt.Should().Be(T0);
    }

    [Fact]
    public void JustEnoughFreeSpace_IsAccepted()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        source.Free = 1000 + backup.Current()!.SizeBytes;

        Take(backup, T0.AddHours(1));

        backup.Current()!.TakenAt.Should().Be(T0.AddHours(1));
    }

    [Fact]
    public void AStagingFolderLeftByACrash_IsClearedAndTheRunSucceeds()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        // A run that died after writing its marker leaves a staging folder of its own.
        Directory.Move(BackupPath, BackupPath + ".new");
        Directory.CreateDirectory(BackupPath);
        Directory.Delete(BackupPath);

        Take(backup, T0.AddHours(1));

        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
        backup.Current()!.TakenAt.Should().Be(T0.AddHours(1));
    }

    [Fact]
    public void AnOldFolderLeftByACrashDuringTheSwap_IsPutBackAsTheBackup()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup);
        // The run died between moving the old backup aside and moving the new one in.
        Directory.Move(BackupPath, BackupPath + ".old");
        source.VerifyFails = true;

        var take = () => Take(backup, T0.AddHours(1));

        take.Should().Throw<DatabaseBackupException>();
        backup.Current()!.TakenAt.Should().Be(T0, "the old backup is the one to keep when the new one fails");
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
    }

    [Fact]
    public void ABackupTakenBeforeMigrations_IsNotReplacedByACopyOfTheMigratedDatabase()
    {
        var source = NewSource();
        source.SchemaVersion = 3;
        var backup = new DatabaseBackup(source);
        Take(backup, reason: DatabaseBackupReason.BeforeMigration);
        source.SchemaVersion = 5;

        var manual = () => Take(backup, T0.AddHours(1));

        manual.Should().Throw<DatabaseBackupException>().WithMessage("*before the update*");
        backup.Current()!.SchemaVersion.Should().Be(3);

        Take(backup, T0.AddHours(2), replacePreMigration: true);
        backup.Current()!.SchemaVersion.Should().Be(5);
        backup.Current()!.Reason.Should().Be(DatabaseBackupReason.Manual);
    }

    [Fact]
    public void ABackupTakenBeforeMigrations_IsReplacedFreelyWhileTheSchemaIsUnchanged()
    {
        var source = NewSource();
        var backup = new DatabaseBackup(source);
        Take(backup, reason: DatabaseBackupReason.BeforeMigration);

        Take(backup, T0.AddHours(1));

        backup.Current()!.Reason.Should().Be(DatabaseBackupReason.Manual);
    }

    [Fact]
    public async Task ABackupOfARealStoreThatIsOpenAndBeingWritten_ReopensAndRotates()
    {
        Directory.CreateDirectory(LivePath);
        var path = FileSystem.Shared.FromUnsanitizedFullPath(LivePath);
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddMnemonicDB()
            .AddSingleton<IStoreBackend>(_ => new RocksDbBackend())
            .AddDatomStoreSettings(new DatomStoreSettings { Path = path })
            .AddMigrationLogItemModel()
            .BuildServiceProvider();
        var connection = provider.GetRequiredService<IConnection>();
        var source = new LiveSource((RocksDbBackend)provider.GetRequiredService<IStoreBackend>(), path);
        for (ushort i = 1; i <= 10; i++) await Commit(connection, i);
        var backup = new DatabaseBackup(source);

        var writing = Task.Run(async () => { for (ushort i = 11; i < 200; i++) await Commit(connection, i); });
        Take(backup);
        await writing;
        var second = Take(backup, T0.AddHours(1));

        second.Removed.Should().Be(BackupPath);
        Siblings().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
        RocksDbBackend.VerifyCheckpoint(FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(BackupPath, "MnemonicDB.rocksdb")));
    }

    private sealed class LiveSource(RocksDbBackend backend, AbsolutePath path) : IDatabaseBackupSource
    {
        public AbsolutePath DatabasePath => path;
        public int SchemaVersion => 1;
        public void Checkpoint(AbsolutePath destination) => backend.Checkpoint(destination);
        public void Verify(AbsolutePath checkpoint) => RocksDbBackend.VerifyCheckpoint(checkpoint);
        public long FreeSpace(AbsolutePath folder) => long.MaxValue;
    }

    private static async Task Commit(IConnection connection, ushort id)
    {
        using var tx = connection.BeginTransaction();
        _ = new MigrationLogItem.New(tx)
        {
            MigrationId = MigrationId.From(id),
            RunAt = DateTimeOffset.UnixEpoch.AddSeconds(id),
            WasRun = true,
        };
        await tx.Commit();
    }
}
