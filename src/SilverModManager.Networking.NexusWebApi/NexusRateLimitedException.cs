using System.Net;
using SilverModManager.Networking.HttpDownloader;

namespace SilverModManager.Networking.NexusWebApi;

/// <summary>
/// Nexus Mods is limiting requests, or the app is holding background requests back so that foreground ones keep
/// their share. It is an <see cref="HttpRequestException"/> with status 429, so the places that already treat a failed
/// Nexus request as "could not ask" handle it unchanged.
/// </summary>
public sealed class NexusRateLimitedException : HttpRequestException, IRetryAfter
{
    /// <summary>Creates the exception; <paramref name="retryAfter"/> is capped at <see cref="NexusRateLimiter.MaxForegroundWait"/>.</summary>
    public NexusRateLimitedException(TimeSpan retryAfter)
        : base("Nexus Mods is limiting requests right now. Try again in a little while.", null, HttpStatusCode.TooManyRequests)
    {
        // A download retry sleeps for this long, and the real reset can be an hour away.
        RetryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(retryAfter.Ticks, NexusRateLimiter.MaxForegroundWait.Ticks));
    }

    /// <inheritdoc />
    public TimeSpan RetryAfter { get; }
}
