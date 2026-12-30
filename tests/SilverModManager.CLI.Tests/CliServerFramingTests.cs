using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Cli;
using SilverModManager.ProxyConsole;
using SilverModManager.ProxyConsole.Messages;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Settings;
using SilverModManager.SingleProcess;
using SilverModManager.SingleProcess.Tests;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// How <see cref="CliServer"/> handles malformed frames, oversized length prefixes, silent peers, and shutdown cancellation.
/// </summary>
public sealed class CliServerFramingTests : IAsyncLifetime
{
    private const int TimeoutMs = 30_000;

    private readonly string _directory = TestScratch.CreateSocketDirectory();
    private readonly List<IDisposable> _peers = [];
    private readonly ConcurrentQueue<(LogLevel Level, Exception? Exception, string Message)> _logs = new();
    private CliServer? _server;
    private SyncFile? _syncFile;
    private ServiceProvider? _services;

    private static TaskCompletionSource<bool>? _verbEntered;
    private static TaskCompletionSource<bool>? _verbRelease;

    public static class FramingVerbs
    {
        [Verb("framing-ok", "Succeeds immediately")]
        public static Task<int> Ok([Injected] IRenderer renderer) => Task.FromResult(0);

        [Verb("framing-stuck", "Blocks ignoring cancellation until released by the test")]
        public static async Task<int> Stuck([Injected] IRenderer renderer)
        {
            _verbEntered?.TrySetResult(true);
            if (_verbRelease is not null) await _verbRelease.Task;
            return 0;
        }
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _verbRelease?.TrySetResult(true);
        foreach (var peer in _peers) peer.Dispose();

        if (_server is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _server.StopAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Avoid hanging test teardown if a failing test left a blocked handler.
            }

            _server.Dispose();
        }

