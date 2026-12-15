using System.Net.Sockets;
using System.Reflection;
using System.Text;
using FluentAssertions;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Cli;
using SilverModManager.CLI.Types;
using SilverModManager.ProxyConsole;
using SilverModManager.ProxyConsole.Messages;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.SingleProcess.Tests;

/// <summary>
/// What the CLI server runs for a connection, and for whom: nothing unless the connection presents the token the main
/// process wrote next to its socket. A real <see cref="CliServer"/> with a verb that counts how often it ran.
/// </summary>
public sealed class ServerAccessTests : IAsyncLifetime
{
    private const int TimeoutMs = 120_000;

    private static int _runs;

    private readonly string _directory = TestScratch.CreateSocketDirectory();
    private readonly CountingHandler _handler = new();
    private SyncFile _syncFile = null!;
    private CliServer _server = null!;
    private ServiceProvider _services = null!;

    private AbsolutePath SyncPath => FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "test.sync"));

    private string ServerToken => File.ReadAllText(_syncFile.TokenPathFor(Environment.ProcessId).GetFullPath());

    public static Task<int> CountedVerb()
    {
        Interlocked.Increment(ref _runs);
        return Task.FromResult(0);
    }

    public async ValueTask InitializeAsync()
    {
        Interlocked.Exchange(ref _runs, 0);
        _syncFile = new SyncFile(NullLogger<SyncFile>.Instance, SyncPath);
        _services = new ServiceCollection()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton<IFileSystem>(FileSystem.Shared)
            .AddSingleton<IForwardedLaunchHandler>(_handler)
            .AddDefaultRenderers()
            .BuildServiceProvider();
        var verb = new VerbDefinition("counted", "", typeof(ServerAccessTests).GetMethod(nameof(CountedVerb))!, []);
        _server = new CliServer(NullLogger<CliServer>.Instance, new CommandLineConfigurator(_services, [verb], []), Substitute.For<ISettingsManager>(), _syncFile, _services);
        await _server.StartCliServerAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync(CancellationToken.None);
        _server.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private Serializer SerializerOver(Stream stream) => new(stream, _services.GetRequiredService<IEnumerable<IRenderableDefinition>>());

    private async Task<(NetworkStream Stream, Serializer Serializer)> ConnectGreeted()
    {
        var stream = new NetworkStream(FakeMain.ConnectRaw(_syncFile.SocketPathFor(Environment.ProcessId)), ownsSocket: true);
        var serializer = SerializerOver(stream);
        (await serializer.ReceiveAsync()).Should().BeOfType<VersionHello>();
        (await serializer.ReceiveAsync()).Should().BeOfType<ProgramArgumentsRequest>();
        return (stream, serializer);
    }

    /// <summary>Everything the server sends until it closes the connection.</summary>
    private static async Task<List<IMessage?>> ReadUntilClosed(Serializer serializer)
    {
        var messages = new List<IMessage?>();
        try
        {
            while (true) messages.Add(await serializer.ReceiveAsync());
        }
        catch (Exception e) when (e is EndOfStreamException or IOException)
        {
            return messages;
        }
    }

    private static ProgramArgumentsResponse CountedArguments(string? token) => new() { Arguments = ["counted"], Token = token };

    private static LaunchRequest Launch(string token) => new()
    {
        Token = token,
        LoadoutName = "My Loadout",
        Command = ["game.exe"],
        Environment = new Dictionary<string, string>(),
    };

    [Fact(Timeout = TimeoutMs)]
    public async Task AVerbWithoutTheToken_IsRefusedInWords_AndDoesNotRun()
    {
        var (stream, serializer) = await ConnectGreeted();
        await using var _ = stream;

        await serializer.SendAsync(CountedArguments(null));
        var replies = await ReadUntilClosed(serializer);

        replies.OfType<Render>().Select(r => ((Text)r.Renderable).Template).Should().ContainSingle()
            .Which.Should().Contain("refused this command").And.Contain("access token");
        replies.OfType<CommandExited>().Should().ContainSingle().Which.ExitCode.Should().Be(CliErrors.RefusalExitCode);
        _runs.Should().Be(0);
    }

    [Theory(Timeout = TimeoutMs)]
    [InlineData("")]
    [InlineData("not the token")]
    [InlineData("first63")]
    [InlineData("plusone")]
    public async Task AVerbWithAWrongToken_DoesNotRun(string kind)
    {
        var token = ServerToken;
        var wrong = kind switch
        {
            "first63" => token[..63],
            "plusone" => token + "0",
            _ => kind,
        };
        var (stream, serializer) = await ConnectGreeted();
        await using var _ = stream;

        await serializer.SendAsync(CountedArguments(wrong));
        var replies = await ReadUntilClosed(serializer);

        replies.OfType<CommandExited>().Should().ContainSingle().Which.ExitCode.Should().Be(CliErrors.RefusalExitCode);
        _runs.Should().Be(0);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AVerbWithTheToken_Runs()
    {
        var (stream, serializer) = await ConnectGreeted();
        await using (stream)
        {
            await serializer.SendAsync(CountedArguments(ServerToken));
            (await ReadUntilClosed(serializer)).OfType<CommandExited>().Should().ContainSingle().Which.ExitCode.Should().Be(0);
        }

        _runs.Should().Be(1);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AVerbRunThroughTheClient_Runs()
    {
        var client = new CliClient(NullLogger<CliClient>.Instance, new SyncFile(NullLogger<SyncFile>.Instance, SyncPath), _services);

        var result = await client.ExecuteCommand(["counted"], new SilentRenderer(), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        _runs.Should().Be(1);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task NoFirstMessageWithoutTheToken_RunsAVerbOrALaunch()
    {
        var samples = new Dictionary<Type, IMessage>
        {
            [typeof(ProgramArgumentsRequest)] = new ProgramArgumentsRequest(),
            [typeof(ProgramArgumentsResponse)] = CountedArguments(null),
            [typeof(Render)] = new Render { Renderable = new Text { Template = "x" } },
            [typeof(Clear)] = new Clear(),
            [typeof(LaunchRequest)] = Launch(""),
            [typeof(LaunchDeclined)] = new LaunchDeclined { Reason = "x" },
            [typeof(LaunchAccepted)] = new LaunchAccepted(),
            [typeof(LaunchExited)] = new LaunchExited { ExitCode = 0 },
            [typeof(LaunchStop)] = new LaunchStop(),
            [typeof(CommandExited)] = new CommandExited { ExitCode = 0 },
            [typeof(VersionHello)] = new VersionHello { Version = "1" },
            [typeof(Acknowledge)] = new Acknowledge(),
        };
        var unionTypes = typeof(IMessage).GetCustomAttributes<MemoryPackUnionAttribute>().Select(a => a.Type);
        unionTypes.Should().BeSubsetOf(samples.Keys, "a new message type needs a sample here to show it cannot run anything without the token");

        foreach (var sample in samples.Values)
        {
            var (stream, serializer) = await ConnectGreeted();
            await using var _ = stream;
            await serializer.SendAsync(sample);
            await ReadUntilClosed(serializer);
        }

        _runs.Should().Be(0);
        _handler.Admissions.Should().Be(0);

        // The same two requests with the token do run, so the zeros above come from the check.
        var token = ServerToken;
        foreach (IMessage allowed in new IMessage[] { CountedArguments(token), Launch(token) })
        {
            var (stream, serializer) = await ConnectGreeted();
            await using var _ = stream;
            await serializer.SendAsync(allowed);
            await ReadUntilClosed(serializer);
        }

        _runs.Should().Be(1);
        _handler.Admissions.Should().Be(1);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AGarbageFirstFrame_RunsNothing_AndTheNextClientIsStillGreeted()
    {
        var frames = new[]
        {
            // A body that is not a message.
            [8, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF],
            // A header that names a negative size.
            new byte[] { 0xFF, 0xFF, 0xFF, 0xFF },
        };
        foreach (var frame in frames)
        {
            var (stream, serializer) = await ConnectGreeted();
            await using (stream)
            {
                await stream.WriteAsync(frame);
                await ReadUntilClosed(serializer);
            }
        }

        var (last, _) = await ConnectGreeted();
        await last.DisposeAsync();
        _runs.Should().Be(0);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheClientReadsTheTokenOfTheMainItFinds()
    {
        var client = new CliClient(NullLogger<CliClient>.Instance, new SyncFile(NullLogger<SyncFile>.Instance, SyncPath), _services);
        (await client.ExecuteCommand(["counted"], new SilentRenderer(), CancellationToken.None)).ExitCode.Should().Be(0);

        // A main that was restarted has a new token; a long-lived client has to read it again, not remember the first.
        await _server.StopAsync(CancellationToken.None);
        _server.Dispose();
        var second = new CliServer(NullLogger<CliServer>.Instance, new CommandLineConfigurator(_services, [new VerbDefinition("counted", "", typeof(ServerAccessTests).GetMethod(nameof(CountedVerb))!, [])], []), Substitute.For<ISettingsManager>(), _syncFile, _services);
        _syncFile.ReleaseMain().Should().BeTrue();
        await second.StartCliServerAsync();
        try
        {
            (await client.ExecuteCommand(["counted"], new SilentRenderer(), CancellationToken.None)).ExitCode.Should().Be(0);
        }
        finally
        {
            await second.StopAsync(CancellationToken.None);
            second.Dispose();
        }

        _runs.Should().Be(2);
    }

    [Fact(Timeout = TimeoutMs)]
    public void TheSocketIsReachableByTheOwnerOnly()
    {
        File.GetUnixFileMode(_syncFile.SocketPathFor(Environment.ProcessId).GetFullPath()).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task StoppingTheServer_RemovesItsSocketAndToken()
    {
        var socket = _syncFile.SocketPathFor(Environment.ProcessId).GetFullPath();
        var token = _syncFile.TokenPathFor(Environment.ProcessId).GetFullPath();
        File.Exists(socket).Should().BeTrue();
        File.Exists(token).Should().BeTrue();

        await _server.StopAsync(CancellationToken.None);

        File.Exists(socket).Should().BeFalse();
        File.Exists(token).Should().BeFalse();
    }

    private sealed class SilentRenderer : IRenderer
    {
        public ValueTask RenderAsync(IRenderable renderable) => ValueTask.CompletedTask;

        public ValueTask ClearAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingHandler : IForwardedLaunchHandler
    {
        private int _admissions;

        public int Admissions => Volatile.Read(ref _admissions);

        public Task<ForwardedLaunchAdmission> AdmitAsync(ForwardedLaunch launch)
        {
            Interlocked.Increment(ref _admissions);
            return Task.FromResult(ForwardedLaunchAdmission.Accepted(_ => Task.FromResult(new ForwardedLaunchExit(0))));
        }
    }
}

public sealed class ServerTokenTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("abc", null)]
    [InlineData(null, "abc")]
    [InlineData("abc", "ab")]
    [InlineData("abc", "abcd")]
    [InlineData("abc", "abd")]
    public void Matches_IsFalseForAMissingShorterLongerOrDifferentToken(string? expected, string? given)
    {
        ServerToken.Matches(expected, given).Should().BeFalse();
    }

    [Fact]
    public void Matches_IsTrueForTheSameToken()
    {
        ServerToken.Matches("abc", "abc").Should().BeTrue();
    }
}
