using FluentAssertions;
using Microsoft.Extensions.Logging;
using SilverModManager.Backend.Jobs;
using SilverModManager.Backend.Tests.Jobs.TestInfrastructure;
using SilverModManager.Jobs.Tests;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Backend.Tests.Jobs.Unit;

public class JobDisposalTests : AJobsTest
{
    private sealed class AsyncDisposableJob(
        Action<IJobContext<AsyncDisposableJob>>? body = null,
        Exception? disposeError = null,
        bool supportsPausing = false)
        : IJobDefinitionWithStart<AsyncDisposableJob, string>, IAsyncDisposable
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool SupportsPausing => supportsPausing;

        public async ValueTask<string> StartAsync(IJobContext<AsyncDisposableJob> context)
        {
            await context.YieldAsync();
            body?.Invoke(context);
            return "ok";
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            if (disposeError is not null) throw disposeError;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyncDisposableJob : IJobDefinitionWithStart<SyncDisposableJob, string>, IDisposable
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public async ValueTask<string> StartAsync(IJobContext<SyncDisposableJob> context)
        {
            await context.YieldAsync();
            return "ok";
        }

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class CapturingLogger : ILogger<JobMonitor>
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            lock (Entries) Entries.Add((logLevel, exception));
        }
    }

    [Fact]
    public async Task CompletedAsyncDisposableJob_IsDisposedOnce()
    {
        var job = new AsyncDisposableJob();
        var task = JobMonitor.Begin<AsyncDisposableJob, string>(job);

        var result = await task;

        result.Should().Be("ok");
        job.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task CompletedDisposableJob_IsDisposedOnce()
    {
        var job = new SyncDisposableJob();
        var task = JobMonitor.Begin<SyncDisposableJob, string>(job);

        var result = await task;

        result.Should().Be("ok");
        job.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task FailedJob_IsDisposed()
    {
        var job = new AsyncDisposableJob(body: _ => throw new InvalidOperationException("boom"));
        var task = JobMonitor.Begin<AsyncDisposableJob, string>(job);

        var act = async () => await task;

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        job.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task CancelledJob_IsDisposed()
    {
        using var ready = new ManualResetEventSlim();
        var job = new AsyncDisposableJob(body: ctx =>
        {
            ready.Set();
            ctx.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            ctx.CancellationToken.ThrowIfCancellationRequested();
        });
        var task = JobMonitor.Begin<AsyncDisposableJob, string>(job);
        ready.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).Should().BeTrue();

        JobMonitor.Cancel(task);

        var act = async () => await task;
        await act.Should().ThrowAsync<OperationCanceledException>();
        job.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task PausedJob_IsNotDisposedUntilResumedAndCompleted()
    {
        using var allowPause = new ManualResetEventSlim();
        using var resumed = new ManualResetEventSlim();
        var firstRun = true;
        var job = new AsyncDisposableJob(
            body: ctx =>
            {
                if (firstRun)
                {
                    firstRun = false;
                    allowPause.Wait(ctx.CancellationToken);
                    ctx.YieldAsync().GetAwaiter().GetResult();
                }
                else
                {
                    resumed.Set();
                }
            },
            supportsPausing: true);

        var task = JobMonitor.Begin<AsyncDisposableJob, string>(job);
        JobMonitor.Pause(task);
        allowPause.Set();
        await SynchronizationHelpers.WaitForJobState(task.Job, JobStatus.Paused, TimeSpan.FromSeconds(30));

        job.DisposeCount.Should().Be(0, "a paused job will resume and must not be disposed yet");

        JobMonitor.Resume(task);
        resumed.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken).Should().BeTrue();
        var result = await task;

        result.Should().Be("ok");
        job.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task ThrowingDispose_IsLoggedAndDoesNotFailTheJob()
    {
        var log = new CapturingLogger();
        using var monitor = new JobMonitor(log);
        var disposeBoom = new IOException("disk busy");
        var job = new AsyncDisposableJob(disposeError: disposeBoom);

        var result = await monitor.Begin<AsyncDisposableJob, string>(job);

        result.Should().Be("ok");
        job.DisposeCount.Should().Be(1);
        log.Entries.Should().ContainSingle(e => e.Exception == disposeBoom);
    }

    [Fact]
    public async Task CancelledWhilePaused_DisposesTheJob()
    {
        using var allowPause = new ManualResetEventSlim();
        var job = new AsyncDisposableJob(
            body: ctx =>
            {
                allowPause.Wait(ctx.CancellationToken);
                ctx.YieldAsync().GetAwaiter().GetResult();
            },
            supportsPausing: true);

        var task = JobMonitor.Begin<AsyncDisposableJob, string>(job);
        JobMonitor.Pause(task);
        allowPause.Set();
        await SynchronizationHelpers.WaitForJobState(task.Job, JobStatus.Paused, TimeSpan.FromSeconds(30));

        JobMonitor.Cancel(task);
        var act = async () => await task;
        await act.Should().ThrowAsync<OperationCanceledException>();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (job.DisposeCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        job.DisposeCount.Should().Be(1);
        JobMonitor.Find(task.Job.Id).Should().BeNull();
    }
}
