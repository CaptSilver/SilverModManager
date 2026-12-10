using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;

namespace SilverModManager.Networking.NexusWebApi;

/// <summary>
/// One view of the Nexus Mods rate limit for REST and GraphQL alike. Responses feed it the <c>x-rl-*</c> budget
/// headers and any 429; requests ask it before going out.
/// </summary>
/// <remarks>
/// Requests are foreground unless sent inside <see cref="BackgroundScope"/>. Foreground requests (the account check,
/// download links, anything a user is waiting on) are never held back by the budget. Background requests (the update
/// check) are refused once the remaining budget is down to <see cref="Reserve"/>, so a burst of them cannot use up what
/// foreground requests need. A refused background request fails at once instead of waiting: its caller may be holding
/// a transaction open, and a wait inside the HTTP client counts against its timeout.
/// When Nexus sends no budget headers the limiter lets everything through.
/// </remarks>
public sealed class NexusRateLimiter
{
    /// <summary>Budget kept back for foreground requests.</summary>
    public const int Reserve = 50;

    /// <summary>The longest a foreground request waits to retry a 429; a longer wait is reported instead.</summary>
    public static readonly TimeSpan MaxForegroundWait = TimeSpan.FromSeconds(10);

    // Used when a 429 states neither Retry-After nor a reset time.
    private static readonly TimeSpan FallbackPause = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxPause = TimeSpan.FromHours(24);

    private readonly TimeProvider _time;
    private readonly ILogger<NexusRateLimiter> _logger;
    private readonly AsyncLocal<bool> _background = new();

