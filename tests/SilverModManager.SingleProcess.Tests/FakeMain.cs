using System.Net.Sockets;
using NexusMods.Paths;
using Xunit;

namespace SilverModManager.SingleProcess.Tests;

/// <summary>
/// A stand-in for a main process whose greeting a test scripts by hand: a listening socket and a token file at the
/// names a client looks for, with the main slot claimed as a window. Compiled into the CLI tests as well.
/// </summary>
internal sealed class FakeMain : IDisposable
{
    private readonly SyncFile _sync;

    private FakeMain(SyncFile sync, Socket listener, string token)
    {
        _sync = sync;
        Listener = listener;
        Token = token;
    }

    /// <summary>The socket clients connect to.</summary>
    public Socket Listener { get; }

    /// <summary>The token written next to the socket.</summary>
    public string Token { get; }

    public AbsolutePath SocketPath => _sync.SocketPathFor(Environment.ProcessId);

    public AbsolutePath TokenPath => _sync.TokenPathFor(Environment.ProcessId);

    /// <summary>
    /// Listens at this process's socket name, writes a token and claims the slot as a window that serves no TCP port.
    /// </summary>
    /// <param name="sync">The sync file the client under test reads.</param>
    /// <param name="backlog">How many connections may queue; small to make a main that never accepts fill up.</param>
    public static FakeMain Start(SyncFile sync, int backlog = ServerSocket.DefaultBacklog)
    {
        var token = ServerToken.Create(sync.TokenPathFor(Environment.ProcessId));
        var listener = ServerSocket.Listen(sync.SocketPathFor(Environment.ProcessId), backlog);
        Assert.True(sync.TrySetMain(MainKind.Gui, 0), "the fake main could not claim the main slot");
        return new FakeMain(sync, listener, token);
    }

    /// <summary>Takes the next connection, for a test that scripts the greeting itself.</summary>
    public Socket Accept() => Listener.Accept();

    /// <summary>
    /// A blocking connection that returns once the main's queue has it. For a test that connects from a thread of its
    /// own, or one whose peer must leave at once.
    /// </summary>
    public static Socket ConnectRaw(AbsolutePath socketPath)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(socketPath.GetFullPath()));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects without blocking until the queue refuses one more, so that the next client finds the main alive and not
    /// accepting. The caller disposes the returned sockets.
    /// </summary>
    public List<Socket> FillBacklog()
    {
        const int cap = 64;
        var endpoint = new UnixDomainSocketEndPoint(SocketPath.GetFullPath());
        var fillers = new List<Socket>();
        for (var i = 0; i < cap; i++)
        {
            var filler = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { Blocking = false };
            try
            {
                filler.Connect(endpoint);
                fillers.Add(filler);
            }
            catch (SocketException)
            {
                filler.Dispose();
                return fillers;
            }
        }

        foreach (var filler in fillers) filler.Dispose();
        Assert.Fail($"The accept queue still took connections after {cap} of them.");
        return fillers;
    }

    public void Dispose()
    {
        Listener.Dispose();
        File.Delete(SocketPath.GetFullPath());
        File.Delete(TokenPath.GetFullPath());
    }
}
