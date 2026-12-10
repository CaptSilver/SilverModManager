using System.Text.Json;
using NexusMods.Paths;
using SilverModManager.Sdk.Errors;

namespace SilverModManager.DataModel;

/// <summary>
/// Why a backup was taken.
/// </summary>
public enum DatabaseBackupReason
{
    /// <summary>
    /// Someone asked for it.
    /// </summary>
    Manual,

    /// <summary>
    /// The app took it just before applying database migrations, so it holds the data as the previous version left it.
    /// </summary>
    BeforeMigration,
}

/// <summary>
/// A backup the tool made, as its marker file records it.
/// </summary>
public sealed record DatabaseBackupInfo(string Folder, string AppVersion, int SchemaVersion, DatabaseBackupReason Reason, DateTimeOffset TakenAt, string Source, long SizeBytes);

/// <summary>
/// The new backup, and the earlier one it replaced (null when there was none).
/// </summary>
public sealed record DatabaseBackupResult(DatabaseBackupInfo Backup, string? Removed, long RemovedSizeBytes);

/// <summary>
/// A backup that was refused or failed, with the reason in words for the person running it.
/// </summary>
public sealed class DatabaseBackupException(string message, string? commandLineHint = null) : UserFacingException(message)
{
    /// <inheritdoc />
    public override string Title => "Database backup";

    /// <inheritdoc />
    public override string? CommandLineHint => commandLineHint;
}

/// <summary>
/// The database being backed up: where it lives and how to copy and check it.
/// </summary>
public interface IDatabaseBackupSource
{
    /// <summary>
    /// The folder of the live database.
    /// </summary>
    AbsolutePath DatabasePath { get; }

    /// <summary>
    /// The schema version the live database is at.
    /// </summary>
    int SchemaVersion { get; }

    /// <summary>
    /// Writes a consistent copy of the live database into a folder that does not exist yet.
    /// </summary>
    void Checkpoint(AbsolutePath destination);

    /// <summary>
    /// Throws unless the copy opens and holds data.
    /// </summary>
    void Verify(AbsolutePath checkpoint);

    /// <summary>
    /// Bytes free on the volume holding <paramref name="folder"/>.
    /// </summary>
    long FreeSpace(AbsolutePath folder);
}

/// <summary>
/// Keeps one backup of the database, next to it. The new copy is written and checked before the previous one is
/// removed, and only a folder that carries this tool's marker is ever removed.
/// </summary>
/// <remarks>
/// The backup sits beside the database (same volume), so RocksDB hard-links the table files and the copy costs
/// little space and time. The price: it shares storage with the live database, so it protects against a bad update
/// or a bad edit, not against losing the disk, and the uninstall command removes it along with the data folder.
/// </remarks>
public sealed class DatabaseBackup(IDatabaseBackupSource source)
{
    private const string FolderName = "MnemonicDB.backup";
    private const string DataFolderName = "MnemonicDB.rocksdb";
    private const string MarkerFileName = "backup.json";
    private const string MarkerTool = "SilverModManager.DatabaseBackup";
    private const string StagingSuffix = ".new";
    private const string AsideSuffix = ".old";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record Marker(string Tool, string AppVersion, int SchemaVersion, DatabaseBackupReason Reason, DateTimeOffset TakenAt, string Source);

    // The CLI and the MCP tool both reach the one instance in the window, so two runs can overlap. Without this one
    // would take the other's staging folder for a crash leftover and delete it.
    private readonly object _running = new();

    private string Target => Path.Combine(source.DatabasePath.Parent.ToString(), FolderName);

    /// <summary>
    /// The backup the tool made, or null when there is none. A folder at the same place that the tool did not make
    /// is not a backup.
    /// </summary>
    public DatabaseBackupInfo? Current() => Read(Target);

    /// <summary>
    /// Takes a backup and removes the one it replaces. A failure leaves the earlier backup as it was.
    /// </summary>
    public DatabaseBackupResult Take(DatabaseBackupReason reason, string appVersion, DateTimeOffset now, bool replacePreMigration = false)
    {
        lock (_running)
        {
            try
            {
                return TakeLocked(reason, appVersion, now, replacePreMigration);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new DatabaseBackupException($"The database could not be backed up: {e.Message}");
            }
        }
    }