    // One lock for all of it: the budget, its reset and the pauses must be read as a consistent set.
    private readonly object _lock = new();
    private int? _remaining;
    private DateTimeOffset _resetAt;
    private int _backgroundInFlight;
    private readonly Dictionary<string, DateTimeOffset> _pausedUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the limiter.</summary>
    public NexusRateLimiter(TimeProvider time, ILogger<NexusRateLimiter> logger)
    {
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Marks the requests made in the current async flow as background until the scope is disposed.
    /// </summary>
    public IDisposable BackgroundScope()
    {
        var previous = _background.Value;
        _background.Value = true;
        return new Scope(_background, previous);
    }

    /// <summary>
    /// True while a background request would be refused: the budget is down to the reserve, or any host asked to be left alone.
    /// A pause on the users host (an account check that was limited) counts too, although it does not hold back API-host
    /// requests: when Nexus is limiting this account at all, the update check is the traffic to give up.
    /// </summary>
    public bool BackgroundBlocked
    {
        get
        {
            lock (_lock) return BackgroundWait(null, _time.GetUtcNow()) is not null;
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/> through <paramref name="send"/>, recording what the response says about the limit.
    /// A foreground request that gets a short 429 is sent once more after the stated delay, so <paramref name="send"/>
    /// must accept the same request twice.
    /// </summary>
    /// <exception cref="NexusRateLimitedException">A background request was refused to protect the foreground reserve.</exception>
    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken cancellationToken)
    {
        var host = request.RequestUri?.Authority ?? "";
        var background = _background.Value;
        if (background) AdmitBackground(host);

        try
        {
            var response = await send(request, cancellationToken);
            Observe(host, response);
            if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;

            var delay = PauseFor(response);
            Pause(host, delay);
            if (background || delay > MaxForegroundWait) return response;

            response.Dispose();
            _logger.LogInformation("Nexus Mods asked for {Delay} before the next request to {Host}; retrying once", delay, host);
            await Task.Delay(delay, _time, cancellationToken);

            var retry = await send(request, cancellationToken);
            Observe(host, retry);
            if (retry.StatusCode == HttpStatusCode.TooManyRequests) Pause(host, PauseFor(retry));
            return retry;
        }
        finally
        {
            if (background)
                lock (_lock) _backgroundInFlight--;
        }
    }

    /// <summary>How long to wait before the request that got <paramref name="response"/> can succeed.</summary>
    public TimeSpan RetryDelayOf(HttpResponseMessage response) => PauseFor(response);

    private void AdmitBackground(string host)
    {
        lock (_lock)
        {
            var wait = BackgroundWait(host, _time.GetUtcNow());
            if (wait is { } w)
            {
                _logger.LogTrace("Holding back a background request to {Host} for {Wait}", host, w);
                throw new NexusRateLimitedException(w);
            }

            _backgroundInFlight++;
        }
    }

    // How long until a background request to the host would be admitted; null when it would be. A null host means any host.
    private TimeSpan? BackgroundWait(string? host, DateTimeOffset now)
    {
        TimeSpan? wait = null;
        foreach (var (pausedHost, until) in _pausedUntil)
        {
            if (until <= now || (host is not null && !string.Equals(pausedHost, host, StringComparison.OrdinalIgnoreCase))) continue;
            wait = Longest(wait, until - now);
        }

        // Past the reset the figures are history, so behave as if the budget were unknown.
        if (_remaining is { } remaining && now < _resetAt && remaining - _backgroundInFlight <= Reserve)
            wait = Longest(wait, _resetAt - now);

        return wait;
    }

    private static TimeSpan Longest(TimeSpan? a, TimeSpan b) => a is { } x && x > b ? x : b;

    private void Pause(string host, TimeSpan delay)
    {
        if (delay > MaxPause) delay = MaxPause;
        var until = _time.GetUtcNow() + delay;
        lock (_lock)
        {
            if (!_pausedUntil.TryGetValue(host, out var existing) || existing < until)
                _pausedUntil[host] = until;
        }

        _logger.LogWarning("Nexus Mods rate limit hit on {Host}; holding background requests for {Delay}", host, delay);
    }

    // Retry-After wins; without it the budget's reset time; without that a minute.
    private TimeSpan PauseFor(HttpResponseMessage response)
    {
        var now = _time.GetUtcNow();
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter?.Date is { } date) return date <= now ? TimeSpan.Zero : date - now;

        var (_, reset) = ReadBudget(response);
        if (reset is { } at && at > now) return at - now;
        return FallbackPause;
    }

    private void Observe(string host, HttpResponseMessage response)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
        {
            var limits = response.Headers
                .Where(h => h.Key.StartsWith("x-rl", StringComparison.OrdinalIgnoreCase))
                .Select(h => $"{h.Key}={string.Join(",", h.Value)}");
            _logger.LogTrace("Nexus response from {Host}: {Status}; {Limits}", host, (int)response.StatusCode, string.Join(" ", limits));
        }

        var now = _time.GetUtcNow();
        var (remaining, reset) = ReadBudget(response);
        if (remaining is not { } left) return;

        lock (_lock)
        {
            var windowOpen = _remaining is not null && now < _resetAt;
            if (!windowOpen || (reset is { } r && r > _resetAt))
            {
                _remaining = left;
                _resetAt = reset ?? now + FallbackPause;
            }
            else if (reset is null || reset == _resetAt)
            {
                // Responses can arrive out of order; within one window the budget only goes down.
                _remaining = Math.Min(_remaining ?? left, left);
            }
            // A reset earlier than the one on record belongs to a window that has already rolled over.
        }
    }

    // Nexus counts a daily and an hourly budget; the larger remaining figure is the one the app reports and uses.
    private static (int? Remaining, DateTimeOffset? Reset) ReadBudget(HttpResponseMessage response)
    {
        int? remaining = null;
        DateTimeOffset? reset = null;
        foreach (var bucket in new[] { "daily", "hourly" })
        {
            if (!TryReadInt(response, $"x-rl-{bucket}-remaining", out var value) || value < 0) continue;
            if (remaining is { } best && best >= value) continue;

            remaining = value;
            reset = TryReadDate(response, $"x-rl-{bucket}-reset", out var at) ? at : null;
        }

        return (remaining, reset);
    }

    private static string? FirstValue(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static bool TryReadInt(HttpResponseMessage response, string name, out int value)
    {
        value = 0;
        return FirstValue(response, name) is { } text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadDate(HttpResponseMessage response, string name, out DateTimeOffset value)
    {
        value = default;
        return FirstValue(response, name) is { } text
               && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }

    private sealed class Scope(AsyncLocal<bool> flag, bool previous) : IDisposable
    {
        public void Dispose() => flag.Value = previous;
    }
}
