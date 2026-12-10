using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SilverModManager.UI.Sdk;

/// <summary>
/// Times named pieces of UI-thread work and remembers the slow ones, so a stall report can name the slowest
/// recent item instead of only saying that the thread was late.
/// </summary>
/// <remarks>
/// Everything is gated on the Trace level of the logger given to <see cref="Configure"/>, which is read on each
/// measurement. The level comes from the Developer tools "Minimum logging level" setting and only changes after a
/// restart. With Trace off, <see cref="Measure"/> returns an inert struct: no clock read, no allocation.
/// A running scope is also entered as a <see cref="UiOperation"/>, so the first stall line can name work that has
/// not finished yet.
/// </remarks>
public static class UiTiming
{
    private const int Capacity = 64;

    private static readonly Lock Gate = new();
    private static readonly Item[] Items = new Item[Capacity];
    private static int _next;
    private static volatile ILogger? _logger;

    /// <summary>Work shorter than this is not recorded; most UI callbacks are far under it and would only add noise.</summary>
    internal static TimeSpan Threshold { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Sets the logger whose Trace level switches timing on. Call once at startup.</summary>
    public static void Configure(ILogger logger) => _logger = logger;

    /// <summary>True when timing is configured and Trace is currently enabled.</summary>
    public static bool Enabled => _logger is { } logger && logger.IsEnabled(LogLevel.Trace);

    /// <summary>
    /// Starts timing <paramref name="kind"/> (optionally for <paramref name="subject"/>, usually a view-model type);
    /// dispose the result when the work ends. The name is only built if the work turns out slow.
    /// </summary>
    public static TimingScope Measure(string kind, Type? subject = null)
    {
        if (!Enabled) return default;
        var name = subject is null ? kind : $"{kind} {subject.Name}";
        return new TimingScope(name, Stopwatch.GetTimestamp(), UiOperation.Enter(name));
    }

    /// <summary>
    /// Logs a point in time, such as the first show of the window. These spans contain the other items, so they are
    /// never offered by <see cref="Slowest"/>, where they would hide the work they are made of.
    /// </summary>
    public static void Milestone(string name, TimeSpan sinceStart)
    {
        if (_logger is { } logger && logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("UI milestone {Name} reached {Duration} ms after construction", name, (long)sinceStart.TotalMilliseconds);
    }

    /// <summary>Records work that was timed by other means, such as the span between two events.</summary>
    public static void Record(string name, TimeSpan duration)
    {
        if (_logger is not { } logger || !logger.IsEnabled(LogLevel.Trace) || duration < Threshold) return;

        lock (Gate)
        {
            Items[_next] = new Item(name, duration, Stopwatch.GetTimestamp());
            _next = (_next + 1) % Capacity;
        }

        logger.LogTrace("UI work {Name} took {Duration} ms", name, (long)duration.TotalMilliseconds);
    }

    /// <summary>The longest item recorded within the last <paramref name="window"/>, or null if there is none.</summary>
    public static (string Name, TimeSpan Duration)? Slowest(TimeSpan window)
    {
        var now = Stopwatch.GetTimestamp();
        (string Name, TimeSpan Duration)? best = null;
        lock (Gate)
        {
            foreach (var item in Items)
            {
                if (item.Name is null || Stopwatch.GetElapsedTime(item.EndedAt, now) > window) continue;
                if (best is null || item.Duration > best.Value.Duration) best = (item.Name, item.Duration);
            }
        }

        return best;
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            Array.Clear(Items);
            _next = 0;
        }

        _logger = null;
        Threshold = TimeSpan.FromMilliseconds(50);
    }

    private readonly record struct Item(string? Name, TimeSpan Duration, long EndedAt);

    /// <summary>Ends a measurement started by <see cref="Measure"/>.</summary>
    public readonly struct TimingScope : IDisposable
    {
        private readonly string? _name;
        private readonly long _start;
        private readonly IDisposable? _operation;

        internal TimingScope(string name, long start, IDisposable operation)
        {
            _name = name;
            _start = start;
            _operation = operation;
        }

        public void Dispose()
        {
            if (_name is null) return;
            _operation?.Dispose();
            var elapsed = Stopwatch.GetElapsedTime(_start);
            if (elapsed < Threshold) return;
            Record(_name, elapsed);
        }
    }
}
