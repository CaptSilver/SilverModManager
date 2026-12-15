using System.Net.Sockets;
using NexusMods.Paths;

namespace SilverModManager.SingleProcess;

/// <summary>
/// The Unix domain socket the CLI server listens on and its clients connect to. Reaching a socket takes write access
/// to its file, so the file mode, not an open port, decides who may talk to the main process.
/// </summary>
internal static class ServerSocket
{
    /// <summary>
    /// How many connections may wait to be accepted. A burst of clients (a download batch's verbs, a script) must not be
    /// turned away while the accept thread is greeting the one before.
    /// </summary>
    public const int DefaultBacklog = 512;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Binds a socket at <paramref name="path"/>, readable and writable by the owner only, and starts listening.
    /// </summary>
    /// <remarks>
    /// The mode is set before <c>listen</c>, and a connect to a socket that is not listening is refused, so there is no
    /// moment at which the socket is both reachable and open to others. A file from an earlier process with the same
    /// pid is deleted first, since a bind never replaces one.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The path is too long for a socket address.</exception>
    public static Socket Listen(AbsolutePath path, int backlog = DefaultBacklog)
    {
        var file = path.GetFullPath();
        var endpoint = new UnixDomainSocketEndPoint(file);
        File.Delete(file);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(endpoint);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            socket.Listen(backlog);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects to the socket at <paramref name="path"/>, retrying while the accept queue is full, until
    /// <paramref name="timeout"/> has passed.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// The timeout passed (<paramref name="token"/> is not cancelled then) or <paramref name="token"/> was cancelled.
    /// </exception>
    /// <exception cref="SocketException">There is no socket at the path, or nothing listens on it.</exception>
    public static async Task<Socket> ConnectAsync(AbsolutePath path, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var endpoint = new UnixDomainSocketEndPoint(path.GetFullPath());

        while (true)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(endpoint, deadline.Token);
                return socket;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock or SocketError.TryAgain)
            {
                // A full queue: the main is alive and busy, so wait for room instead of reporting it gone.
                socket.Dispose();
                await Task.Delay(RetryDelay, deadline.Token);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
