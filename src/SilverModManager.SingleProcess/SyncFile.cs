using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NexusMods.Paths;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.SingleProcess;

/// <summary>
/// A shared file that is used to synchronize the main process and client processes.
/// </summary>
public class SyncFile
{
    // Slot 0 layout: pid in the high 32 bits, kind in bits 16..31, port in bits 0..15. This build serves on a socket
    // beside the sync file and writes port 0; a nonzero port means a build that listened on loopback TCP.
    private const int KindShift = 16;
    private const ulong PortMask = 0xFFFF;

    private readonly MultiProcessSharedArray _sharedArray;
    private readonly AbsolutePath _path;
    private readonly ILogger<SyncFile> _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    public SyncFile(ILogger<SyncFile> logger, ISettingsManager settingsManager)
        : this(logger, settingsManager.Get<CliSettings>().SyncFile) { }

    internal SyncFile(ILogger<SyncFile> logger, AbsolutePath path)
    {
        _logger = logger;
        _path = path;
        _logger.LogDebug("Using Sync File: {SyncFile}", path);
        _sharedArray = new MultiProcessSharedArray(path, itemCount: 8);
    }

    /// <summary>
    /// Where the main process with the given pid leaves the token a client has to present with every request. Next to
    /// the sync file so that both find it from the same setting, and named by pid so that a start that loses the main
    /// slot never overwrites the token of the main that holds it.
    /// </summary>
    internal AbsolutePath TokenPathFor(int pid) => _path.AppendExtension(new Extension($".{pid}.token"));

    /// <summary>
    /// Where the main process with the given pid listens for clients.
    /// </summary>
    internal AbsolutePath SocketPathFor(int pid) => _path.AppendExtension(new Extension($".{pid}.sock"));

    /// <summary>
    /// Socket and token files that a main process left behind: those named for a pid other than
    /// <paramref name="exceptPid"/>, and the single token file older builds wrote. Only for a process that holds the
    /// main slot, because only then is no other main alive to own them.
    /// </summary>
    internal IReadOnlyList<AbsolutePath> LeftoverServerFiles(int exceptPid)
    {
        var fullPath = _path.GetFullPath();
        var directory = Path.GetDirectoryName(fullPath);
        if (directory is null || !Directory.Exists(directory)) return [];

        var prefix = Path.GetFileName(fullPath) + ".";
        var leftovers = new List<AbsolutePath>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, prefix + "*"))
        {
            // The pattern also matches the sync file itself, which has no suffix.
            var name = Path.GetFileName(entry);
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;

            var suffix = name[prefix.Length..];
            if (suffix == "launch-token" || IsServerFileOfAnotherPid(suffix, exceptPid))
                leftovers.Add(_path.FileSystem.FromUnsanitizedFullPath(entry));
        }

        return leftovers;
    }

    private static bool IsServerFileOfAnotherPid(string suffix, int exceptPid)
    {
        var dot = suffix.IndexOf('.');
        if (dot <= 0) return false;

        var extension = suffix[(dot + 1)..];
        return (extension is "sock" or "token")
               && int.TryParse(suffix.AsSpan(0, dot), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid)
               && pid != exceptPid;
    }

    /// <summary>
    /// The raw slot 0 word, for tests that need to plant or inspect it.
    /// </summary>
    internal ulong RawMainWord => _sharedArray.Get(0);
    
    /// <summary>
    /// True if the main process is running
    /// </summary>
    public bool IsMainRunning => GetSyncInfo().Process is not null;
    
    /// <summary>
    /// Returns the current process, its kind and its port that's stored in the sync file
    /// </summary>
    public (Process? Process, MainKind Kind, int Port) GetSyncInfo()
    {
        var rawValue = _sharedArray.Get(0);
        var processId = (int)(rawValue >> 32);
        var kind = (MainKind)((rawValue >> KindShift) & 0xFFFF);
        var port = (int)(rawValue & PortMask);

        _logger.LogDebug("Sync file contents: {Port}, {Kind}, {ProcessId}", port, kind, processId);

        // A dead pid means no main, whatever kind it left behind.
        if (processId == 0) return (null, kind, port);
        return (GetProcessById(processId), kind, port);
    }

    /// <summary>
    /// Flags this process as the main process, returns false if another process is already the main process
    /// </summary>
    public bool TrySetMain(MainKind kind, int port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, (int)PortMask);

        var newProcessId = Environment.ProcessId;
        var newContents = ((ulong)newProcessId << 32) | ((ulong)kind << KindShift) | (uint)port;

        var currentRawValue = _sharedArray.Get(0);
        var currentProcessId = (int)(currentRawValue >> 32);

        var process = GetProcessById(currentProcessId);
        if (process is not null && process.Id != newProcessId)
            return false;

        return _sharedArray.CompareAndSwap(0, currentRawValue, newContents);
    }

    /// <summary>
    /// Clears the main process entry, but only if it still holds this process's id.
    /// </summary>
    public bool ReleaseMain()
    {
        var currentRawValue = _sharedArray.Get(0);
        if ((int)(currentRawValue >> 32) != Environment.ProcessId) return false;

        // The CAS fails if another process claimed the slot between the read and here.
        return _sharedArray.CompareAndSwap(0, currentRawValue, 0);
    }

    /// <summary>
    /// Clears the main entry if it still names <paramref name="processId"/>. For an entry whose process is alive but is
    /// no longer a SilverModManager, which would otherwise hold the slot for as long as that program runs.
    /// </summary>
    public bool ReleaseStale(int processId)
    {
        var currentRawValue = _sharedArray.Get(0);
        if ((int)(currentRawValue >> 32) != processId) return false;
        return _sharedArray.CompareAndSwap(0, currentRawValue, 0);
    }

    /// <summary>
    /// Returns the process with the given id, or null if it doesn't exist
    /// </summary>
    private static Process? GetProcessById(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return process.Id == 0 ? null : process;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

