using System.Collections.ObjectModel;
using FluentAssertions;
using NSubstitute;
using SilverModManager.App.UI.Diagnostics;
using SilverModManager.Sdk.Jobs;
using SilverModManager.UI.Sdk;

namespace SilverModManager.UI.Tests;

[Collection("UiOperation")]
public class UiStallWatchdogTests
{
    private static StallFingerprint FakeSample() => new(TimeSpan.Zero, true, TimeSpan.Zero, 0, 8, 0, 0, null, null);

    private static UiStallWatchdog Create(Func<Task> probe, List<StallFingerprint> stalls)
        => new(probe, FakeSample, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50), stall => { lock (stalls) stalls.Add(stall); }, _ => { });

    [Fact]
    public async Task LateProbe_ReportsOneStallWithItsFingerprint()
    {
        var stalls = new List<StallFingerprint>();
        var gate = new TaskCompletionSource();
        var first = true;
        using var watchdog = Create(() =>
        {
            if (!first) return Task.CompletedTask;
            first = false;
            return gate.Task;
        }, stalls);
        watchdog.Start();
        // Hold the gate open until the first stall is reported, then a further 300 ms, so the second report's
        // lateness is at least threshold + 300 ms however late the loop thread started.
        await WaitForStalls(stalls, 1);
        await Task.Delay(300);
        gate.SetResult();
        await WaitForStalls(stalls, 2);

        lock (stalls)
        {
            stalls.Should().HaveCount(2);
            stalls[0].StillPending.Should().BeTrue();
            stalls[0].Late.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50));
            stalls[1].StillPending.Should().BeFalse();
            stalls[1].Late.Should().BeGreaterThan(TimeSpan.FromMilliseconds(250));
        }
    }

    [Fact]
    public async Task ProbeThatNeverReturns_IsLoggedWhileItIsStillPending()
    {
        var stalls = new List<StallFingerprint>();
        using var watchdog = Create(() => new TaskCompletionSource().Task, stalls);
        watchdog.Start();
        await WaitForStalls(stalls, 1);

        lock (stalls) stalls.Should().ContainSingle().Which.StillPending.Should().BeTrue();
    }

    [Fact]
    public async Task ProbeThatNeverReturns_IsStillLogged_WhenTheLoopThreadWasStarvedBeforePosting()
    {
        // A loop thread that gets no CPU for a while (a loaded machine) posts its probe late; the report
        // follows the post by the threshold, however late the post was.
        var stalls = new List<StallFingerprint>();
        var first = true;
        using var watchdog = Create(() =>
        {
            if (first)
            {
                first = false;
                Thread.Sleep(400);
            }
            return new TaskCompletionSource().Task;
        }, stalls);
        watchdog.Start();
        await WaitForStalls(stalls, 1);

        lock (stalls) stalls.Should().ContainSingle().Which.StillPending.Should().BeTrue();
    }

    /// <summary>Waits for the watchdog thread to report, not for a guessed time: how soon it runs depends on machine load.</summary>
    private static Task WaitForStalls(List<StallFingerprint> stalls, int count)
        => WaitUntil(() => { lock (stalls) return stalls.Count >= count; });

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (condition()) return;
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task PromptProbes_ReportNothing()
    {
        var stalls = new List<StallFingerprint>();
        using var watchdog = Create(() => Task.CompletedTask, stalls);
        watchdog.Start();
        await Task.Delay(300);

        lock (stalls) stalls.Should().BeEmpty();
    }

    [Fact]
    public void Dispose_StopsTheThread()
    {
        var watchdog = Create(() => new TaskCompletionSource().Task, []);
        watchdog.Start();
        var thread = watchdog.LoopThread;
        watchdog.Dispose();

        thread.Join(TimeSpan.FromSeconds(2)).Should().BeTrue();
    }

    [Fact]
    public void Dispose_CalledTwice_DoesNotThrow()
    {
        var neverStarted = Create(() => Task.CompletedTask, []);
        neverStarted.Dispose();
        FluentActions.Invoking(neverStarted.Dispose).Should().NotThrow();

        var started = Create(() => new TaskCompletionSource().Task, []);
        started.Start();
        started.Dispose();
        FluentActions.Invoking(started.Dispose).Should().NotThrow();
    }

    [Fact]
    public async Task SamplerThatThrows_ReportsTheErrorAndKeepsWatching()
    {
        var errors = new List<Exception>();
        var stalls = new List<StallFingerprint>();
        var probes = 0;
        var calls = 0;
        using var watchdog = new UiStallWatchdog(
            () => Interlocked.Increment(ref probes) <= 2 ? new TaskCompletionSource().Task : Task.CompletedTask,
            () => Interlocked.Increment(ref calls) == 1 ? throw new ArgumentException("collection changed") : FakeSample(),
            TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50),
            stall => { lock (stalls) stalls.Add(stall); },
            ex => { lock (errors) errors.Add(ex); });
        watchdog.Start();
        await WaitUntil(() =>
        {
            lock (errors) lock (stalls) return errors.Count >= 1 && stalls.Count >= 1;
        });

        watchdog.LoopThread.IsAlive.Should().BeTrue();
        lock (errors) errors.Should().ContainSingle().Which.Should().BeOfType<ArgumentException>();
        lock (stalls) stalls.Should().NotBeEmpty();
    }

    [Fact]
    public void StallDuringASuspendedCommand_ReportsTheOperationWithItsAge()
    {
        var jobs = Substitute.For<IJobMonitor>();
        jobs.Jobs.Returns(new ReadOnlyObservableCollection<IJob>(new ObservableCollection<IJob>()));

        using (UiOperation.Enter("SuspendedCommand"))
        {
            Thread.Sleep(100);
            var fingerprint = UiStallWatchdog.SampleNow(TimeSpan.Zero, 0, jobs);

            fingerprint.UiOperation.Should().Be("SuspendedCommand");
            fingerprint.UiOperationAge.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100));
        }
    }

    [Fact]
    public void OutOfOrderScopeEnds_DoNotBringBackAnEndedOperation()
    {
        var x = UiOperation.Enter("X");
        var y = UiOperation.Enter("Y");
        x.Dispose();
        y.Dispose();

        UiOperation.Current?.Name.Should().NotBe("X");
        UiOperation.Current?.Name.Should().NotBe("Y");
    }

    [Fact]
    public void OutOfOrderScopeEnds_DoNotGrowTheChain()
    {
        for (var i = 0; i < 50; i++)
        {
            var x = UiOperation.Enter("X");
            var y = UiOperation.Enter("Y");
            x.Dispose();
            y.Dispose();
        }

        UiOperation.ChainLength.Should().Be(0);
        UiOperation.Current.Should().BeNull();
    }

    [Fact]
    public void StartAfterDispose_DoesNothing()
    {
        var watchdog = Create(() => Task.CompletedTask, []);
        watchdog.Dispose();

        FluentActions.Invoking(watchdog.Start).Should().NotThrow();
        watchdog.LoopThread.ThreadState.Should().HaveFlag(ThreadState.Unstarted);
    }

    [Fact]
    public void SampleNow_IncludesTheSlowestRecentTimedItem()
    {
        var jobs = Substitute.For<IJobMonitor>();
        jobs.Jobs.Returns(new ReadOnlyObservableCollection<IJob>(new ObservableCollection<IJob>()));
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger>();
        logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace).Returns(true);
        UiTiming.Reset();
        UiTiming.Configure(logger);
        try
        {
            UiTiming.Record("view LoadoutLeftMenuViewModel", TimeSpan.FromMilliseconds(900));
            UiTiming.Record("activate LoadoutLeftMenu", TimeSpan.FromMilliseconds(120));

            var fingerprint = UiStallWatchdog.SampleNow(TimeSpan.Zero, 0, jobs);

            fingerprint.SlowestWork.Should().Be("view LoadoutLeftMenuViewModel");
            fingerprint.SlowestWorkDuration.Should().Be(TimeSpan.FromMilliseconds(900));
        }
        finally
        {
            UiTiming.Reset();
        }
    }

    [Fact]
    public void SampleNow_NamesOnlyWorkThatEndedAfterTheProbeWasPosted()
    {
        var jobs = Substitute.For<IJobMonitor>();
        jobs.Jobs.Returns(new ReadOnlyObservableCollection<IJob>(new ObservableCollection<IJob>()));
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger>();
        logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace).Returns(true);
        UiTiming.Reset();
        UiTiming.Configure(logger);
        try
        {
            UiTiming.Record("finished before the stall", TimeSpan.FromMilliseconds(900));
            Thread.Sleep(30);
            var postedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            UiTiming.Record("inside the stall", TimeSpan.FromMilliseconds(120));

            var fingerprint = UiStallWatchdog.SampleNow(TimeSpan.Zero, 0, jobs, postedAt);

            fingerprint.SlowestWork.Should().Be("inside the stall");
        }
        finally
        {
            UiTiming.Reset();
        }
    }

    [Fact]
    public void StallLine_NamesTheSlowestTimedItem()
    {
        var lines = new List<string>();
        var logger = new LineLogger(lines);
        var stall = FakeSample() with { Late = TimeSpan.FromSeconds(4), SlowestWork = "view LoadoutLeftMenuViewModel", SlowestWorkDuration = TimeSpan.FromMilliseconds(900) };

        UiStallWatchdog.Log(logger, stall);

        lines.Should().ContainSingle().Which.Should().Contain("view LoadoutLeftMenuViewModel").And.Contain("900");
    }

    [Fact]
    public void StallLine_SaysNoneWhenNothingWasTimed()
    {
        var lines = new List<string>();

        UiStallWatchdog.Log(new LineLogger(lines), FakeSample());

        lines.Should().ContainSingle().Which.Should().Contain("slowest timed work none");
    }

    private sealed class LineLogger(List<string> lines) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => lines.Add(formatter(state, exception));
    }

    [Fact]
    public void SampleNow_CountsOnlyRunningJobs()
    {
        var running = Substitute.For<IJob>();
        running.Status.Returns(JobStatus.Running);
        var done = Substitute.For<IJob>();
        done.Status.Returns(JobStatus.Completed);
        var jobs = Substitute.For<IJobMonitor>();
        jobs.Jobs.Returns(new ReadOnlyObservableCollection<IJob>(new ObservableCollection<IJob> { running, done, running }));

        UiStallWatchdog.SampleNow(TimeSpan.Zero, 0, jobs).RunningJobs.Should().Be(2);
    }
}
