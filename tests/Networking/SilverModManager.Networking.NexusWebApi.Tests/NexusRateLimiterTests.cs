using System.Net;
using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SilverModManager.Networking.HttpDownloader;

namespace SilverModManager.Networking.NexusWebApi.Tests;

/// <summary>
/// The shared view of the Nexus rate limit: what the response headers say, who may spend the last of the budget,
/// and what a 429 does. Time is a <see cref="FakeTimeProvider"/>, so nothing here waits.
/// </summary>
public class NexusRateLimiterTests
{
    private const string ApiHost = "api.nexusmods.com";
    private static readonly Uri ApiUri = new($"https://{ApiHost}/v1/games/skyrim/mods/1/files.json");
    private static readonly Uri GraphQlUri = new("https://api-router.nexusmods.com/graphql");
    private static readonly Uri UsersUri = new("https://users.nexusmods.com/oauth/userinfo");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly NexusRateLimiter _limiter;

    public NexusRateLimiterTests()
    {
        _limiter = new NexusRateLimiter(_time, NullLogger<NexusRateLimiter>.Instance);
    }

    private sealed class FakeServer
    {
        public readonly List<(Uri Uri, string Body)> Requests = [];
        public Func<HttpRequestMessage, int, Task<HttpResponseMessage>> Answer { get; set; } = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        public async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            Requests.Add((request.RequestUri!, body));
            return await Answer(request, Requests.Count);
        }
    }

    private static HttpResponseMessage WithBudget(int remaining, DateTimeOffset reset, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.TryAddWithoutValidation("x-rl-hourly-remaining", remaining.ToString(CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("x-rl-hourly-reset", reset.ToString("O", CultureInfo.InvariantCulture));
        return response;
    }

    private static HttpResponseMessage Limited(TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
        return response;
    }

    private Task<HttpResponseMessage> Foreground(FakeServer server, Uri? uri = null, string? body = null, CancellationToken token = default)
    {
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri ?? ApiUri);
        if (body is not null) request.Content = new StringContent(body);
        return _limiter.SendAsync(request, server.Send, token);
    }

    private async Task<HttpResponseMessage> Background(FakeServer server, Uri? uri = null)
    {
        using var _ = _limiter.BackgroundScope();
        return await Foreground(server, uri);
    }

    private async Task Report(int remaining, TimeSpan resetIn)
    {
        var server = new FakeServer { Answer = (_, _) => Task.FromResult(WithBudget(remaining, _time.GetUtcNow() + resetIn)) };
        (await Foreground(server)).Dispose();
    }

    [Fact]
    public async Task BackgroundRequest_IsRefused_WhenTheHeadersShowTheBudgetAtTheReserve()
    {
        await Report(NexusRateLimiter.Reserve, TimeSpan.FromMinutes(30));
        var server = new FakeServer();

        var act = async () => await Background(server);

        (await act.Should().ThrowAsync<NexusRateLimitedException>()).Which.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        server.Requests.Should().BeEmpty("a refused background request never reaches Nexus");
        _limiter.BackgroundBlocked.Should().BeTrue();
    }

    [Fact]
    public async Task ForegroundRequest_Passes_WhenTheBudgetIsBelowTheReserve()
    {
        await Report(3, TimeSpan.FromMinutes(30));
        var server = new FakeServer();

        using var response = await Foreground(server);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task BackgroundRequest_Passes_WhenNoRateLimitHeadersWereSeen()
    {
        var server = new FakeServer();

        using var response = await Background(server);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _limiter.BackgroundBlocked.Should().BeFalse();
    }

    [Fact]
    public async Task ResponseWithoutRateLimitHeaders_ChangesNothing()
    {
        await Report(NexusRateLimiter.Reserve, TimeSpan.FromMinutes(30));
        using (await Foreground(new FakeServer())) { }

        _limiter.BackgroundBlocked.Should().BeTrue("a response that says nothing about the budget is not evidence that it refilled");
    }

    [Fact]
    public async Task BackgroundRequest_Passes_OnceTheResetTimeHasPassed()
    {
        await Report(1, TimeSpan.FromMinutes(30));
        _limiter.BackgroundBlocked.Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(31));

        _limiter.BackgroundBlocked.Should().BeFalse();
        using var response = await Background(new FakeServer());
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task BackgroundRequestsInFlight_CountAgainstTheReserve()
    {
        await Report(NexusRateLimiter.Reserve + 3, TimeSpan.FromMinutes(30));
        var release = new TaskCompletionSource();
        var server = new FakeServer
        {
            Answer = async (_, _) =>
            {
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
        };

        var inFlight = new List<Task<HttpResponseMessage>>();
        for (var i = 0; i < 3; i++) inFlight.Add(Background(server));

        var fourth = async () => await Background(new FakeServer());
        await fourth.Should().ThrowAsync<NexusRateLimitedException>("three are already out and the answers may use up what is left above the reserve");

        release.SetResult();
        foreach (var response in await Task.WhenAll(inFlight)) response.Dispose();
        _limiter.BackgroundBlocked.Should().BeFalse("finished requests no longer count");
    }

    [Fact]
    public async Task LateResponseFromTheSameWindow_DoesNotRaiseTheRemainingBudget()
    {
        var reset = _time.GetUtcNow() + TimeSpan.FromMinutes(30);
        foreach (var remaining in new[] { 100, NexusRateLimiter.Reserve, 90 })
        {
            var server = new FakeServer { Answer = (_, _) => Task.FromResult(WithBudget(remaining, reset)) };
            (await Foreground(server)).Dispose();
        }

        _limiter.BackgroundBlocked.Should().BeTrue();
    }

    [Fact]
    public async Task ResetTimeWithoutZone_IsReadAsUtc()
    {
        var server = new FakeServer
        {
            Answer = (_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.TryAddWithoutValidation("x-rl-hourly-remaining", "1");
                response.Headers.TryAddWithoutValidation("x-rl-hourly-reset", "2026-12-10 12:30:00");
                return Task.FromResult(response);
            },
        };
        (await Foreground(server)).Dispose();

        _time.Advance(TimeSpan.FromMinutes(29));
        _limiter.BackgroundBlocked.Should().BeTrue();
        _time.Advance(TimeSpan.FromMinutes(2));
        _limiter.BackgroundBlocked.Should().BeFalse();
    }

    [Fact]
    public async Task TooManyRequests_ForForeground_WaitsTheStatedDelayAndRetriesOnceWithTheSameBody()
    {
        var server = new FakeServer
        {
            Answer = (_, count) => Task.FromResult(count == 1 ? Limited(TimeSpan.FromSeconds(5)) : new HttpResponseMessage(HttpStatusCode.OK)),
        };

        var pending = Foreground(server, GraphQlUri, body: "{\"query\":\"x\"}");
        server.Requests.Should().ContainSingle("the retry waits for the stated delay");
        pending.IsCompleted.Should().BeFalse();

        _time.Advance(TimeSpan.FromSeconds(5));
        using var response = await pending;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        server.Requests.Should().HaveCount(2);
        server.Requests[1].Body.Should().Be(server.Requests[0].Body).And.Be("{\"query\":\"x\"}");
    }

    [Fact]
    public async Task TooManyRequests_ForForeground_IsRetriedOnlyOnce()
    {
        var server = new FakeServer { Answer = (_, _) => Task.FromResult(Limited(TimeSpan.FromSeconds(2))) };

        var pending = Foreground(server);
        _time.Advance(TimeSpan.FromSeconds(2));
        using var response = await pending;

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        server.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task TooManyRequests_WithADelayOverTheBound_IsNotRetried()
    {
        var server = new FakeServer { Answer = (_, _) => Task.FromResult(Limited(TimeSpan.FromSeconds(30))) };

        using var response = await Foreground(server);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task TooManyRequests_PausesBackgroundTrafficUntilTheStatedTime()
    {
        var server = new FakeServer { Answer = (_, count) => Task.FromResult(count == 1 ? Limited(TimeSpan.FromSeconds(30)) : new HttpResponseMessage(HttpStatusCode.OK)) };
        (await Foreground(server)).Dispose();

        var act = async () => await Background(server);
        await act.Should().ThrowAsync<NexusRateLimitedException>();
        server.Requests.Should().ContainSingle();

        _time.Advance(TimeSpan.FromSeconds(31));
        using var response = await Background(server);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TooManyRequests_WithoutRetryAfter_FallsBackToTheResetHeaderThenToAMinute()
    {
        var withReset = new FakeServer { Answer = (_, _) => Task.FromResult(WithBudget(0, _time.GetUtcNow() + TimeSpan.FromMinutes(20), HttpStatusCode.TooManyRequests)) };
        (await Foreground(withReset)).Dispose();
        _time.Advance(TimeSpan.FromMinutes(19));
        _limiter.BackgroundBlocked.Should().BeTrue();
        _time.Advance(TimeSpan.FromMinutes(2));
        _limiter.BackgroundBlocked.Should().BeFalse();

        var bare = new FakeServer { Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)) };
        (await Foreground(bare)).Dispose();
        _time.Advance(TimeSpan.FromSeconds(59));
        _limiter.BackgroundBlocked.Should().BeTrue();
        _time.Advance(TimeSpan.FromSeconds(2));
        _limiter.BackgroundBlocked.Should().BeFalse();
    }

    [Fact]
    public async Task TooManyRequests_OnTheUsersHost_DoesNotPauseTheApiHost()
    {
        var server = new FakeServer { Answer = (request, _) => Task.FromResult(request.RequestUri == UsersUri ? Limited(TimeSpan.FromSeconds(30)) : new HttpResponseMessage(HttpStatusCode.OK)) };
        (await Foreground(server, UsersUri)).Dispose();

        using var onApi = await Background(server, ApiUri);
        onApi.StatusCode.Should().Be(HttpStatusCode.OK);

        var onUsers = async () => await Background(server, UsersUri);
        await onUsers.Should().ThrowAsync<NexusRateLimitedException>();
    }

    [Fact]
    public async Task Cancelling_DuringTheForegroundDelay_StopsTheWait()
    {
        var server = new FakeServer { Answer = (_, _) => Task.FromResult(Limited(TimeSpan.FromSeconds(8))) };
        using var cts = new CancellationTokenSource();

        var pending = Foreground(server, token: cts.Token);
        cts.Cancel();

        var act = async () => await pending;
        await act.Should().ThrowAsync<OperationCanceledException>();
        server.Requests.Should().ContainSingle();
    }

    [Fact]
    public void RetryAfterReportedByTheException_IsCapped_SoADownloadRetryDoesNotSleepUntilTheReset()
    {
        IRetryAfter exception = new NexusRateLimitedException(TimeSpan.FromHours(1));

        exception.RetryAfter.Should().Be(NexusRateLimiter.MaxForegroundWait);
        ((HttpRequestException)exception).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Handler_RoutesGraphQlTrafficThroughTheLimiter()
    {
        await Report(1, TimeSpan.FromMinutes(30));
        var server = new FakeServer();
        var handler = new NexusRateLimitHandler(_limiter) { InnerHandler = new Inner(server) };
        using var client = new HttpClient(handler);

        using (_limiter.BackgroundScope())
        {
            var act = async () => await client.PostAsync(GraphQlUri, new StringContent("{}"), TestContext.Current.CancellationToken);
            await act.Should().ThrowAsync<NexusRateLimitedException>();
        }

        using var response = await client.PostAsync(GraphQlUri, new StringContent("{}"), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Handler_ResendsAStreamedBodyIntactOnTheForegroundRetry()
    {
        var server = new FakeServer
        {
            Answer = (_, count) => Task.FromResult(count == 1 ? Limited(TimeSpan.FromSeconds(3)) : new HttpResponseMessage(HttpStatusCode.OK)),
        };
        var handler = new NexusRateLimitHandler(_limiter) { InnerHandler = new Inner(server) };
        using var client = new HttpClient(handler);

        var pending = client.PostAsync(GraphQlUri, new WriteOnceContent("{\"query\":1}"), TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromSeconds(3));
        using var response = await pending;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        server.Requests.Select(r => r.Body).Should().Equal("{\"query\":1}", "{\"query\":1}");
    }

    [Fact]
    public async Task RestResend_CarriesTheBodyOfTheOriginal()
    {
        var original = new HttpRequestMessage(HttpMethod.Post, ApiUri) { Content = new StringContent("payload") };

        var copy = NexusApiClient.CopyOf(original);

        (await copy.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("payload");
    }

    // Like streamed request bodies: serialising a second time fails.
    private sealed class WriteOnceContent(string text) : HttpContent
    {
        private bool _written;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            if (_written) throw new InvalidOperationException("The body was already written once");
            _written = true;
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class Inner(FakeServer server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => server.Send(request, cancellationToken);
    }
}
