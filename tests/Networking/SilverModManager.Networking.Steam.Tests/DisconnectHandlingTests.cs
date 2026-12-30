using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SilverModManager.Abstractions.Steam;
using SilverModManager.Abstractions.Steam.Values;
using SilverModManager.Networking.Steam.Exceptions;
using SteamKit2;
using Xunit;

namespace SilverModManager.Networking.Steam.Tests;

public class DisconnectHandlingTests
{
    private static Session CreateSession(Session.ISteamConnection? connection = null) =>
        new(NullLogger<Session>.Instance, Substitute.For<IAuthInterventionHandler>(), Substitute.For<IAuthStorage>(), connection);

    [Fact]
    public void ADisconnectAfterLogonClearsLoggedOnStateWithoutRecordingALoginFailure()
    {
        var session = CreateSession();
        session.HandleLogon(EResult.OK, EResult.OK);

        session.HandleDisconnect(userInitiated: false);

        session.IsLoggedOn.Should().BeFalse();
        session.LoginFailure.Should().BeNull();
    }

    [Fact]
    public async Task ADisconnectWhileWaitingToConnectFailsTheWaiterInsteadOfHanging()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var connectTask = session.Connect(cts.Token);
        await connection.WaitUntilWaitingAsync(cts.Token);

        connection.Enqueue(() => session.HandleDisconnect(userInitiated: false));

