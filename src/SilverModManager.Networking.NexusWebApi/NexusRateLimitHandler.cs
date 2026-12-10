namespace SilverModManager.Networking.NexusWebApi;

/// <summary>
/// Sends the GraphQL client's requests through the shared <see cref="NexusRateLimiter"/>. The handler is transient;
/// everything it needs to remember lives in the limiter.
/// </summary>
internal sealed class NexusRateLimitHandler(NexusRateLimiter limiter) : DelegatingHandler
{
    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // The limiter may send a foreground request twice, and content that streams its body can be written only once.
        // Buffering is a no-op for content that already holds its bytes.
        if (request.Content is { } content)
            await content.LoadIntoBufferAsync(cancellationToken);

        return await limiter.SendAsync(request, base.SendAsync, cancellationToken);
    }
}
