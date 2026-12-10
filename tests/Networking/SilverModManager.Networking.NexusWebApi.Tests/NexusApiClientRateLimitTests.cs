using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.HttpDownloads;
using SilverModManager.Sdk.NexusModsApi;

namespace SilverModManager.Networking.NexusWebApi.Tests;

/// <summary>
/// The REST client's side of the rate limit: a 429 is a rate-limit failure, the request is flagged so the shared
/// client's own retry leaves it alone, and a resend after the wait is a fresh message.
/// </summary>
public class NexusApiClientRateLimitTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly List<HttpRequestMessage> _seen = [];

    private NexusApiClient ClientAnswering(Func<int, HttpResponseMessage> answer)
    {
        var factory = Substitute.For<IHttpMessageFactory>();
        factory.Create(Arg.Any<HttpMethod>(), Arg.Any<Uri>())
            .Returns(call => ValueTask.FromResult(new HttpRequestMessage(call.Arg<HttpMethod>(), call.Arg<Uri>())));

        var handler = Substitute.ForPartsOf<MockHttpMessageHandler>();
        handler.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _seen.Add(call.Arg<HttpRequestMessage>());
                return Task.FromResult(answer(_seen.Count));
            });

        var limiter = new NexusRateLimiter(_time, NullLogger<NexusRateLimiter>.Instance);
        return new NexusApiClient(NullLogger<NexusApiClient>.Instance, factory, new HttpClient(handler), Substitute.For<IGraphQlClient>(), limiter);
    }

    private static HttpResponseMessage Limited(int seconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    [Fact]
    public async Task TooManyRequests_ThrowsARateLimitException_WithoutRetryingOverTheBound()
    {
        var client = ClientAnswering(_ => Limited(600));

        var act = () => client.ModFilesAsync("skyrim", ModId.From(1), TestContext.Current.CancellationToken);

        var thrown = await act.Should().ThrowAsync<NexusRateLimitedException>();
        thrown.Which.RetryAfter.Should().Be(NexusRateLimiter.MaxForegroundWait);
        _seen.Should().ContainSingle();
    }

    [Fact]
    public async Task EveryRequest_IsFlaggedSoTheSharedClientDoesNotRetryAFullQuotaAgain()
    {
        var client = ClientAnswering(_ => Limited(600));

        await Assert.ThrowsAsync<NexusRateLimitedException>(() => client.ModFilesAsync("skyrim", ModId.From(1), TestContext.Current.CancellationToken));

        _seen[0].Options.TryGetValue(HttpRequestFlags.NoRetryOnTooManyRequests, out var flagged).Should().BeTrue();
        flagged.Should().BeTrue();
    }

    [Fact]
    public async Task ForegroundRequest_RetriesOnceAfterTheStatedDelay_WithAFreshMessage()
    {
        var client = ClientAnswering(count => count == 1
            ? Limited(3)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"files": [], "file_updates": []}""") });

        var pending = client.ModFilesAsync("skyrim", ModId.From(1), TestContext.Current.CancellationToken);
        _seen.Should().ContainSingle();
        _time.Advance(TimeSpan.FromSeconds(3));
        var response = await pending;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _seen.Should().HaveCount(2);
        _seen[1].Should().NotBeSameAs(_seen[0], "HttpClient refuses to send one message twice");
        _seen[1].RequestUri.Should().Be(_seen[0].RequestUri);
    }
}