    private DatabaseBackupResult TakeLocked(DatabaseBackupReason reason, string appVersion, DateTimeOffset now, bool replacePreMigration)
    {
        var target = Target;
        var staging = target + StagingSuffix;
        var aside = target + AsideSuffix;
        RecoverFromInterruptedRun(target, staging, aside);

        var existing = Read(target);
        if (existing is null && Directory.Exists(target)) throw NotOurs(target);

        var schema = source.SchemaVersion;
        if (reason == DatabaseBackupReason.Manual && !replacePreMigration &&
            existing is { Reason: DatabaseBackupReason.BeforeMigration } before && before.SchemaVersion < schema)
        {
            throw new DatabaseBackupException(
                $"The backup in {target} was taken before the update's database changes, and the database has changed since. " +
                "Backing up now would replace it with a copy of the updated database.",
                "Run it again with --force to replace it anyway.");
        }

        var liveSize = SizeOf(source.DatabasePath.ToString());
        var oldSize = existing?.SizeBytes ?? 0;
        var free = source.FreeSpace(source.DatabasePath.Parent);
        if (free < liveSize + oldSize)
        {
            throw new DatabaseBackupException(
                $"There is not enough free space for a backup: it needs about {liveSize + oldSize} bytes (the database, {liveSize}, plus the previous backup, {oldSize}) and {free} are free where {target} would go.");
        }

        var info = WriteAndVerify(staging, new Marker(MarkerTool, appVersion, schema, reason, now, source.DatabasePath.ToString()), existing is not null);

        Swap(target, staging, aside, existing is not null);
        return new DatabaseBackupResult(info with { Folder = target }, existing is null ? null : target, oldSize);
    }

    private DatabaseBackupInfo WriteAndVerify(string staging, Marker marker, bool keepsOld)
    {
        try
        {
            Directory.CreateDirectory(staging);
            // The marker goes first, so a run that dies half way leaves a folder this tool knows to be its own.
            File.WriteAllText(Path.Combine(staging, MarkerFileName), JsonSerializer.Serialize(marker, Json));
            var data = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(staging, DataFolderName));
            source.Checkpoint(data);
            source.Verify(data);
            return new DatabaseBackupInfo(staging, marker.AppVersion, marker.SchemaVersion, marker.Reason, marker.TakenAt, marker.Source, SizeOf(staging));
        }
        catch (Exception e)
        {
            DeleteQuietly(staging);
            throw new DatabaseBackupException($"The database could not be backed up: {e.Message}" + (keepsOld ? " The previous backup was kept." : ""));
        }
    }

    private static void Swap(string target, string staging, string aside, bool hadOld)
    {
        if (hadOld) Directory.Move(target, aside);
        try
        {
            Directory.Move(staging, target);
        }
        catch (Exception e)
        {
            if (hadOld) Directory.Move(aside, target);
            DeleteQuietly(staging);
            throw new DatabaseBackupException($"The new backup could not be moved into place: {e.Message}" + (hadOld ? " The previous backup was kept." : ""));
        }

        if (!hadOld) return;
        try
        {
            Directory.Delete(aside, recursive: true);
        }
        catch (Exception e)
        {
            throw new DatabaseBackupException($"The new backup is in {target}, but the previous one could not be removed from {aside}: {e.Message} The next backup removes it.");
        }
    }

    // A crash between the two moves of a swap leaves the backup under .old, and a crash while writing leaves .new.
    private void RecoverFromInterruptedRun(string target, string staging, string aside)
    {
        if (Directory.Exists(aside))
        {
            if (Read(aside) is null) throw NotOurs(aside);
            if (Directory.Exists(target)) Directory.Delete(aside, recursive: true);
            else Directory.Move(aside, target);
        }

        if (!Directory.Exists(staging)) return;
        if (Read(staging) is null) throw NotOurs(staging);
        Directory.Delete(staging, recursive: true);
    }

    private static DatabaseBackupException NotOurs(string folder) => new(
        $"{folder} exists and was not made by this backup, so it was left alone. Move or remove it to take a backup.");

    private static DatabaseBackupInfo? Read(string folder)
    {
        var markerPath = Path.Combine(folder, MarkerFileName);
        if (!File.Exists(markerPath)) return null;
        try
        {
            var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllText(markerPath), Json);
            if (marker is not { Tool: MarkerTool }) return null;
            return new DatabaseBackupInfo(folder, marker.AppVersion, marker.SchemaVersion, marker.Reason, marker.TakenAt, marker.Source, SizeOf(folder));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not knowing whether the folder is ours, it must not be treated as foreign and left, or as ours and removed.
            throw new DatabaseBackupException($"The backup marker in {markerPath} could not be read: {e.Message}");
        }
    }

    private static long SizeOf(string folder) =>
        Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length) : 0;

    private static void DeleteQuietly(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (IOException) { /* the failure being reported matters more than the leftover, which the next run clears */ }
    }
}
