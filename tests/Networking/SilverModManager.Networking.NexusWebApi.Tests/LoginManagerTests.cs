using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Abstractions.Secrets;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.NexusWebApi.Auth;
using SilverModManager.Secrets.Overlay;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.ProxyConsole;
using NSubstitute;
using R3;

namespace SilverModManager.Networking.NexusWebApi.Tests;

[Collection(AuthStateCollection.Name)]
public class LoginManagerTests : IAsyncLifetime
{
    private const string ValidateJson = """{"user_id":42,"key":"k","name":"silver","is_premium":false,"is_supporter":false,"email":"","profile_url":null}""";
    private const string OAuthUserJson = """{"sub":"7","name":"oauth-user","avatar":null,"membership_roles":[]}""";

    private readonly IConnection _conn;
    private readonly IJobMonitor _jobMonitor;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new();
    private readonly InMemorySecretStore _store = new();
    private readonly List<IDisposable> _disposables = [];
    private NexusCredentialCache? _cacheInstance;
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _seenKeys = [];
    private string? _savedEnvironmentKey;

    public LoginManagerTests(IConnection conn, IJobMonitor jobMonitor)
    {
        _conn = conn;
        _jobMonitor = jobMonitor;
    }

    // Created on first use, so a test fills the store before the cache exists: a cache that is already
    // listening would also react to each write while the test is still setting up.
    private NexusCredentialCache _cache => _cacheInstance ??= AuthTestSupport.CreateCache(_store);