        (await FluentActions.Awaiting(() => connectTask).Should().ThrowAsync<SteamLoginException>())
            .Which.Message.Should().Contain("Steam");
        session.IsLoggedOn.Should().BeFalse();
        connection.PumpCount.Should().Be(1);
    }

    [Fact]
    public async Task AUserInitiatedDisconnectWhileWaitingToConnectFailsTheWaiter()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var connectTask = session.Connect(cts.Token);
        await connection.WaitUntilWaitingAsync(cts.Token);

        connection.Enqueue(() => session.HandleDisconnect(userInitiated: true));

        await FluentActions.Awaiting(() => connectTask).Should().ThrowAsync<SteamLoginException>();
        session.IsLoggedOn.Should().BeFalse();
        connection.PumpCount.Should().Be(1);
    }

    [Fact]
    public void ADisconnectDoesNotOverwriteAnEarlierLoginFailure()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        session.HandleLogon(EResult.AccessDenied, EResult.OK);
        var originalFailure = session.LoginFailure;

        session.HandleDisconnect(userInitiated: true);

        session.LoginFailure.Should().BeSameAs(originalFailure);
        session.IsLoggedOn.Should().BeFalse();
    }

    [Fact]
    public async Task AnIdleDisconnectDetectedOnTheClientClearsLogonAndReconnects()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        connection.OnConnect = () =>
        {
            connection.IsConnected = true;
            connection.Enqueue(() => session.HandleLogon(EResult.OK, EResult.OK));
        };

        await session.Connect(cts.Token);
        session.IsLoggedOn.Should().BeTrue();
        connection.ConnectCount.Should().Be(1);

        // Connection drops while idle with no callback pump running: flags stay true until the client state is checked.
        connection.IsConnected = false;
        var secondConnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.OnConnect = () =>
        {
            connection.IsConnected = true;
            secondConnectStarted.TrySetResult();
        };

        var reconnectTask = session.Connect(cts.Token);
        await secondConnectStarted.Task.WaitAsync(cts.Token);

        connection.ConnectCount.Should().Be(2);
        session.IsLoggedOn.Should().BeFalse();
        reconnectTask.IsCompleted.Should().BeFalse();

        connection.Enqueue(() => session.HandleLogon(EResult.OK, EResult.OK));
        await reconnectTask.WaitAsync(cts.Token);

        session.IsLoggedOn.Should().BeTrue();
    }

    [Fact]
    public async Task AStaleQueuedDisconnectFromAnIdleDropDoesNotFailTheNextReconnect()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var logons = 0;

        connection.OnConnect = () =>
        {
            connection.IsConnected = true;
            connection.Enqueue(() =>
            {
                logons++;
                session.HandleLogon(EResult.OK, EResult.OK);
            });
        };

        await session.Connect(cts.Token);

        // While idle, SteamKit drops the connection and queues a DisconnectedCallback that nobody pumps yet.
        connection.IsConnected = false;
        connection.Enqueue(() => session.HandleDisconnect(userInitiated: false));

        await session.Connect(cts.Token);

        logons.Should().Be(2);
        session.IsLoggedOn.Should().BeTrue();
        session.LoginFailure.Should().BeNull();
        connection.ConnectCount.Should().Be(2);
    }

    [Fact]
    public async Task AHealthyConnectedSessionDoesNotReconnectOnSubsequentConnectCalls()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        connection.OnConnect = () =>
        {
            connection.IsConnected = true;
            connection.Enqueue(() => session.HandleLogon(EResult.OK, EResult.OK));
        };

        await session.Connect(TestContext.Current.CancellationToken);
        await session.Connect(TestContext.Current.CancellationToken);

        connection.ConnectCount.Should().Be(1);
        session.IsLoggedOn.Should().BeTrue();
    }

    [Fact]
    public async Task ARetryAfterAFailedConnectClearsThePreviousFailureAndSucceeds()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        connection.OnConnect = () => connection.Enqueue(() => session.HandleDisconnect(userInitiated: false));
        await FluentActions.Awaiting(() => session.Connect(cts.Token)).Should().ThrowAsync<SteamLoginException>();

        connection.OnConnect = () =>
        {
            connection.IsConnected = true;
            connection.Enqueue(() => session.HandleLogon(EResult.OK, EResult.OK));
        };

        await session.Connect(cts.Token);

        session.IsLoggedOn.Should().BeTrue();
        session.LoginFailure.Should().BeNull();
        connection.ConnectCount.Should().Be(2);
    }

    [Fact]
    public async Task GetManifestRequestCodeAsyncForwardsCancellationTokenToConnect()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var callerCts = new CancellationTokenSource();

        var task = session.GetManifestRequestCodeAsync(AppId.From(1), DepotId.From(2), ManifestId.From(3), "public", callerCts.Token);
        await connection.WaitUntilWaitingAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        callerCts.Cancel();

        var thrown = await FluentActions.Awaiting(() => task.WaitAsync(TimeSpan.FromMilliseconds(300)))
            .Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.CancellationToken.Should().Be(callerCts.Token);
    }

    [Fact]
    public async Task GetDepotKeyForwardsCancellationTokenToConnect()
    {
        var connection = new FakeSteamConnection();
        var session = CreateSession(connection);
        using var callerCts = new CancellationTokenSource();

        var task = session.GetDepotKey(AppId.From(1), DepotId.From(2), callerCts.Token);
        await connection.WaitUntilWaitingAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        callerCts.Cancel();

        var thrown = await FluentActions.Awaiting(() => task.WaitAsync(TimeSpan.FromMilliseconds(300)))
            .Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.CancellationToken.Should().Be(callerCts.Token);
    }

    private sealed class FakeSteamConnection : Session.ISteamConnection
    {
        private readonly object _gate = new();
        private readonly Queue<Action> _callbacks = new();
        private TaskCompletionSource<Action>? _waiter;
        private TaskCompletionSource _waitingSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsConnected { get; set; }
        public int ConnectCount { get; private set; }
        public int PumpCount { get; private set; }
        public Action? OnConnect { get; set; }

        public void Connect()
        {
            ConnectCount++;
            OnConnect?.Invoke();
        }

        public void Disconnect() => IsConnected = false;

        public void DrainCallbacks()
        {
            lock (_gate)
            {
                _callbacks.Clear();
            }
        }

        public void Enqueue(Action callback)
        {
            TaskCompletionSource<Action>? waiter = null;
            lock (_gate)
            {
                if (_waiter is not null)
                {
                    waiter = _waiter;
                    _waiter = null;
                }
                else
                {
                    _callbacks.Enqueue(callback);
                }
            }

            waiter?.TrySetResult(callback);
        }

        public Task WaitUntilWaitingAsync(CancellationToken cancellationToken)
        {
            Task signal;
            lock (_gate)
            {
                signal = _waitingSignal.Task;
            }

            return signal.WaitAsync(cancellationToken);
        }

        public async Task RunWaitCallbackAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Action? next = null;
            TaskCompletionSource<Action>? pendingWaiter = null;
            TaskCompletionSource? signal = null;

            lock (_gate)
            {
                PumpCount++;
                if (_callbacks.Count > 0)
                {
                    next = _callbacks.Dequeue();
                }
                else
                {
                    pendingWaiter = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiter = pendingWaiter;
                    signal = _waitingSignal;
                }
            }

            if (next is null && pendingWaiter is not null)
            {
                signal?.TrySetResult();
                using var registration = cancellationToken.Register(() =>
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_waiter, pendingWaiter))
                        {
                            _waiter = null;
                            _waitingSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        }
                    }

                    pendingWaiter.TrySetCanceled(cancellationToken);
                });

                next = await pendingWaiter.Task;
                lock (_gate)
                {
                    if (_waiter is null)
                        _waitingSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            next?.Invoke();
        }
    }
}
