using NexusMods.Paths;
using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Cli;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Settings;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.ProxyConsole;
using SilverModManager.ProxyConsole.Messages;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.SingleProcess.Exceptions;

namespace SilverModManager.SingleProcess;

/// <summary>
/// A long-running service that listens on a Unix socket beside the sync file and executes what clients send as if
/// it ran as a CLI command. Every request has to present the token this process wrote next to the socket; a
/// connection that does not gets nothing run for it.
/// </summary>
public sealed class CliServer : IHostedService, IDisposable
{
    private static readonly TimeSpan DefaultFirstReadTimeout = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private CancellationToken Token => _cancellationTokenSource.Token;

    private bool _started;

    private Socket? _listener;
    private string? _token;
    private IRenderableDefinition[] _renderableDefinitions = [];
    private readonly ConcurrentDictionary<Guid, (Task Task, NetworkStream Stream)> _runningClients = [];

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CliServer> _logger;
    private readonly CommandLineConfigurator _configurator;
    private readonly SyncFile _syncFile;
    private readonly AppBuild _build;
    private readonly TimeSpan _firstReadTimeout;

    /// <summary>
    /// Constructor.
    /// </summary>
    public CliServer(
        ILogger<CliServer> logger,
        CommandLineConfigurator configurator,
        ISettingsManager settingsManager,
        SyncFile syncFile,
        IServiceProvider serviceProvider,
        AppBuild? build = null,
        TimeSpan? firstReadTimeout = null)
    {
        _build = build ?? AppBuild.Current;
        _firstReadTimeout = firstReadTimeout ?? DefaultFirstReadTimeout;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _configurator = configurator;
        _syncFile = syncFile;

        settingsManager.Get<CliSettings>();
    }
    
    /// <summary>
    /// Starts the CLI server, listening for incoming connections.
    /// This method needs to be called explicitly to start the server.
    /// </summary>
    /// <exception cref="CliServerUnavailable">The socket or the token file could not be created.</exception>
    /// <exception cref="SingleProcessLockException">Another process holds the main slot.</exception>
    public async Task StartCliServerAsync()
    {
        if (!_started)
        {
            _started = true;
            try
            {
                await StartListenerAsync();
            }
            catch
            {
                _started = false;
                throw;
            }
        }
    }

    private Task StartListenerAsync()
    {
        var pid = Environment.ProcessId;
        var socketPath = _syncFile.SocketPathFor(pid);
        var tokenPath = _syncFile.TokenPathFor(pid);

        // Only this process's own names are touched until the slot is ours: a start that loses it must leave the live
        // main's socket and token alone.
        Socket listener;
        try
        {
            WarnIfDirectoryIsShared(socketPath);
            _token = ServerToken.Create(tokenPath);
            listener = ServerSocket.Listen(socketPath);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or SocketException or IOException or UnauthorizedAccessException)
        {
            DeleteGuarded(tokenPath);
            DeleteGuarded(socketPath);
            _logger.LogError(e, "Could not open the CLI socket {Socket}", socketPath);
            throw Unavailable(socketPath, e);
        }

        _listener = listener;

        // The accept loop and the greeting run on a thread of their own and use blocking calls. Async socket work
        // finishes on the thread pool, and while a download batch holds every worker a greeting that waits for one
        // looks like a hung main to the process asking.
        _renderableDefinitions = _serviceProvider.GetRequiredService<IEnumerable<IRenderableDefinition>>().ToArray();
        new Thread(() => AcceptLoop(listener)) { IsBackground = true, Name = "CliServer accept" }.Start();

        // Last, so a client that finds the slot finds the socket and the token too.
        if (!_syncFile.TrySetMain(MainKind.Gui, 0))
        {
            _logger.LogError("Failed to set main process in shared array, another process is likely running");
            CloseListener();
            DeleteGuarded(socketPath);
            DeleteGuarded(tokenPath);
            throw new SingleProcessLockException();
        }

        // The slot is ours, so no other main is alive to own what an earlier one left.
        foreach (var leftover in _syncFile.LeftoverServerFiles(pid))
        {
            _logger.LogDebug("Removing {File}, left by a main process that is gone", leftover);
            DeleteGuarded(leftover);
        }

        _logger.LogInformation("Started CLI socket {Socket}", socketPath);
        return Task.CompletedTask;
    }

