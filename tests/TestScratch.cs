namespace SilverModManager;

/// <summary>
/// Where tests put throwaway data. scripts/test.sh points <see cref="RootVariable"/> at a folder on tmpfs so a
/// run doesn't hammer the checkout's encrypted disk. Without it (an IDE run) everything lands beside the test
/// binaries as before.
/// </summary>
/// <remarks>
/// Compiled into every test assembly from tests/Directory.Build.props rather than shared through a project,
/// so it has no dependencies and every test project can use it.
/// </remarks>
internal static class TestScratch
{
    public const string RootVariable = "SILVER_TEST_SCRATCH";
    public const string ReflinkRootVariable = "SILVER_TEST_SCRATCH_REFLINK";
    public const string HostTempVariable = "SILVER_TEST_HOST_TMPDIR";

    /// <summary>
    /// Scratch folder for tests that don't care which filesystem they are on.
    /// </summary>
    public static string Root { get; } = Resolve(Environment.GetEnvironmentVariable(RootVariable), AppContext.BaseDirectory, RootVariable);

    /// <summary>
    /// Scratch folder on a filesystem that supports reflinks, for tests that deploy with or assert the reflink
    /// backend. tmpfs can't clone, so these can't use <see cref="Root"/>.
    /// </summary>
    public static string ReflinkRoot { get; } = Resolve(Environment.GetEnvironmentVariable(ReflinkRootVariable), AppContext.BaseDirectory, ReflinkRootVariable);

    /// <summary>
    /// The temp folder before test.sh redirected TMPDIR to tmpfs. Tests that need a device other than
    /// /dev/shm (hard links and symlinks across devices) place their "other disk" here.
    /// </summary>
    public static string HostTemp { get; } = ResolveHostTemp(Environment.GetEnvironmentVariable(HostTempVariable));

    /// <summary>
    /// A path under <see cref="Root"/>.
    /// </summary>
    public static string Combine(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>
    /// A path under <see cref="ReflinkRoot"/>.
    /// </summary>
    public static string CombineReflink(params string[] parts) => Path.Combine([ReflinkRoot, .. parts]);

    /// <summary>
    /// The folder under which a test that binds a Unix socket makes its directory: <paramref name="tempPath"/> when
    /// the whole socket path fits in the 108 bytes a socket address holds, else /tmp. test.sh puts TMPDIR in a
    /// per-run folder that can be long on its own.
    /// </summary>
    /// <remarks>
    /// 55 covers the folder name below (13 with its slash), a sync file name of up to 28 with its slash, and
    /// <c>.&lt;7-digit pid&gt;.sock</c> (13), against a limit of 100 that leaves room for the terminator.
    /// </remarks>
    internal static string SocketRoot(string tempPath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(tempPath);
        return trimmed.Length + 55 <= 100 ? trimmed : "/tmp";
    }

    /// <summary>
    /// A new empty folder whose path is short enough to hold a Unix socket. The caller deletes it.
    /// </summary>
    public static string CreateSocketDirectory()
    {
        var path = Path.Combine(SocketRoot(Path.GetTempPath()), $"smm-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}");
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static string Resolve(string? value, string fallback, string variable = RootVariable)
    {
        if (string.IsNullOrWhiteSpace(value)) return Path.TrimEndingDirectorySeparator(fallback);
        if (!Path.IsPathRooted(value)) throw new InvalidOperationException($"{variable} must be an absolute path, got '{value}'.");
        return Path.TrimEndingDirectorySeparator(value);
    }

    internal static string ResolveHostTemp(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Path.TrimEndingDirectorySeparator(Path.GetTempPath()) : Path.TrimEndingDirectorySeparator(value);
}
