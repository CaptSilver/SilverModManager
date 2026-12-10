using FluentAssertions;
using Microsoft.Extensions.Logging;
using SilverModManager.UI.Sdk;

namespace SilverModManager.UI.Tests;

[Collection("UiOperation")]
public class UiTimingTests : IDisposable
{
    private readonly CapturingLogger _logger = new();

    public UiTimingTests()
    {
        UiTiming.Reset();
        UiTiming.Threshold = TimeSpan.FromMilliseconds(20);
    }

    public void Dispose() => UiTiming.Reset();

    [Fact]
    public void SlowItem_IsRecordedAndLoggedWithItsName()
    {
        UiTiming.Configure(_logger);

        using (UiTiming.Measure("view", typeof(UiTimingTests))) Thread.Sleep(60);

        var slowest = UiTiming.Slowest(TimeSpan.FromMinutes(1));
        slowest.Should().NotBeNull();
        slowest!.Value.Name.Should().Be("view UiTimingTests");
        slowest.Value.Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(50));
        _logger.Lines.Should().ContainSingle().Which.Should().Contain("view UiTimingTests");
    }

    [Fact]
    public void FastItem_IsNotRecorded()
    {
        UiTiming.Configure(_logger);

        using (UiTiming.Measure("quick")) { }

        UiTiming.Slowest(TimeSpan.FromMinutes(1)).Should().BeNull();
        _logger.Lines.Should().BeEmpty();
    }

    [Fact]
    public void TraceDisabled_RecordsNothing()
    {
        _logger.TraceEnabled = false;
        UiTiming.Configure(_logger);

        using (UiTiming.Measure("slow")) Thread.Sleep(60);

        UiTiming.Slowest(TimeSpan.FromMinutes(1)).Should().BeNull();
        _logger.Lines.Should().BeEmpty();
    }

    [Fact]
    public void NotConfigured_RecordsNothing()
    {
        using (UiTiming.Measure("slow")) Thread.Sleep(60);

        UiTiming.Slowest(TimeSpan.FromMinutes(1)).Should().BeNull();
    }

    [Fact]
    public void TraceSwitchedOnLater_StartsRecording()
    {
        // The level is read on each measurement rather than cached, so timing follows whatever the logger reports.
        _logger.TraceEnabled = false;
        UiTiming.Configure(_logger);
        using (UiTiming.Measure("before")) Thread.Sleep(60);
        _logger.TraceEnabled = true;
        using (UiTiming.Measure("after")) Thread.Sleep(60);

        UiTiming.Slowest(TimeSpan.FromMinutes(1))!.Value.Name.Should().Be("after");
    }

    [Fact]
    public void Slowest_PicksTheLongestWithinTheWindow()
    {
        UiTiming.Configure(_logger);
        UiTiming.Record("short", TimeSpan.FromMilliseconds(30));
        UiTiming.Record("long", TimeSpan.FromMilliseconds(300));
        UiTiming.Record("medium", TimeSpan.FromMilliseconds(100));

        UiTiming.Slowest(TimeSpan.FromMinutes(1))!.Value.Name.Should().Be("long");
    }

    [Fact]
    public void Slowest_IgnoresItemsOlderThanTheWindow()
    {
        UiTiming.Configure(_logger);
        UiTiming.Record("old", TimeSpan.FromMilliseconds(300));
        Thread.Sleep(80);

        UiTiming.Slowest(TimeSpan.FromMilliseconds(30)).Should().BeNull();
    }

    [Fact]
    public void ManyItems_KeepOnlyTheMostRecent()
    {
        UiTiming.Configure(_logger);
        UiTiming.Record("first", TimeSpan.FromSeconds(5));
        for (var i = 0; i < 200; i++) UiTiming.Record("filler", TimeSpan.FromMilliseconds(30));

        UiTiming.Slowest(TimeSpan.FromMinutes(1))!.Value.Name.Should().Be("filler");
    }

    [Fact]
    public void Milestone_IsLoggedButNeverReportedAsSlowest()
    {
        UiTiming.Configure(_logger);

        UiTiming.Milestone("first show", TimeSpan.FromSeconds(4));

        UiTiming.Slowest(TimeSpan.FromMinutes(1)).Should().BeNull();
        _logger.Lines.Should().ContainSingle().Which.Should().Contain("first show");
    }

    [Fact]
    public void Milestone_TraceDisabled_LogsNothing()
    {
        _logger.TraceEnabled = false;
        UiTiming.Configure(_logger);

        UiTiming.Milestone("first show", TimeSpan.FromSeconds(4));

        _logger.Lines.Should().BeEmpty();
    }

    [Fact]
    public void RunningScope_IsVisibleAsTheCurrentUiOperation()
    {
        UiTiming.Configure(_logger);

        using (UiTiming.Measure("view", typeof(UiTimingTests)))
        {
            UiOperation.Current.Should().NotBeNull();
            UiOperation.Current!.Value.Name.Should().Be("view UiTimingTests");
        }

        UiOperation.Current.Should().BeNull();
    }

    [Fact]
    public void RunningScope_TraceDisabled_DoesNotEnterAUiOperation()
    {
        _logger.TraceEnabled = false;
        UiTiming.Configure(_logger);

        using (UiTiming.Measure("view", typeof(UiTimingTests)))
            UiOperation.Current.Should().BeNull();
    }

    [Fact]
    public void Disabled_MeasureDoesNotAllocate()
    {
        _logger.TraceEnabled = false;
        UiTiming.Configure(_logger);
        for (var i = 0; i < 100; i++) UiTiming.Measure("warm", typeof(UiTimingTests)).Dispose();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) UiTiming.Measure("cold", typeof(UiTimingTests)).Dispose();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.Should().Be(0);
    }

    private sealed class CapturingLogger : ILogger
    {
        public bool TraceEnabled { get; set; } = true;
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => TraceEnabled || logLevel > LogLevel.Trace;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