    public async ValueTask InitializeAsync()
    {
        _savedEnvironmentKey = Environment.GetEnvironmentVariable(NexusSecretKeys.ApiKeyEnvironmentVariable);
        Environment.SetEnvironmentVariable(NexusSecretKeys.ApiKeyEnvironmentVariable, null);
        await AuthTestSupport.ClearCredentials(_store);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables) disposable.Dispose();
        _cacheInstance?.Dispose();
        await AuthTestSupport.ClearCredentials(_store);
        Environment.SetEnvironmentVariable(NexusSecretKeys.ApiKeyEnvironmentVariable, _savedEnvironmentKey);
    }

    private LoginManager CreateLoginManager(IApiKeyPrompt? prompt = null, string oauthClientId = "", HttpStatusCode validateStatus = HttpStatusCode.OK, NexusCredentialCache? cache = null, IConnection? conn = null)
    {
        cache ??= _cache;
        var rest = Substitute.ForPartsOf<MockHttpMessageHandler>();
        rest.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<HttpRequestMessage>();

                // The OAuth session belongs to a different account than the keys, so a test can tell
                // which credential the signed-in user came from.
                if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/userinfo", StringComparison.Ordinal))
                {
                    if (_failOAuth is { } oauthFailure) return Task.FromResult(new HttpResponseMessage(oauthFailure));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OAuthUserJson) });
                }

                // The server rejects one specific key and never answers for another, whatever else is stored.
                var keys = request.Headers.TryGetValues("apikey", out var values) ? values.ToArray() : [];
                foreach (var seen in keys) _seenKeys.Add(seen);
                if (_holdValidate is { } hold && keys.Contains("held-key")) return HeldValidate(hold);
                if (keys.Contains("slow-key")) return TimedOut(_holdTimeout);
                if (_failValidate is { } failure)
                {
                    Interlocked.Increment(ref _failedValidations);
                    return Task.FromResult(new HttpResponseMessage(failure));
                }
                var rejected = keys.Contains("wrong-key");
                return Task.FromResult(new HttpResponseMessage(rejected ? HttpStatusCode.Unauthorized : validateStatus) { Content = new StringContent(ValidateJson) });
            });

        var oauth = AuthTestSupport.CreateOAuth(_jobMonitor, new MockHttpMessageHandler(), oauthClientId);
        var router = AuthTestSupport.CreateRouter(cache, oauth);
        var apiClient = new NexusApiClient(NullLogger<NexusApiClient>.Instance, router, new HttpClient(rest), Substitute.For<IGraphQlClient>(), new NexusRateLimiter(TimeProvider.System, NullLogger<NexusRateLimiter>.Instance));
        var loginManager = new LoginManager(conn ?? _conn, apiClient, router, oauth, cache, prompt ?? Substitute.For<IApiKeyPrompt>(), _time, _managerLog);
        _disposables.Add(loginManager);
        return loginManager;
    }

    // Completes when a check or refresh reports that it ended without publishing a user (dropped it, or gave up), so a test waits for that instead of sleeping.
    private readonly SignalLogger<LoginManager> _managerLog = new("Discarding a user check that finished", "Failed to refresh user info after", "Unable to verify the stored credentials");

    private sealed class SignalLogger<T>(params string[] markers) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public TaskCompletionSource Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly List<string> _messages = [];
        private readonly List<(string Marker, TaskCompletionSource Done)> _waiters = [];

        // Completes when a message containing the marker has been logged, now or later.
        public Task WhenLogged(string marker)
        {
            lock (_messages)
            {
                if (_messages.Any(m => m.Contains(marker, StringComparison.Ordinal))) return Task.CompletedTask;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((marker, done));
                return done.Task;
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_messages)
            {
                _messages.Add(message);
                foreach (var (marker, done) in _waiters.ToArray())
                    if (message.Contains(marker, StringComparison.Ordinal)) done.TrySetResult();
            }
            if (markers.Any(marker => message.Contains(marker, StringComparison.Ordinal))) Seen.TrySetResult();
        }
    }

    // While set, every check against Nexus Mods answers with this status.
    private HttpStatusCode? _failValidate;

    // While set, every check against the OAuth user endpoint answers with this status.
    private HttpStatusCode? _failOAuth;

    // Checks answered with _failValidate so far.
    private int _failedValidations;

    // When set, a check of "slow-key" waits for it before timing out.
    private volatile Task? _holdTimeout;

    private static async Task<HttpResponseMessage> TimedOut(Task? hold)
    {
        if (hold is not null) await hold;
        throw new TaskCanceledException("The request timed out");
    }

    // While set, a check of "held-key" against Nexus Mods stops until the task completes.
    private Task? _holdValidate;
    private readonly TaskCompletionSource _validateArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<HttpResponseMessage> HeldValidate(Task hold)
    {
        _validateArrived.TrySetResult();
        await hold;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidateJson) };
    }

    [Fact]
    public async Task ARefreshThatStartedBeforeSignOutDoesNotSignTheUserBackIn()
    {
        await AuthTestSupport.StoreKey(_store, "held-key");
        using var loginManager = CreateLoginManager();
        await NextUser(loginManager);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdValidate = release.Task;
        var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        focus.OnNext(true);
        await _validateArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await loginManager.Logout();
        release.SetResult();
        await _managerLog.Seen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        loginManager.UserInfo.Should().BeNull();
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task TheCachedUserStaysReadableWhileARefreshIsInFlight()
    {
        await AuthTestSupport.StoreKey(_store, "held-key");
        using var loginManager = CreateLoginManager();
        await NextUser(loginManager);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdValidate = release.Task;
        var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        focus.OnNext(true);
        await _validateArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try { loginManager.UserInfo.Should().NotBeNull("IsPremium reads this while the request runs"); }
        finally { release.SetResult(); }
    }

    [Fact]
    public async Task AFailedStartupCheckRecoversOnTheNextRefresh()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.InternalServerError;
        using var loginManager = CreateLoginManager();
        await _managerLog.Seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        loginManager.UserInfo.Should().BeNull();

        _failValidate = null;
        var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        var signedIn = NextUser(loginManager);
        focus.OnNext(true);

        (await signedIn).Name.Should().Be("silver");
        loginManager.UserInfo.Should().NotBeNull();
    }

    [Fact]
    public async Task AStartupCheckThatTimesOutIsLoggedAndNotPublishedAsSignedOut()
    {
        await AuthTestSupport.StoreKey(_store, "slow-key");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _holdTimeout = release.Task;
        using var loginManager = CreateLoginManager();
        // Subscribed before the check ends, so a signed-out publication would arrive as a second value.
        var published = new List<UserInfo?>();
        using var subscription = loginManager.UserInfoObservable.Subscribe(info => { lock (published) published.Add(info); });

        release.SetResult();
        await _managerLog.WhenLogged("Unable to verify the stored credentials").WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Yield();

        lock (published) published.Should().ContainSingle("only the value held at subscription, no signed-out publication").Which.Should().BeNull();
    }

    [Fact]
    public async Task ARefreshThatTheServerRejectsIsNotRetried()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.Unauthorized;
        using var loginManager = CreateLoginManager();
        await _managerLog.WhenLogged("Unable to verify the stored credentials").WaitAsync(TimeSpan.FromSeconds(10));
        var before = Volatile.Read(ref _failedValidations);

        var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        focus.OnNext(true);
        await _managerLog.WhenLogged("not retrying").WaitAsync(TimeSpan.FromSeconds(10));

        (Volatile.Read(ref _failedValidations) - before).Should().Be(1, "a 401 is a definite answer");
    }

    [Fact]
    public async Task AnOAuthRefreshThatFailsKeepsTheCachedUserAndIsLoggedWithItsStatus()
    {
        await AuthTestSupport.StoreToken(_store, "stored-access", TimeSpan.FromHours(1));
        using var loginManager = CreateLoginManager();
        (await NextUser(loginManager)).Name.Should().Be("oauth-user");

        _failOAuth = HttpStatusCode.Unauthorized;
        var focus = new Subject<bool>();
        using var refresh = loginManager.RefreshOnObservable(focus);
        focus.OnNext(true);
        await _managerLog.WhenLogged("rejected the stored credential").WaitAsync(TimeSpan.FromSeconds(10));

        loginManager.UserInfo.Should().NotBeNull("a failed request says nothing about the account");
    }

    [Fact]
    public async Task AUserCheckThatSucceedsAfterAFailedStartupIsPublished()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.TooManyRequests;
        using var loginManager = CreateLoginManager();
        await _managerLog.Seen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        _failValidate = null;
        var signedIn = NextUser(loginManager);
        (await loginManager.GetUserInfoAsync(CancellationToken.None)).Should().NotBeNull();

        (await signedIn).Name.Should().Be("silver");
    }

    [Fact]
    public async Task AFailedDatabaseWriteStillPublishesTheCachedUser()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        var failing = Substitute.For<IConnection>();
        failing.BeginTransaction().Returns(_ => throw new InvalidOperationException("the database is full"));
        using var loginManager = CreateLoginManager(conn: failing);

        var published = await NextUser(loginManager);

        published.Name.Should().Be("silver");
        loginManager.UserInfo.Should().BeEquivalentTo(published, "the cache and the published value are the same account");
        (await loginManager.GetUserInfoAsync(CancellationToken.None)).Should().NotBeNull();
    }

    // Advances the fake clock until the task completes. Each step is a minute, longer than any retry wait, and the real
    // pause lets the retry loop register its next wait before the clock moves again.
    private async Task AdvanceUntil(Task done)
    {
        for (var step = 0; step < 300 && !done.IsCompleted; step++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AStartupCheckThatFailedIsRetriedWithoutAFocusChange()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.InternalServerError;
        using var loginManager = CreateLoginManager();
        await _managerLog.WhenLogged("Unable to verify the stored credentials").WaitAsync(TimeSpan.FromSeconds(10));

        _failValidate = null;
        var signedIn = NextUser(loginManager);
        await AdvanceUntil(signedIn);

        (await signedIn).Name.Should().Be("silver");
        loginManager.UserInfo.Should().NotBeNull();
    }

    [Fact]
    public async Task TheStartupRetryGivesUpAfterAFewGrowingWaits()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.InternalServerError;
        using var loginManager = CreateLoginManager();
        await _managerLog.WhenLogged("Unable to verify the stored credentials").WaitAsync(TimeSpan.FromSeconds(10));

        var gaveUp = _managerLog.WhenLogged("Giving up on the startup check");
        await AdvanceUntil(gaveUp);
        await gaveUp.WaitAsync(TimeSpan.FromSeconds(10));
        var attempts = Volatile.Read(ref _failedValidations);

        _time.Advance(TimeSpan.FromHours(3));
        await Task.Delay(100);

        attempts.Should().BeGreaterThan(1, "the failed check was asked again");
        Volatile.Read(ref _failedValidations).Should().Be(attempts, "no request after the retries ran out");
    }

    [Fact]
    public async Task TheStartupRetryStopsWhenTheUserSignsOut()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.InternalServerError;
        using var loginManager = CreateLoginManager();
        await _managerLog.WhenLogged("Unable to verify the stored credentials").WaitAsync(TimeSpan.FromSeconds(10));
        var before = Volatile.Read(ref _failedValidations);

        await loginManager.Logout();
        var stopped = _managerLog.WhenLogged("Stopped retrying the startup check");
        await AdvanceUntil(stopped);
        await stopped.WaitAsync(TimeSpan.FromSeconds(10));

        Volatile.Read(ref _failedValidations).Should().Be(before, "a signed-out user is not asked about again");
    }

    [Fact]
    public async Task TheStartupRetryIsNotStartedForARejectedCredential()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _failValidate = HttpStatusCode.Unauthorized;
        using var loginManager = CreateLoginManager();
        await _managerLog.WhenLogged("Unable to verify the stored credentials").WaitAsync(TimeSpan.FromSeconds(10));
        var before = Volatile.Read(ref _failedValidations);

        _time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(100);

        Volatile.Read(ref _failedValidations).Should().Be(before, "a 401 is a definite answer");
    }

    /// <summary>
    /// A prompt where the user types <paramref name="typedKey"/> (null: cancels). Like the real
    /// dialog it only accepts the key once the validator passes, and records what the validator said.
    /// </summary>
    private static IApiKeyPrompt PromptTyping(string? typedKey, Action<string?>? onValidation = null)
    {
        var prompt = Substitute.For<IApiKeyPrompt>();
        prompt.PromptAsync(Arg.Any<Func<string, CancellationToken, ValueTask<string?>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Type(call.Arg<Func<string, CancellationToken, ValueTask<string?>>>(), call.Arg<CancellationToken>()));
        return prompt;

        async ValueTask<string?> Type(Func<string, CancellationToken, ValueTask<string?>> validate, CancellationToken token)
        {
            if (typedKey is null) return null;
            var error = await validate(typedKey, token);
            onValidation?.Invoke(error);
            return error is null ? typedKey : null;
        }
    }

    [Fact]
    public async Task StoringAnApiKeyLogsTheUserIn()
    {
        using var loginManager = CreateLoginManager();
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeFalse();

        var loggedIn = new TaskCompletionSource<UserInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = loginManager.UserInfoObservable.Subscribe(info => { if (info is not null) loggedIn.TrySetResult(info); });

        await new ApiKeyMessageFactory(_cache).SetApiKey("the-key");

        var info = await loggedIn.Task.WaitAsync(TimeSpan.FromSeconds(10));
        info.Name.Should().Be("silver");
    }

    private sealed class RecordingRenderer : IRenderer
    {
        public List<string> Lines { get; } = [];

        public ValueTask RenderAsync(IRenderable renderable)
        {
            if (renderable is not Text text) return ValueTask.CompletedTask;

            var line = text.Template;
            for (var i = 0; i < text.Arguments.Length; i++) line = line.Replace($"{{{i}}}", text.Arguments[i]);
            Lines.AddRange(line.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task WhoAmIWithNoCredentialSaysNotSignedInAndFails()
    {
        using var loginManager = CreateLoginManager();
        var renderer = new RecordingRenderer();

        var exit = await LoginVerbs.WhoAmIAsync(loginManager, _cache, renderer, CancellationToken.None);

        exit.Should().Be(1);
        renderer.Lines.Should().Equal("Not signed in");
    }

    [Fact]
    public async Task WhoAmIVerifiesTheCredentialAndNamesTheAccountItsRoleAndWhereTheKeyCameFrom()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        using var loginManager = CreateLoginManager();
        var renderer = new RecordingRenderer();

        var exit = await LoginVerbs.WhoAmIAsync(loginManager, _cache, renderer, CancellationToken.None);

        exit.Should().Be(0);
        renderer.Lines.Should().ContainSingle().Which.Should().Be($"silver (Free) via {_cache.Source}");
        _seenKeys.Should().Contain("the-key");
    }

    [Fact]
    public async Task WhoAmIWithARejectedKeyIsNotSignedIn()
    {
        await AuthTestSupport.StoreKey(_store, "wrong-key");
        using var loginManager = CreateLoginManager();
        var renderer = new RecordingRenderer();

        var exit = await LoginVerbs.WhoAmIAsync(loginManager, _cache, renderer, CancellationToken.None);

        exit.Should().Be(1);
        renderer.Lines.Should().HaveCount(2).And.StartWith("Not signed in");
        renderer.Lines[1].Should().Contain("rejected").And.Contain(_cache.Source);
    }

    [Fact]
    public async Task WhoAmIThatCannotReachNexusSaysSoInsteadOfClaimingTheUserIsSignedOut()
    {
        var loginManager = Substitute.For<ILoginManager>();
        loginManager.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns<ValueTask<UserInfo?>>(_ => throw new HttpRequestException("name resolution failed"));
        var renderer = new RecordingRenderer();

        var exit = await LoginVerbs.WhoAmIAsync(loginManager, _cache, renderer, CancellationToken.None);

        exit.Should().Be(1);
        renderer.Lines.Should().ContainSingle().Which.Should().Contain("name resolution failed").And.NotContain("Not signed in");
    }

    [Fact]
    public async Task KeyOnlyLoginIsNotEvictedByTheEmptyTokenStream()
    {
        using var loginManager = CreateLoginManager();
        await new ApiKeyMessageFactory(_cache).SetApiKey("the-key");

        // Give both datom streams time to emit; a merged stream would let the token stream's
        // "empty" signal clear the user info after the key stream's "present" one.
        await Task.Delay(TimeSpan.FromSeconds(1));

        loginManager.UserInfo.Should().NotBeNull();
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task LoginWithoutAClientIdPromptsForAnApiKeyAndStoresIt()
    {
        var prompt = PromptTyping("typed-key");
        using var loginManager = CreateLoginManager(prompt);

        await loginManager.LoginAsync();

        await prompt.Received(1).PromptAsync(Arg.Any<Func<string, CancellationToken, ValueTask<string?>>>(), Arg.Any<CancellationToken>());
        (await AuthTestSupport.ReadKey(_store)).Should().Be("typed-key");
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task LoginWithoutAClientIdTrimsThePastedKey()
    {
        var prompt = PromptTyping("  typed-key\n");
        using var loginManager = CreateLoginManager(prompt);

        await loginManager.LoginAsync();

        (await AuthTestSupport.ReadKey(_store)).Should().Be("typed-key");
    }

    [Fact]
    public async Task CancellingTheKeyPromptLeavesTheUserSignedOut()
    {
        var prompt = PromptTyping(null);
        using var loginManager = CreateLoginManager(prompt);

        await loginManager.LoginAsync();

        (await AuthTestSupport.ReadKey(_store)).Should().BeNull();
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeFalse();
    }

    /// <summary>
    /// Like <see cref="PromptTyping"/>, but the user only types once <paramref name="typed"/> completes,
    /// so several logins can be waiting on the dialog at the same time.
    /// </summary>
    private static IApiKeyPrompt PromptTypingLater(Task typed, string typedKey)
    {
        var prompt = Substitute.For<IApiKeyPrompt>();
        prompt.PromptAsync(Arg.Any<Func<string, CancellationToken, ValueTask<string?>>>(), Arg.Any<CancellationToken>())
            .Returns(call => Type(call.Arg<Func<string, CancellationToken, ValueTask<string?>>>()));
        return prompt;

        async ValueTask<string?> Type(Func<string, CancellationToken, ValueTask<string?>> validate)
        {
            await typed;
            return await validate(typedKey, CancellationToken.None) is null ? typedKey : null;
        }
    }

    [Fact]
    public async Task ConcurrentKeyLoginsShareOneDialog()
    {
        var typed = new TaskCompletionSource();
        var prompt = PromptTypingLater(typed.Task, "typed-key");
        using var loginManager = CreateLoginManager(prompt);

        var logins = Enumerable.Range(0, 3).Select(_ => loginManager.LoginWithApiKeyAsync()).ToArray();
        typed.SetResult();
        await Task.WhenAll(logins).WaitAsync(TimeSpan.FromSeconds(10));

        await prompt.Received(1).PromptAsync(Arg.Any<Func<string, CancellationToken, ValueTask<string?>>>(), Arg.Any<CancellationToken>());
        (await AuthTestSupport.ReadKey(_store)).Should().Be("typed-key");
    }

    [Fact]
    public async Task AKeyTypedAfterTheFirstCallerGaveUpIsStillStored()
    {
        // The dialog outlives whoever opened it: cancelling only stops that caller waiting.
        var typed = new TaskCompletionSource();
        var prompt = PromptTypingLater(typed.Task, "typed-key");
        using var loginManager = CreateLoginManager(prompt);
        using var firstCaller = new CancellationTokenSource();

        var first = loginManager.LoginWithApiKeyAsync(firstCaller.Token);
        var second = loginManager.LoginWithApiKeyAsync();
        await firstCaller.CancelAsync();
        typed.SetResult();

        await first.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await prompt.Received(1).PromptAsync(Arg.Any<Func<string, CancellationToken, ValueTask<string?>>>(), Arg.Any<CancellationToken>());
        (await AuthTestSupport.ReadKey(_store)).Should().Be("typed-key");
    }

    [Fact]
    public async Task AKeyLoginAfterTheDialogClosedAsksAgain()
    {
        var prompt = PromptTyping(null);
        using var loginManager = CreateLoginManager(prompt);

        await loginManager.LoginWithApiKeyAsync();
        await loginManager.LoginWithApiKeyAsync();

        await prompt.Received(2).PromptAsync(Arg.Any<Func<string, CancellationToken, ValueTask<string?>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoginWithoutAClientIdAndNoInteractivePromptFailsLoudly()
    {
        using var loginManager = CreateLoginManager(new NoInteractiveApiKeyPrompt());

        var act = async () => await loginManager.LoginAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*No interactive prompt*nexus-api-key*");
    }

    [Fact]
    public void WebApiServicesRegisterTheHeadlessPromptWhenNoUiProvidesOne()
    {
        var services = new ServiceCollection();
        services.AddNexusWebApi();
        services.Where(d => d.ServiceType == typeof(IApiKeyPrompt)).Should().ContainSingle()
            .Which.ImplementationType.Should().Be<NoInteractiveApiKeyPrompt>();
    }

    [Fact]
    public async Task LogoutRemovesTheStoredApiKeyAndToken()
    {
        using var loginManager = CreateLoginManager();
        await new ApiKeyMessageFactory(_cache).SetApiKey("the-key");
        await AuthTestSupport.StoreToken(_store, "stored-access", TimeSpan.FromHours(1));

        await loginManager.Logout();

        (await AuthTestSupport.ReadToken(_store)).Should().BeNull();

        (await AuthTestSupport.ReadKey(_store)).Should().BeNull();
    }

    [Fact]
    public async Task ARejectedKeyIsNeverStoredAndTheDialogGetsAMessage()
    {
        string? shown = null;
        await AuthTestSupport.StoreToken(_store, "stored-access", TimeSpan.FromHours(1));
        using var loginManager = CreateLoginManager(PromptTyping("wrong-key", error => shown = error));

        await loginManager.LoginWithApiKeyAsync();

        shown.Should().NotBeNullOrWhiteSpace("a bad key is explained in the dialog, not closed silently");
        (await AuthTestSupport.ReadKey(_store)).Should().BeNull();
        (await AuthTestSupport.ReadToken(_store)).Should().NotBeNull();
    }

    [Fact]
    public async Task ARejectedKeyDoesNotReplaceTheSignedInUserOrTheStoredKey()
    {
        // Signed in with a good key, so a user is cached: the old Verify returned that cached
        // user for any later key and stored the unchecked one.
        using var loginManager = CreateLoginManager(PromptTyping("good-key"));
        await loginManager.LoginWithApiKeyAsync();
        loginManager.UserInfo.Should().NotBeNull();

        string? shown = null;
        using var second = CreateLoginManager(PromptTyping("wrong-key", error => shown = error));
        await second.GetUserInfoAsync(CancellationToken.None);
        await second.LoginWithApiKeyAsync();

        shown.Should().NotBeNullOrWhiteSpace();
        (await AuthTestSupport.ReadKey(_store)).Should().Be("good-key");
        (await second.GetIsUserLoggedInAsync()).Should().BeTrue("the earlier sign-in is untouched");
    }

    [Fact]
    public async Task ARejectedKeyIsNotStoredWhenNoOneIsSignedIn()
    {
        string? shown = null;
        using var loginManager = CreateLoginManager(PromptTyping("wrong-key", error => shown = error));

        await loginManager.LoginWithApiKeyAsync();

        shown.Should().NotBeNullOrWhiteSpace();
        (await AuthTestSupport.ReadKey(_store)).Should().BeNull();
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AKeyCheckThatTimesOutIsNotStoredAndTheDialogGetsAMessage()
    {
        // HttpClient reports a timeout as a cancellation even though nobody cancelled the dialog.
        string? shown = null;
        using var loginManager = CreateLoginManager(PromptTyping("slow-key", error => shown = error));

        await loginManager.LoginWithApiKeyAsync();

        shown.Should().NotBeNullOrWhiteSpace("a check that never got an answer is explained, not dropped");
        (await AuthTestSupport.ReadKey(_store)).Should().BeNull();
    }

    [Fact]
    public async Task AVerifiedKeyReplacesTheCachedUser()
    {
        // The OAuth session's user is cached; the verified key's account must take its place
        // immediately, not wait out the cache.
        await AuthTestSupport.StoreToken(_store, "stored-access", TimeSpan.FromHours(1));
        using var loginManager = CreateLoginManager(PromptTyping("good-key"));
        var names = new List<string?>();
        var oauthUserShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = loginManager.UserInfoObservable.Subscribe(info =>
        {
            lock (names) names.Add(info?.Name);
            if (info?.Name == "oauth-user") oauthUserShown.TrySetResult();
        });
        await oauthUserShown.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await loginManager.LoginWithApiKeyAsync();

        loginManager.UserInfo!.Name.Should().Be("silver");
        lock (names) names.Last().Should().Be("silver");
        (await AuthTestSupport.ReadKey(_store)).Should().Be("good-key");
    }

    [Fact]
    public async Task AnExpiredTokenWithoutAClientIdIsLeftAloneAndNeedsANewSignIn()
    {
        await AuthTestSupport.StoreToken(_store, "stale-access", TimeSpan.FromHours(-1));
        var http = Substitute.ForPartsOf<MockHttpMessageHandler>();
        var oauth = AuthTestSupport.CreateOAuth(_jobMonitor, http, oauthClientId: "");
        var factory = AuthTestSupport.CreateOAuthFactory(_cache, oauth);

        (await factory.IsAuthenticated()).Should().BeFalse("the token cannot be refreshed, so the user must sign in again or use an API key");

        await http.DidNotReceive().SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>());
        (await AuthTestSupport.ReadToken(_store))!.AccessToken.Should().Be("stale-access");
    }

    [Fact]
    public async Task ARefreshThatRepliesWithJsonNullLeavesTheStoredTokenAndReportsNoCredential()
    {
        await AuthTestSupport.StoreToken(_store, "stale-access", TimeSpan.FromHours(-1));
        var http = Substitute.ForPartsOf<MockHttpMessageHandler>();
        http.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") }));
        var oauth = AuthTestSupport.CreateOAuth(_jobMonitor, http);
        var factory = AuthTestSupport.CreateOAuthFactory(_cache, oauth);

        (await factory.IsAuthenticated()).Should().BeFalse("the token endpoint returned no token to store");

        (await AuthTestSupport.ReadToken(_store))!.AccessToken.Should().Be("stale-access");
    }

    private static async Task<UserInfo> NextUser(LoginManager loginManager)
    {
        var signedIn = new TaskCompletionSource<UserInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = loginManager.UserInfoObservable.Subscribe(info => { if (info is not null) signedIn.TrySetResult(info); });
        return await signedIn.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ALoginManagerBuiltBeforeAnythingIsPrimedSeesTheStoredKey()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");

        using var loginManager = CreateLoginManager();
        var info = await NextUser(loginManager);

        info.Name.Should().Be("silver");
        loginManager.UserInfo.Should().NotBeNull();
        _cache.ApiKeySource.Should().Be(CredentialSource.Stored);
    }

    [Fact]
    public async Task ALoginManagerBuiltBeforeATokenIsPrimedSeesTheStoredToken()
    {
        await AuthTestSupport.StoreToken(_store, "stored-access", TimeSpan.FromHours(1));

        using var loginManager = CreateLoginManager();
        var info = await NextUser(loginManager);

        info.Name.Should().Be("oauth-user");
    }

    [Fact]
    public async Task AStoreThatIsUnavailableAtLoadLeavesTheUserSignedOutAndDoesNotEvictAKeySetAfterwards()
    {
        _store.Availability = (SecretUnavailableKind.Locked, "wallet is locked");
        using var loginManager = CreateLoginManager();
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeFalse();
        loginManager.UserInfo.Should().BeNull();

        var written = await _cache.SetApiKeyAsync("session-key", CancellationToken.None);

        written.Should().BeOfType<SecretWriteResult.Unavailable>();
        _cache.ApiKeySource.Should().Be(CredentialSource.Memory);
        (await NextUser(loginManager)).Name.Should().Be("silver");

        // The store coming back empty must not sign the session out.
        _store.Availability = null;
        _store.Status = _store.Status with { Locked = false };
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        loginManager.UserInfo.Should().NotBeNull();
    }

    [Fact]
    public async Task AnUnlockAfterAnUnavailableLoadReloadsAndSignsIn()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        _store.Availability = (SecretUnavailableKind.Locked, "wallet is locked");
        using var cache = AuthTestSupport.CreateCache(_store);
        using var loginManager = CreateLoginManager(cache: cache);
        (await loginManager.GetIsUserLoggedInAsync()).Should().BeFalse();

        _store.Availability = null;
        _store.Status = _store.Status with { Locked = false };

        (await NextUser(loginManager)).Name.Should().Be("silver");
    }

    [Fact]
    public async Task TheSignedInSignalFollowsSettingAndClearingTheKey()
    {
        var signal = new List<bool>();
        using var subscription = _cache.HasCredential.Subscribe(value => { lock (signal) signal.Add(value); });
        await _cache.EnsureLoadedAsync(CancellationToken.None);

        await _cache.SetApiKeyAsync("the-key", CancellationToken.None);
        _cache.HasCredential.CurrentValue.Should().BeTrue();

        await _cache.ClearAsync(CancellationToken.None);
        _cache.HasCredential.CurrentValue.Should().BeFalse();

        lock (signal) signal.Should().Equal(false, true, false);
    }

    [Fact]
    public async Task ClearingTheTokenWhileAKeyStaysDoesNotFlapTheSignedInSignal()
    {
        await AuthTestSupport.StoreKey(_store, "the-key");
        await AuthTestSupport.StoreToken(_store, "stored-access", TimeSpan.FromHours(1));
        await _cache.EnsureLoadedAsync(CancellationToken.None);
        var signal = new List<bool>();
        using var subscription = _cache.HasCredential.Subscribe(value => { lock (signal) signal.Add(value); });

        await _store.DeleteAsync(NexusSecretKeys.OAuth, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        lock (signal) signal.Should().Equal(true);
        _cache.HasCredential.CurrentValue.Should().BeTrue();
    }

    [Fact]
    public async Task AKeyPinnedByTheEnvironmentIsReportedByThePromptAndNexusIsNeverAsked()
    {
        var overlay = new OverlaySecretStore(_store, new FakeEnvironment((NexusSecretKeys.ApiKeyEnvironmentVariable, "pinned-key")), null,
            new Dictionary<SecretKey, string> { [NexusSecretKeys.ApiKey] = NexusSecretKeys.ApiKeyEnvironmentVariable });
        using var pinned = AuthTestSupport.CreateCache(overlay);
        string? shown = null;
        using var loginManager = CreateLoginManager(PromptTyping("typed-key", error => shown = error), cache: pinned);

        await loginManager.LoginWithApiKeyAsync();

        shown.Should().Be("The API key is set by environment variable NEXUS_API_KEY; unset it to store a different one");
        _seenKeys.Should().NotContain("typed-key");
        (await AuthTestSupport.ReadKey(_store)).Should().BeNull();
    }

    [Fact]
    public async Task LogoutLeavesAnEnvironmentKeyInPlace()
    {
        var overlay = new OverlaySecretStore(_store, new FakeEnvironment((NexusSecretKeys.ApiKeyEnvironmentVariable, "pinned-key")), null,
            new Dictionary<SecretKey, string> { [NexusSecretKeys.ApiKey] = NexusSecretKeys.ApiKeyEnvironmentVariable });
        using var pinned = AuthTestSupport.CreateCache(overlay);
        using var loginManager = CreateLoginManager(cache: pinned);
        (await NextUser(loginManager)).Name.Should().Be("silver");

        await loginManager.Logout();

        (await loginManager.GetIsUserLoggedInAsync()).Should().BeTrue("the variable still holds the key");
    }

    [Fact]
    public async Task AKeyStoredWhileTheStoreIsUnavailableStaysUsableByTheRouter()
    {
        _store.Availability = (SecretUnavailableKind.NoBus, "no session bus");
        var router = AuthTestSupport.CreateRouter(_cache, AuthTestSupport.CreateOAuth(_jobMonitor, new MockHttpMessageHandler()));

        var written = await new ApiKeyMessageFactory(_cache).SetApiKey("session-key");

        written.Should().BeOfType<SecretWriteResult.Unavailable>();
        _cache.ApiKeySource.Should().Be(CredentialSource.Memory);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/graphql");
        await router.ApplyAuthentication(request, CancellationToken.None);
        request.Headers.GetValues("apikey").Should().ContainSingle().Which.Should().Be("session-key");
    }
}
