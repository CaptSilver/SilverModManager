using System.Security.Cryptography;
using System.Text;
using NexusMods.Paths;

namespace SilverModManager.SingleProcess;

/// <summary>
/// The secret every request to the CLI server has to present: a command, a launch, anything that asks the main
/// process to act. It lives in a file only the owner can read, so only a process of the same user can ask, even
/// where something else lets a process reach the server's socket.
/// </summary>
internal static class ServerToken
{
    /// <summary>
    /// Writes a fresh token over any earlier one, readable by the owner only from the first byte, and returns it.
    /// </summary>
    public static string Create(AbsolutePath path)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var file = path.GetFullPath();

        // A file left by an earlier run keeps its old mode when it is overwritten.
        File.Delete(file);
        using var stream = new FileStream(file, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        using var writer = new StreamWriter(stream);
        writer.Write(token);
        return token;
    }

    /// <summary>
    /// The token the main process left, or null when there is none to read.
    /// </summary>
    public static string? Read(AbsolutePath path)
    {
        try
        {
            var text = File.ReadAllText(path.GetFullPath()).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="given"/> is the token the server expects. A missing token on either side never matches.
    /// </summary>
    /// <remarks>
    /// The comparison time depends on the lengths but not the content; a real token is always the same length, so
    /// the length gives nothing away.
    /// </remarks>
    public static bool Matches(string? expected, string? given)
        => expected is not null && given is not null
           && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));
}
