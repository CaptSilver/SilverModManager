using Microsoft.Extensions.DependencyInjection;
using SilverModManager.ProxyConsole.Messages;
using SilverModManager.Sdk.ProxyConsole;

namespace SilverModManager.ProxyConsole;

/// <summary>
/// Forwards commands from the duplexStream to the console. .Start() must be called to start forwarding.
/// </summary>
public class ClientRendererAdaptor
{
    private readonly Stream _stream;
    private readonly Task _task;
    private readonly IRenderer _renderer;
    private readonly Serializer _serializer;
    private readonly string[] _args;
    private readonly string? _token;

    /// <summary>
    /// Constructs and adapter and starts forwarding commands from the duplexStream to the console. Arguments are
    /// to be passed to the main process, they can be provided via the args parameter.
    /// </summary>
    /// <param name="duplexStream"></param>
    /// <param name="renderer"></param>
    /// <param name="provider"></param>
    /// <param name="args"></param>
    /// <param name="token">The access token the main process wants with the arguments.</param>
    public ClientRendererAdaptor(Stream duplexStream, IRenderer renderer, IServiceProvider provider, string[]? args = null, string? token = null)
    {
        _stream = duplexStream;
        _renderer = renderer;
        _serializer = new Serializer(duplexStream, provider.GetRequiredService<IEnumerable<IRenderableDefinition>>());
        // Before the read loop starts: its first message is the question these answer.
        _args = args ?? Array.Empty<string>();
        _token = token;
        _task = Task.Run(ForwardCommands);
    }

    /// <summary>
    /// The task that is forwarding commands from the duplexStream to the console.
    /// </summary>
    public Task RunningTask => _task;

    /// <summary>
    /// The exit code the main process reported for the verb, or null if it never said (it closed the connection,
    /// or it is a build that does not send one).
    /// </summary>
    public int? ExitCode { get; private set; }

    private async Task ForwardCommands()
    {
        while(true)
        {
            try
            {
                var msg = await _serializer.ReceiveAsync();

                switch (msg)
                {
                    case Render renderable:
                        await _renderer.RenderAsync(renderable.Renderable);
                        break;
                    case Clear:
                        await _renderer.ClearAsync();
                        break;
                    case CommandExited exited:
                        ExitCode = exited.ExitCode;
                        return;
                    case ProgramArgumentsRequest:
                        await _serializer.SendAsync(new ProgramArgumentsResponse()
                        {
                            Arguments = _args,
                            Token = _token,
                        });
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(msg));

                }
            }
            catch (EndOfStreamException)
            {
                break;
            }
        }
    }
}