    private static CliServerUnavailable Unavailable(AbsolutePath socketPath, Exception cause)
    {
        var message = cause is ArgumentOutOfRangeException
            ? $"SilverModManager cannot open its command socket: {socketPath} is longer than a socket path may be (108 bytes). Set a shorter SyncFile path in the settings."
            : $"SilverModManager cannot create its command socket and access token in {socketPath.Parent}: {cause.Message}. Check that the folder exists and that you can write to it.";
        return new CliServerUnavailable(message, cause);
    }

    /// <summary>
    /// The socket is owner-only whatever its folder allows, but another user who can write to the folder can plant
    /// names in it, which stops the server from starting.
    /// </summary>
    private void WarnIfDirectoryIsShared(AbsolutePath socketPath)
    {
        var directory = socketPath.Parent.GetFullPath();
        var shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                     | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if (Directory.Exists(directory) && (File.GetUnixFileMode(directory) & shared) != 0)
            _logger.LogWarning("The folder {Directory} holding the CLI socket is open to other users", directory);
    }

    private void DeleteGuarded(AbsolutePath file)
    {
        try
        {
            File.Delete(file.GetFullPath());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not delete {File}", file);
        }
    }

    private void CloseListener()
    {
        try
        {
            _listener?.Dispose();
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            _logger.LogDebug(e, "The CLI socket was already closed");
        }
    }

