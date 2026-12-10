using NexusMods.Paths;
using SilverModManager.DataModel.SchemaVersions;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using SilverModManager.Sdk.Settings;
using RocksDbBackend = SilverModManager.MnemonicDB.Storage.RocksDbBackend.Backend;

namespace SilverModManager.DataModel;

/// <summary>
/// The app's RocksDB database, copied through the open backend so the copy is consistent while the app writes to it.
/// </summary>
public sealed class LiveDatabaseBackupSource(IStoreBackend backend, ISettingsManager settings, IFileSystem fileSystem, MigrationService migrations) : IDatabaseBackupSource
{
    /// <inheritdoc />
    public AbsolutePath DatabasePath
    {
        get
        {
            var model = settings.Get<DataModelSettings>();
            if (model.UseInMemoryDataModel) throw new DatabaseBackupException("The database is kept in memory, so there are no files to back up.");
            return model.MnemonicDBPath.ToPath(fileSystem);
        }
    }

    /// <inheritdoc />
    public int SchemaVersion => migrations.CurrentVersion;

    /// <inheritdoc />
    public void Checkpoint(AbsolutePath destination)
    {
        if (backend is not RocksDbBackend rocks) throw new DatabaseBackupException("This storage backend cannot be backed up.");
        rocks.Checkpoint(destination);
    }

    /// <inheritdoc />
    public void Verify(AbsolutePath checkpoint) => RocksDbBackend.VerifyCheckpoint(checkpoint);

    /// <inheritdoc />
    public long FreeSpace(AbsolutePath folder) => new DriveInfo(folder.ToString()).AvailableFreeSpace;
}
