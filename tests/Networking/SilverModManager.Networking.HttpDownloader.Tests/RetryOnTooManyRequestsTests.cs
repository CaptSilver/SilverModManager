using System.Net;
using FluentAssertions;
using Polly;
using SilverModManager.Abstractions.HttpDownloads;

namespace SilverModManager.Networking.HttpDownloader.Tests;

/// <summary>
/// A caller that does its own 429 handling flags its request so the shared client's retry does not multiply the
/// requests sent into a rate limit.
/// </summary>
public class RetryOnTooManyRequestsTests
{
    private static Outcome<HttpResponseMessage> TooManyRequests(bool flagged)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
        if (flagged) request.Options.Set(HttpRequestFlags.NoRetryOnTooManyRequests, true);
        return Outcome.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request });
    }

    [Fact]
    public void UnflaggedTooManyRequests_IsRetried()
        => Services.ShouldRetry(TooManyRequests(flagged: false)).Should().BeTrue();

    [Fact]
    public void FlaggedTooManyRequests_IsNotRetried()
        => Services.ShouldRetry(TooManyRequests(flagged: true)).Should().BeFalse();

    [Fact]
    public void FlaggedRequest_StillRetriesAServerError()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
        request.Options.Set(HttpRequestFlags.NoRetryOnTooManyRequests, true);
        var outcome = Outcome.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { RequestMessage = request });

        Services.ShouldRetry(outcome).Should().BeTrue();
    }
}