    private void AcceptLoop(Socket listener)
    {
        while (_started && !_cancellationTokenSource.IsCancellationRequested)
        {
            Socket found;
            try
            {
                found = listener.Accept();
            }
            catch (Exception ex) when (_cancellationTokenSource.IsCancellationRequested || ex is ObjectDisposedException)
            {
                _logger.LogInformation("CLI socket was stopped, stopping");
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Got an exception while accepting a client connection");
                Thread.Sleep(100);
                continue;
            }

            Serializer serializer;
            NetworkStream stream;
            try
            {
                stream = new NetworkStream(found, ownsSocket: true);
                stream.WriteTimeout = 5000;
                serializer = new Serializer(stream, _renderableDefinitions);

                // Written here, not by the handler: the client decides whether the main is alive from these two frames.
                serializer.Send(_build.ToHello());
                serializer.Send(new ProgramArgumentsRequest());
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                _logger.LogInformation(e, "A client went away before it was greeted");
                found.Dispose();
                continue;
            }

            // Logged before the hand-off: the handler disposes the connection when it is done. An exception here has no
            // catcher and ends the process.
            _logger.LogInformation("Accepted a client");

            var id = Guid.NewGuid();
            var task = Task.Run(() => HandleClientAsync(id, stream, serializer), CancellationToken.None);
            _ = _runningClients.GetOrAdd(id, (task, stream));
            if (task.IsCompleted) _runningClients.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Handle a client connection that has been greeted and asked what it wants
    /// </summary>
    private async Task HandleClientAsync(Guid id, NetworkStream client, Serializer serializer)
    {
        try
        {
            using var firstRead = CancellationTokenSource.CreateLinkedTokenSource(Token);
            firstRead.CancelAfter(_firstReadTimeout);
            var reply = await serializer.ReceiveAsync(firstRead.Token);
            var renderer = ProxiedRenderer.Over(serializer);

            // Before anything runs: the token is the only thing that tells a process of this user from any other.
            if (reply is ProgramArgumentsResponse or LaunchRequest && !ServerToken.Matches(_token, PresentedToken(reply)))
            {
                await RefuseAsync(serializer, renderer, reply);
                return;
            }

            switch (reply)
            {
                case ProgramArgumentsResponse arguments:
                    var exitCode = await _configurator.RunAsync(arguments.Arguments ?? [], renderer, Token);
                    await TrySendAsync(serializer, new CommandExited { ExitCode = exitCode });
                    break;
                case LaunchRequest launch:
                    await RunForwardedLaunchAsync(serializer, launch);
                    break;
                default:
                    _logger.LogWarning("Dropping a client that answered with {Message}", reply?.GetType().Name ?? "nothing");
                    break;
            }
        }
        catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException or InvalidDataException or MemoryPackSerializationException or ArgumentOutOfRangeException or OperationCanceledException)
        {
            // A client that checks the greeting and walks away (a different build) never answers the question.
            // A frame that is not a message (or names an impossible size), or a peer that stays silent, ends the connection and nothing runs.
            _logger.LogInformation(e, "A client went away, timed out, or sent something that is not a request");
        }
        finally
        {
            client.Dispose();
            _runningClients.Remove(id, out _);
        }
    }

    private static string? PresentedToken(IMessage? message) => message switch
    {
        ProgramArgumentsResponse arguments => arguments.Token,
        LaunchRequest launch => launch.Token,
        _ => null,
    };

    private async Task RefuseAsync(Serializer serializer, IRenderer renderer, IMessage? request)
    {
        _logger.LogWarning("Refusing a {Message} that did not present the access token", request?.GetType().Name);
        if (request is LaunchRequest)
        {
            await TrySendAsync(serializer, new LaunchDeclined { Reason = "the launch did not present this SilverModManager's access token" });
            return;
        }

        await renderer.TextLine("SilverModManager refused this command: it did not present this window's access token. Close SilverModManager, start it again and run the command again.");
        await TrySendAsync(serializer, new CommandExited { ExitCode = CliErrors.RefusalExitCode });
    }

    /// <summary>
    /// Runs a game launch for a <c>run</c> process: asks the handler, tells the client whether it was taken, and
    /// reports how it ended. A stop request, a client that goes away and the server shutting down all stop the launch.
    /// </summary>
    private async Task RunForwardedLaunchAsync(Serializer serializer, LaunchRequest request)
    {
        var handler = _serviceProvider.GetService<IForwardedLaunchHandler>();
        if (handler is null)
        {
            await TrySendAsync(serializer, new LaunchDeclined { Reason = "this SilverModManager cannot run a game launch" });
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        void RequestStop()
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The launch is over and so is anything left to stop.
            }
        }

        // The client says stop with a message, and a client that vanished (killed, or its session ended) has nobody
        // left to wait for the game, so both end the launch.
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (await serializer.ReceiveAsync(stop.Token) is LaunchStop)
                    {
                        _logger.LogInformation("The client of a forwarded launch asked to stop it");
                        RequestStop();
                    }
                }
            }
            catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException or InvalidDataException or MemoryPackSerializationException or OperationCanceledException)
            {
                _logger.LogInformation("The client of a forwarded launch is gone");
                RequestStop();
            }
        }, CancellationToken.None);

        ForwardedLaunchAdmission admission;
        try
        {
            admission = await handler.AdmitAsync(new ForwardedLaunch(request.LoadoutName, request.Game, request.Command, request.Environment, request.WorkingDirectory, request.ClientPid));
        }
        catch (Exception e)
        {
            _logger.LogFailure(e, "Deciding whether to run a forwarded launch failed");
            await TrySendAsync(serializer, new LaunchDeclined { Reason = CliErrors.Describe(e, _serviceProvider.GetRequiredService<IFileSystem>()) });
            return;
        }

        if (admission.DeclineReason is { } reason)
        {
            await TrySendAsync(serializer, new LaunchDeclined { Reason = reason });
            return;
        }

        await TrySendAsync(serializer, new LaunchAccepted());

        ForwardedLaunchExit exit;
        try
        {
            exit = await admission.RunAsync(stop.Token);
        }
        catch (Exception e)
        {
            _logger.LogFailure(e, "A forwarded launch failed");
            exit = new ForwardedLaunchExit(CliErrors.ExitCode(e), CliErrors.Describe(e, _serviceProvider.GetRequiredService<IFileSystem>()));
        }

        await TrySendAsync(serializer, new LaunchExited { ExitCode = exit.ExitCode, Message = exit.Message });
    }

    private async Task TrySendAsync(Serializer serializer, IMessage message)
    {
        try
        {
            await serializer.SendAsync(message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            _logger.LogInformation(e, "Could not send {Message}: the client is gone", message.GetType().Name);
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started) return;

        try
        {
            // Ditch this value and don't wait on it because it otherwise blocks the shutdown even when *no-one* is
            // waiting on the token
            _ = _cancellationTokenSource.CancelAsync();

            CloseListener();
            RemoveOwnFiles();

            var running = _runningClients.Values.ToArray();
            try
            {
                await Task.WhenAll(running.Select(r => r.Task)).WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                foreach (var (_, stream) in running) stream.Dispose();
                throw;
            }
        }
        finally
        {
            _started = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        _cancellationTokenSource.Dispose();
        CloseListener();
        RemoveOwnFiles();
    }

    /// <summary>
    /// The socket first, so nothing connects once the token is gone.
    /// </summary>
    private void RemoveOwnFiles()
    {
        DeleteGuarded(_syncFile.SocketPathFor(Environment.ProcessId));
        DeleteGuarded(_syncFile.TokenPathFor(Environment.ProcessId));
    }
}