        if (_services is not null) await _services.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private async Task StartServerAsync(TimeSpan? firstReadTimeout = null)
    {
        _services = new ServiceCollection()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton<IFileSystem>(FileSystem.Shared)
            .AddDefaultRenderers()
            .AddVerb(() => FramingVerbs.Ok)
            .AddVerb(() => FramingVerbs.Stuck)
            .AddSingleton<CommandLineConfigurator>()
            .BuildServiceProvider();

        var syncPath = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "test.sync"));
        _syncFile = new SyncFile(NullLogger<SyncFile>.Instance, syncPath);
        _server = new CliServer(
            new RecordingLogger<CliServer>(_logs),
            _services.GetRequiredService<CommandLineConfigurator>(),
            Substitute.For<ISettingsManager>(),
            _syncFile,
            _services,
            firstReadTimeout: firstReadTimeout);
        await _server.StartCliServerAsync();
    }

    private async Task<(NetworkStream Stream, Serializer Serializer)> ConnectGreetedAsync()
    {
        var socket = FakeMain.ConnectRaw(_syncFile!.SocketPathFor(Environment.ProcessId));
        var stream = new NetworkStream(socket, ownsSocket: true);
        _peers.Add(stream);
        var serializer = new Serializer(stream, _services!.GetRequiredService<IEnumerable<IRenderableDefinition>>());
        (await serializer.ReceiveAsync()).Should().BeOfType<VersionHello>();
        (await serializer.ReceiveAsync()).Should().BeOfType<ProgramArgumentsRequest>();
        return (stream, serializer);
    }

    private static async Task WaitForPeerCloseAsync(NetworkStream stream, TimeSpan timeout)
    {
        var buffer = new byte[16];
        using var cts = new CancellationTokenSource(timeout);
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cts.Token);
            if (read == 0) return;
        }
    }

    private async Task AssertHealthyClientStillRunsVerbAsync()
    {
        var client = new CliClient(
            NullLogger<CliClient>.Instance,
            new SyncFile(NullLogger<SyncFile>.Instance, FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "test.sync"))),
            _services!);
        var exitCode = await client.ExecuteCommand(["framing-ok"], new Spectre.Console.Testing.TestConsole());
        exitCode.Should().Be(0);
    }

    [Theory(Timeout = TimeoutMs)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x7FFFFFF0u)]
    [InlineData(0x02000000u)]
    public async Task OversizedFrameHeader_IsRefusedWithInvalidDataException_AndServerStaysHealthy(uint claimedSize)
    {
        var unobserved = new ConcurrentBag<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            unobserved.Add(args.Exception);
            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await StartServerAsync();
            var (stream, _) = await ConnectGreetedAsync();

            var ct = TestContext.Current.CancellationToken;
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, claimedSize);
            await stream.WriteAsync(header, ct);
            await stream.FlushAsync(ct);

            // Server must reject immediately without waiting for claimedSize bytes or renting a huge buffer.
            await WaitForPeerCloseAsync(stream, TimeSpan.FromSeconds(3));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            _logs.Should().Contain(e => e.Exception is InvalidDataException,
                "an oversized frame header should be refused with InvalidDataException and logged cleanly");
            unobserved.Should().NotContain(e => e.ToString().Contains(nameof(CliServer)) || e.ToString().Contains(nameof(Serializer)));

            await AssertHealthyClientStillRunsVerbAsync();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task GarbagePayload_IsRefusedWithoutUnobservedFault_AndServerStaysHealthy()
    {
        var unobserved = new ConcurrentBag<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            unobserved.Add(args.Exception);
            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await StartServerAsync();
            var (stream, _) = await ConnectGreetedAsync();

            var ct = TestContext.Current.CancellationToken;
            // 0x7F is an unknown MemoryPack union tag (0xFF is NullObject and decodes to null).
            var frame = new byte[] { 8, 0, 0, 0, 0x7F, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 };
            await stream.WriteAsync(frame, ct);
            await stream.FlushAsync(ct);

            await WaitForPeerCloseAsync(stream, TimeSpan.FromSeconds(3));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            _logs.Should().Contain(e => e.Exception is MemoryPack.MemoryPackSerializationException);
            unobserved.Should().NotContain(e => e.ToString().Contains(nameof(CliServer)) || e.ToString().Contains(nameof(Serializer)));

            await AssertHealthyClientStillRunsVerbAsync();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task SilentPeer_DoesNotBlockStopAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await StartServerAsync();
        var (stream, _) = await ConnectGreetedAsync();

        // Peer stays silent while the server stops.
        await _server!.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), ct);
        await WaitForPeerCloseAsync(stream, TimeSpan.FromSeconds(3));
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task SilentPeer_IsClosedAfterFirstReadTimeout()
    {
        await StartServerAsync(firstReadTimeout: TimeSpan.FromMilliseconds(200));
        var (stream, _) = await ConnectGreetedAsync();

        await WaitForPeerCloseAsync(stream, TimeSpan.FromSeconds(3));
        _logs.Should().Contain(e => e.Exception is OperationCanceledException);

        await AssertHealthyClientStillRunsVerbAsync();
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task StopAsync_HonorsCancellationToken_WhenClientDoesNotFinish()
    {
        var ct = TestContext.Current.CancellationToken;
        _verbEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _verbRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await StartServerAsync();
        var client = new CliClient(
            NullLogger<CliClient>.Instance,
            new SyncFile(NullLogger<SyncFile>.Instance, FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "test.sync"))),
            _services!);

        var verbTask = Task.Run(() => client.ExecuteCommand(["framing-stuck"], new Spectre.Console.Testing.TestConsole()), ct);
        await _verbEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var act = () => _server!.StopAsync(stopCts.Token).WaitAsync(TimeSpan.FromSeconds(3), ct);
        await act.Should().ThrowAsync<OperationCanceledException>();

        _verbRelease.TrySetResult(true);
        await verbTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private sealed class RecordingLogger<T>(ConcurrentQueue<(LogLevel Level, Exception? Exception, string Message)> entries) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue((logLevel, exception, formatter(state, exception)));
        }
    }
}
