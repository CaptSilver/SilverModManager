using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using SilverModManager.ProxyConsole;
using SilverModManager.ProxyConsole.Messages;
using SilverModManager.Sdk.ProxyConsole;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.SingleProcess.Exceptions;
using Spectre.Console;

namespace SilverModManager.SingleProcess;

/// <summary>
/// Client helper for connecting to a CliServer and executing commands
/// </summary>
public class CliClient(
    ILogger<CliClient> logger,
    SyncFile syncFile,
    IServiceProvider provider,
    AppBuild? build = null,
    TimeSpan? greetingTimeout = null,
    TimeSpan? connectTimeout = null)
{
    private static readonly TimeSpan DefaultGreetingTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly AppBuild _build = build ?? AppBuild.Current;
    private readonly TimeSpan _greetingTimeout = greetingTimeout ?? DefaultGreetingTimeout;
    private readonly TimeSpan _connectTimeout = connectTimeout ?? DefaultConnectTimeout;

    /// <summary>
    /// Starts the client process, connecting to the main process and running the console response loop. Returns the
    /// exit code the verb finished with in the main process, or <see cref="ConnectionLostExitCode"/> if the main
    /// process closed the connection before the command finished.
    /// </summary>
    public async Task<int> ExecuteCommand(string[] args, IAnsiConsole? console = null)
    {
        var target = console ?? AnsiConsole.Console;
        var result = await ExecuteCommandCoreAsync(args, new SpectreRenderer(target), CancellationToken.None);
        if (result.ExitCode is { } exitCode) return exitCode;

        target.WriteLine("SilverModManager closed the connection before the command finished.");
        return ConnectionLostExitCode;
    }

    /// <summary>
    /// Runs a command in the main process, rendering its output to <paramref name="renderer"/>. Unlike the terminal
    /// overload, a connection that closes before the verb ends is reported as a result with no exit code rather than
    /// printing an error and returning a failure exit code, and <paramref name="token"/> abandons the wait (the command
    /// may still be running in the main process).
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled before the command ended.</exception>
    public Task<CommandResult> ExecuteCommand(string[] args, IRenderer renderer, CancellationToken token) =>
        ExecuteCommandCoreAsync(args, renderer, token);

    private async Task<CommandResult> ExecuteCommandCoreAsync(string[] args, IRenderer renderer, CancellationToken token)
    {
        var pid = 0;
        try
        {
            (int Pid, NetworkStream Stream) opened;
            try
            {
                opened = await OpenAsync(_connectTimeout, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new MainProcessNotAccepting(ConnectTimeoutMessage(_connectTimeout));
            }

            pid = opened.Pid;
            await using var stream = opened.Stream;

            logger.LogDebug("Connected to main process {ProcessId}", pid);
            await CheckGreetingAsync(new Serializer(stream, provider.GetRequiredService<IEnumerable<IRenderableDefinition>>()), token);

            // After the greeting: a build mismatch is reported first, and nothing is sent without a token.
            var accessToken = ServerToken.Read(syncFile.TokenPathFor(pid)) ?? throw new MainProcessTokenMissing();
            return await RunTillCloseAsync(new ConsoleSettings
            {
                Arguments = args,
                Renderer = renderer,
                Token = accessToken,
            }, stream, token);
        }
        catch (SocketException)
        {
            logger.LogWarning("Failed to connect to main process {ProcessId}", pid);
            throw;
        }
    }

    /// <summary>
    /// Finds the main process in the sync file and connects to its socket within <paramref name="connectTimeout"/>.
    /// </summary>
    /// <exception cref="NoMainProcessStarted">The slot names no live process.</exception>
    /// <exception cref="HeadlessMainRunning">The main is headless and serves no socket.</exception>
    /// <exception cref="VersionMismatch">The main publishes a TCP port, so it is a build from before the socket.</exception>
    /// <exception cref="OperationCanceledException">The connect timeout passed with the caller's token not cancelled.</exception>
    private async Task<(int Pid, NetworkStream Stream)> OpenAsync(TimeSpan connectTimeout, CancellationToken token)
    {
        var (process, kind, port) = syncFile.GetSyncInfo();
        if (process is null) throw new NoMainProcessStarted();

        // A headless main has no server to connect to, and starting another main would
        // fight it for the game and the database.
        if (kind != MainKind.Gui) throw new HeadlessMainRunning(kind, process.Id);

        // A build from before the socket listens on that port; nothing is sent to it.
        if (port != 0) throw new VersionMismatch($"The running SilverModManager is an older version than this command ({_build.Version}). {Remedy}");

        logger.LogInformation("Found main process {ProcessId}", process.Id);
        var socket = await ServerSocket.ConnectAsync(syncFile.SocketPathFor(process.Id), connectTimeout, token);
        return (process.Id, new NetworkStream(socket, ownsSocket: true));
    }

    private static string ConnectTimeoutMessage(TimeSpan timeout)
    {
        var seconds = (int)Math.Ceiling(timeout.TotalSeconds);
        return $"SilverModManager is running but did not accept the connection within {seconds} s. It may be busy. Try again in a moment.";
    }

    /// <summary>
    /// Connects to the main process and reads its greeting, which is all it takes to know that it is alive. No command is
    /// sent, so the main does no work for it.
    /// </summary>
    /// <exception cref="VersionMismatch">The main process answered, but as another build.</exception>
    /// <exception cref="MainProcessSilent">The main process did not answer within the greeting timeout.</exception>
    public async Task ProbeAsync()
    {
        NetworkStream opened;
        try
        {
            (_, opened) = await OpenAsync(_greetingTimeout, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            throw new MainProcessSilent(MainProcessSilentMessage);
        }

        await using var stream = opened;
        await CheckGreetingAsync(new Serializer(stream, provider.GetRequiredService<IEnumerable<IRenderableDefinition>>()), CancellationToken.None);
    }

    /// <summary>
    /// Asks the main process to run a game launch and waits for it to end. <paramref name="stop"/> asks the main
    /// process to end the game; the outcome then comes back as usual, with the exit code of a stopped launch.
    /// </summary>
    /// <remarks>
    /// Never throws for a main that cannot be asked: that is <see cref="ForwardedLaunchOutcome.Unavailable"/>, so the
    /// caller can refuse the launch in words rather than crash.
    /// </remarks>
    public async Task<ForwardedLaunchOutcome> ForwardLaunchAsync(ForwardedLaunch launch, CancellationToken stop)
    {
        var (process, kind, port) = syncFile.GetSyncInfo();
        if (process is null) throw new NoMainProcessStarted();
        if (kind != MainKind.Gui) throw new HeadlessMainRunning(kind, process.Id);
        if (port != 0) return new ForwardedLaunchOutcome.Unavailable($"the running SilverModManager is an older version than this launch ({_build.Version}). {Remedy}");

        var token = ServerToken.Read(syncFile.TokenPathFor(process.Id));
        if (token is null) return new ForwardedLaunchOutcome.Unavailable("the running SilverModManager left no access token");

        NetworkStream opened;
        try
        {
            // Not `stop`: a stop asked for early is still delivered to the launch once it is running.
            (_, opened) = await OpenAsync(_connectTimeout, CancellationToken.None);
        }
        catch (SocketException e)
        {
            logger.LogWarning(e, "Failed to connect to main process {ProcessId}", process.Id);
            return new ForwardedLaunchOutcome.Unavailable($"could not connect to the running SilverModManager ({e.Message})");
        }
        catch (OperationCanceledException)
        {
            return new ForwardedLaunchOutcome.Unavailable(ConnectTimeoutMessage(_connectTimeout));
        }

        using var stream = opened;
        var serializer = new Serializer(stream, provider.GetRequiredService<IEnumerable<IRenderableDefinition>>());
        var accepted = false;
        try
        {
            await CheckGreetingAsync(serializer, CancellationToken.None);
            if (await serializer.ReceiveAsync() is not ProgramArgumentsRequest)
                return new ForwardedLaunchOutcome.Unavailable("the running SilverModManager did not greet this client the way it expects");

            await serializer.SendAsync(new LaunchRequest
            {
                Token = token,
                LoadoutName = launch.LoadoutName,
                Game = launch.Game,
                Command = [..launch.Command],
                Environment = new Dictionary<string, string>(launch.Environment),
                WorkingDirectory = launch.WorkingDirectory,
                ClientPid = launch.ClientPid,
            });

            // The stop is sent from whichever thread cancels; the receive loop below only reads.
            using var stopRegistration = stop.Register(() => _ = SendStopAsync(serializer));

            while (true)
            {
                switch (await serializer.ReceiveAsync())
                {
                    case LaunchDeclined declined:
                        return new ForwardedLaunchOutcome.Declined(declined.Reason);
                    case LaunchAccepted:
                        accepted = true;
                        break;
                    case LaunchExited exited:
                        return new ForwardedLaunchOutcome.Exited(exited.ExitCode, exited.Message);
                    default:
                        return new ForwardedLaunchOutcome.Unavailable("the running SilverModManager answered a launch with something this client does not know");
                }
            }
        }
        catch (Exception e) when (e is VersionMismatch or MainProcessSilent)
        {
            return new ForwardedLaunchOutcome.Unavailable(e.Message);
        }
        catch (Exception e) when (e is EndOfStreamException or IOException or MemoryPack.MemoryPackSerializationException)
        {
            logger.LogWarning(e, "Lost the connection to main process {ProcessId} during a forwarded launch", process.Id);

            // Before the main process accepted, nothing ran: it may simply be a build that does not know the request.
            // After, the game may still be running with nobody to stop it.
            return accepted
                ? new ForwardedLaunchOutcome.Exited(ConnectionLostExitCode, "SilverModManager closed the connection before the game ended; the game may still be running.")
                : new ForwardedLaunchOutcome.Unavailable("the running SilverModManager closed the connection without answering; it is probably an older build that cannot take a launch");
        }
    }

    private const int ConnectionLostExitCode = 125;

    private const string MainProcessSilentMessage = "The running SilverModManager did not say which version it is. It may be busy. Try again in a moment.";

    private const string Remedy = "Close the app and run the command again, or run the same version.";

    /// <summary>
    /// Reads the main process's greeting and refuses to go on unless it is the same build as this one. Nothing has
    /// been sent by then, so a refused command never reaches the main process.
    /// </summary>
    /// <exception cref="VersionMismatch">The main process is another build, or an older one that sends no greeting.</exception>
    /// <exception cref="MainProcessSilent">The main process said nothing within the greeting timeout.</exception>
    private async Task CheckGreetingAsync(Serializer serializer, CancellationToken token)
    {
        var receive = serializer.ReceiveAsync();
        IMessage? greeting;
        try
        {
            greeting = await receive.WaitAsync(_greetingTimeout, token);
        }
        catch (TimeoutException)
        {
            // The abandoned read ends with the connection; nobody is left to look at its failure.
            _ = receive.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            throw new MainProcessSilent(MainProcessSilentMessage);
        }

        switch (greeting)
        {
            case VersionHello hello when AppBuild.From(hello) == _build:
                return;
            case VersionHello hello:
                var running = AppBuild.From(hello);
                throw new VersionMismatch($"The running SilverModManager is {running.Describe(_build)} but this command is {_build.Describe(running)}. {Remedy}");
            default:
                // A build from before the greeting opens with its question straight away.
                throw new VersionMismatch($"The running SilverModManager is an older version than this command ({_build.Version}). {Remedy}");
        }
    }

    private async Task SendStopAsync(Serializer serializer)
    {
        try
        {
            await serializer.SendAsync(new LaunchStop());
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The connection is already gone; the main process stops the launch when it sees that.
            logger.LogDebug(e, "Could not send the stop request");
        }
    }

    private async Task<CommandResult> RunTillCloseAsync(ConsoleSettings proxy, NetworkStream stream, CancellationToken token)
    {
        try
        {
            var adaptor = new ClientRendererAdaptor(stream, proxy.Renderer, provider, proxy.Arguments, proxy.Token);

            // The adaptor has no token of its own; closing the stream under it is what ends its read loop.
            await using var abandon = token.Register(stream.Close);
            try
            {
                await adaptor.RunningTask;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            // Closing the stream can end the read loop quietly; that is still a cancellation, not a closed connection.
            if (adaptor.ExitCode is null) token.ThrowIfCancellationRequested();

            return new CommandResult(adaptor.ExitCode);
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "Client disconnected");
            return new CommandResult(null);
        }
    }
}
