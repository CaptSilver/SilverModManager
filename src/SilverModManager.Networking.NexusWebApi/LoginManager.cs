using System.Diagnostics;
using System.Net;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.DTOs.OAuth;
using SilverModManager.Abstractions.Secrets;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.NexusWebApi.Auth;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Threading;
using R3;

namespace SilverModManager.Networking.NexusWebApi;
using UserInDb = SilverModManager.Abstractions.NexusModsLibrary.Models.User;

/// <summary>
/// Component for handling login and logout from the Nexus Mods
/// </summary>
[PublicAPI]
public sealed class LoginManager : IDisposable, ILoginManager
{
    private readonly ILogger<LoginManager> _logger;
    private readonly OAuth _oauth;
    private readonly NexusCredentialCache _credentials;
    private readonly NexusApiClient _nexusApiClient;
    private readonly IAuthenticatingMessageFactory _msgFactory;
    private readonly IApiKeyPrompt _apiKeyPrompt;
    private readonly TimeProvider _timeProvider;

    private readonly BehaviorSubject<UserInfo?> _userInfo = new(initialValue: null);

    /// <inheritdoc/>
    public Observable<UserInfo?> UserInfoObservable => _userInfo;

    /// <inheritdoc/>
    public UserInfo? UserInfo => _cachedUserInfo.Get();

    private readonly IDisposable _observeDatomDisposable;
    private readonly CancellationTokenSource _shutdown = new();

    // Read once: a check failing while Dispose runs would otherwise touch the disposed source.
    private readonly CancellationToken _shutdownToken;
    private int _disposed;

    // Timing Constants
    
    /// <summary>
    /// How long UserInfo is cached before requiring refresh (in minutes).
    /// </summary>
    private const int CacheExpiryMinutes = 60;

    /// <summary>
    /// How often to proactively refresh UserInfo to prevent cache expiry (in minutes).
    /// Must be less than CacheExpiryMinutes to prevent cache expiration.
    /// </summary>
    private const int PeriodicRefreshIntervalMinutes = 59;

    /// <summary>
    /// Maximum number of retry attempts when refreshing UserInfo fails.
    /// </summary>
    private const int MaxRefreshRetries = 3;

    /// <summary>
    /// Initial delay between retry attempts when refreshing UserInfo fails (in seconds).
    /// </summary>
    private const int InitialRetryDelaySeconds = 3;

    /// <summary>
    /// Constructor.
    /// </summary>
    public LoginManager(
        IConnection conn,
        NexusApiClient nexusApiClient,
        IAuthenticatingMessageFactory msgFactory,
        OAuth oauth,
        NexusCredentialCache credentials,
        IApiKeyPrompt apiKeyPrompt,
        TimeProvider timeProvider,
        ILogger<LoginManager> logger)
    {
        _timeProvider = timeProvider;
        _shutdownToken = _shutdown.Token;
        _oauth = oauth;
        _credentials = credentials;
        _apiKeyPrompt = apiKeyPrompt;
        _conn = conn;
        _msgFactory = msgFactory;
        _nexusApiClient = nexusApiClient;
        _logger = logger;

        // Signed in means the cache holds a token or a key. It is one signal for both, so clearing the token
        // while a key stays does not evict the user info.
        _observeDatomDisposable = credentials.HasCredential
            .DistinctUntilChanged()
            .SubscribeAwait(async (hasValue, cancellationToken) =>
            {
                AccountChanged();
                var version = Volatile.Read(ref _accountVersion);
                if (!hasValue)
                {
                    _cachedUserInfo.Evict();
                    _userInfo.OnNext(value: null);
                }
                else
                {
                    UserInfo? userInfo;
                    try
                    {
                        userInfo = await Verify(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // The subscription itself ended; nothing left to check.
                        return;
                    }
                    catch (Exception e)
                    {
                        // An HttpClient timeout also arrives as a cancellation. A failed check says nothing about
                        // the account, so it is not published as signed out; the next refresh tries again.
                        _logger.LogWarning(e, "Unable to verify the stored credentials (status {Status})", StatusOf(e));

                        // Nothing else re-emits when the window already has focus, so the next focus gain or the hourly
                        // refresh could be an hour away. Not awaited: the credential stream must keep moving meanwhile.
                        if (!IsDefiniteRejection(e)) _ = RetryStartupCheck(version, _shutdownToken);
                        return;
                    }

                    // An account found is published by Verify. Only "no account" is left to report, unless a key
                    // verified while this check was in flight already filled the cache.
                    if (userInfo is null && _cachedUserInfo.Get() is null) _userInfo.OnNext(value: null);
                }
            }, awaitOperation: AwaitOperation.Sequential, configureAwait: false);

        // The cache loads on first use. Start it now so a host that never ran the start-up priming still
        // signs the stored credential in without anyone asking.
        _ = LoadCredentialsAsync();

        // Set up periodic refresh to prevent cache expiry
        _periodicRefreshDisposable = Observable
            .Timer(TimeSpan.FromMinutes(PeriodicRefreshIntervalMinutes), TimeSpan.FromMinutes(PeriodicRefreshIntervalMinutes))
            .SubscribeAwait(async (_, cancellationToken) =>
            {
                await TryRefreshUserInfoSafely(cancellationToken, "periodic update");
            }, configureAwait: false);
    }

    private static bool IsDefiniteRejection(Exception e) =>
        e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    /// <summary>
    /// How long to wait before each further try at the check that failed at startup. Each wait is three times the last,
    /// and the list ends, so a Nexus outage costs a handful of requests rather than a steady drip.
    /// </summary>
    private static readonly TimeSpan[] StartupRetryDelays =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(270)];

    /// <summary>
    /// Asks again after a failed startup check, with growing waits, until an account is cached, the account changes (sign-out
    /// or a different credential), Nexus Mods rejects the credential, or the delays run out.
    /// </summary>
    private async Task RetryStartupCheck(long version, CancellationToken cancellationToken)
    {
        foreach (var delay in StartupRetryDelays)
        {
            try
            {
                await Task.Delay(delay, _timeProvider, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // A later sign-in, sign-out or focus refresh owns the state now.
            if (version != Volatile.Read(ref _accountVersion) || !_credentials.HasCredential.CurrentValue)
            {
                _logger.LogDebug("Stopped retrying the startup check: the account changed");
                return;
            }
            if (_cachedUserInfo.Get() is not null) return;

            try
            {
                // An account found is published by Verify; a credential that names no account leaves nothing to retry.
                await Verify(cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Dispose ran mid-check and tore the semaphore down under it.
                return;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Retried startup check failed (status {Status})", StatusOf(e));
                if (IsDefiniteRejection(e)) return;
            }
        }

        _logger.LogWarning("Giving up on the startup check; the next window focus or hourly refresh tries again");
    }

    private async Task LoadCredentialsAsync()
    {
        try
        {
            await _credentials.EnsureLoadedAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to load the stored Nexus credentials");
        }
    }

    private readonly CachedObject<UserInfo> _cachedUserInfo = new(TimeSpan.FromMinutes(CacheExpiryMinutes));
    private readonly SemaphoreSlim _verifySemaphore = new(initialCount: 1, maxCount: 1);
    private readonly object _apiKeyLoginLock = new();
    private Task? _apiKeyLogin;
    private readonly IDisposable _periodicRefreshDisposable;
    private readonly IConnection _conn;

    private async ValueTask<UserInfo?> Verify(CancellationToken cancellationToken)
    {
        var cachedValue = _cachedUserInfo.Get();
        if (cachedValue is not null) return cachedValue;

        return await FetchUserInfo(cancellationToken, forceFetch: false);
    }

    /// <summary>
    /// Asks Nexus Mods who is signed in and, when it answers with an account, replaces the cache and publishes it.
    /// A failed request throws and leaves the cache as it was. <paramref name="forceFetch"/> skips the cached value
    /// without evicting it, so readers keep the old account while the request runs.
    /// </summary>
    private async ValueTask<UserInfo?> FetchUserInfo(CancellationToken cancellationToken, bool forceFetch)
    {
        using var _ = await _verifySemaphore.WaitAsyncDisposable(cancellationToken);
        if (!forceFetch)
        {
            var cachedValue = _cachedUserInfo.Get();
            if (cachedValue is not null) return cachedValue;
        }

        // The check can take a while. If the account changes meanwhile (sign-in, sign-out), what it found belongs
        // to the old credential and must not be published over the new state, so it is dropped and asked again.
        for (var attempt = 0; attempt < MaxStaleVerifyAttempts; attempt++)
        {
            var version = Volatile.Read(ref _accountVersion);

            var isAuthenticated = await _msgFactory.IsAuthenticated();
            if (!isAuthenticated) return null;

            var userInfo = await _msgFactory.Verify(_nexusApiClient, cancellationToken);
            if (version != Volatile.Read(ref _accountVersion))
            {
                _logger.LogTrace("Discarding a user check that finished after the account changed");
                continue;
            }

            // No account (no credential route) must not wipe a user cached from another credential.
            if (userInfo is null) return null;

            _cachedUserInfo.Store(userInfo);
            _logger.LogDebug("Cached the Nexus account {Name} ({Role})", userInfo.Name, userInfo.UserRole);

            // The row is a convenience for later lookups; the cache and the published value are the account. A write that
            // fails must not leave the two out of step, or a later check serves the cached account that was never published.
            await TryAddUserToDb(userInfo);
            _userInfo.OnNext(userInfo);
            return userInfo;
        }

        // Still changing underneath us; whatever the newer flow cached is the answer.
        return _cachedUserInfo.Get();
    }

    /// <summary>
    /// Bumped whenever the signed-in account may have changed, so a check that started earlier can tell its result is stale.
    /// </summary>
    private long _accountVersion;

    private const int MaxStaleVerifyAttempts = 3;

    private void AccountChanged() => Interlocked.Increment(ref _accountVersion);

    private async Task RefreshUserInfoWithRetry(CancellationToken cancellationToken)
    {
        const int maxRetries = MaxRefreshRetries;
        var delay = TimeSpan.FromSeconds(InitialRetryDelaySeconds);

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                // The cached account stays in place until the new one arrives, so IsPremium keeps reading it
                // while the request runs and after a failed one.
                var userInfo = await FetchUserInfo(cancellationToken, forceFetch: true);

                if (userInfo is null)
                    _logger.LogDebug("No Nexus account to refresh; keeping the cached user info");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation requested, exit gracefully
                return;
            }
            catch (NexusRateLimitedException ex)
            {
                // Asking again straight away only feeds the limit that just refused us.
                _logger.LogWarning("Nexus Mods is limiting requests; not refreshing the account now ({Message})", ex.Message);
                return;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // A definite answer, not a transient failure; asking again only adds traffic.
                _logger.LogWarning("Nexus Mods rejected the stored credential (status {Status}); not retrying", StatusOf(ex));
                return;
            }
            catch (Exception ex)
            {
                // An HttpClient timeout lands here too: it is a failed request, not a cancellation.
                _logger.LogWarning(ex, "Error refreshing user info, attempt {Attempt}/{MaxAttempts} (status {Status})",
                    attempt + 1, maxRetries, StatusOf(ex));

                if (attempt == maxRetries - 1) break;

                // Exponential backoff: 3s, then 6s.
                var exponentialDelay = TimeSpan.FromMilliseconds(
                    delay.TotalMilliseconds * Math.Pow(2, attempt));
                await Task.Delay(exponentialDelay, _timeProvider, cancellationToken);
            }
        }

        _logger.LogWarning("Failed to refresh user info after {MaxAttempts} attempts", maxRetries);
    }

    private static string StatusOf(Exception e) => e is HttpRequestException { StatusCode: { } status } ? ((int)status).ToString() : "none";

    private async Task TryRefreshUserInfoSafely(CancellationToken cancellationToken, string context)
    {
        try
        {
            // A credential is enough: a failed start-up check leaves the cache empty, and only a refresh fills it again.
            if (_credentials.HasCredential.CurrentValue)
                await RefreshUserInfoWithRetry(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh user info during {Context}", context);
        }
    }

    private async ValueTask TryAddUserToDb(UserInfo userInfo)
    {
        try
        {
            await AddUserToDb(userInfo);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to save the Nexus account {Name} to the database", userInfo.Name);
        }
    }

    private async ValueTask AddUserToDb(UserInfo userInfo)
    {
        using var tx = _conn.BeginTransaction();

        var existingDatoms = _conn.Db.Datoms(UserInDb.NexusId, userInfo.UserId.Value);
        Debug.Assert(existingDatoms.Count <= 1, "ID should be unique");

        EntityId entityId;
        if (existingDatoms.TryGetFirst(out var existingDatom))
        {
            entityId = existingDatom.E;
        }
        else
        {
            entityId = tx.TempId();
            tx.Add(entityId, UserInDb.NexusId, userInfo.UserId.Value);
        }

        tx.Add(entityId, UserInDb.Name, userInfo.Name);

        if (userInfo.AvatarUrl is not null)
            tx.Add(entityId, UserInDb.AvatarUri, userInfo.AvatarUrl);

        await tx.Commit();
    }

    /// <inheritdoc />
    public ValueTask<UserInfo?> GetUserInfoAsync(CancellationToken token) => Verify(token);

    /// <inheritdoc />
    public async Task<bool> GetIsUserLoggedInAsync(CancellationToken token = default)
    {
        return await GetUserInfoAsync(token) is not null;
    }

    /// <summary>
    /// Enables automatic refresh of user info based on an observable boolean trigger.
    /// </summary>
    /// <param name="triggerObservable">Observable that triggers refresh when true</param>
    /// <returns>IDisposable to stop the refresh subscription</returns>
    public IDisposable RefreshOnObservable(Observable<bool> triggerObservable)
    {
        return triggerObservable
            .DistinctUntilChanged()
            .Where(isActive => isActive)
            .SubscribeAwait(async (_, cancellationToken) =>
            {
                await TryRefreshUserInfoSafely(cancellationToken, "window focus");
            }, configureAwait: false);
    }

    /// <summary>
    /// Show a browser and log into Nexus Mods
    /// </summary>
    /// <param name="token"></param>
    public async Task LoginAsync(CancellationToken token = default)
    {
        // OAuth needs a client id registered for this app. Without one the key dialog is the only
        // way in, so go straight to it instead of starting a flow that refuses.
        if (!_oauth.HasClientId)
        {
            await LoginWithApiKeyAsync(token);
            return;
        }

        JwtTokenReply? jwtToken;
        try
        {
            jwtToken = await _oauth.AuthorizeRequest(token);
        }
        catch (TaskCanceledException e)
        {
            _logger.LogError(e, "Unable to login: task was canceled");
            return;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while logging in");
            return;
        }
        
        if (jwtToken is null)
        {
            _logger.LogError("Invalid new token in Login Manager");
            return;
        }
        
        var newToken = NexusOAuthToken.FromReply(jwtToken);
        if (newToken is null)
        {
            _logger.LogError("Invalid new token data");
            return;
        }

        AccountChanged();
        var result = await _credentials.SetTokenAsync(newToken, CancellationToken.None);
        AccountChanged();
        if (result is not SecretWriteResult.Written)
            _logger.LogWarning("The OAuth token was not saved ({Result}); it is used until the app closes", Describe(result));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Exceptions from the prompt propagate: a host with nobody to ask must fail loudly.
    /// </remarks>
    public Task LoginWithApiKeyAsync(CancellationToken token = default)
    {
        // Callers that arrive while the dialog is open wait on that one. Overlays are shown one at a
        // time, so a second dialog would only queue up and reappear after the first was dismissed.
        // The shared login ignores the caller's token: the dialog stays up when one caller gives
        // up, and the key typed into it still has to be stored for the others.
        Task<Task>? start = null;
        Task login;
        lock (_apiKeyLoginLock)
        {
            if (_apiKeyLogin is not { IsCompleted: false })
            {
                start = new Task<Task>(PromptForApiKeyAndStoreAsync);
                _apiKeyLogin = start.Unwrap();
            }

            login = _apiKeyLogin;
        }

        // Started outside the lock: showing the dialog dispatches to the UI thread, which may be
        // waiting on this lock.
        start?.RunSynchronously();
        return login.WaitAsync(token);
    }

    private async Task PromptForApiKeyAndStoreAsync()
    {
        // The key is checked against Nexus Mods while the dialog is open and stored only once it
        // passes. Storing first and verifying afterwards let an unchecked key win over a working
        // OAuth session (a stored key beats the token) for as long as the cached user was served.
        UserInfo? verified = null;
        var key = (await _apiKeyPrompt.PromptAsync(async (typed, cancellationToken) =>
        {
            verified = null;

            // A key supplied from outside wins over any stored one, so a typed key would silently do nothing.
            await _credentials.EnsureLoadedAsync(cancellationToken);
            if (_credentials.PinnedApiKeySource is { } pinned) return PinnedKeyMessage(pinned);

            try
            {
                var response = await _nexusApiClient.Validate(typed.Trim(), cancellationToken);
                verified = ApiKeyMessageFactory.ToUserInfo(response.Data);
                return null;
            }
            catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning(e, "Nexus Mods rejected the API key");
                return "Nexus Mods did not accept this API key. Check that it was copied completely.";
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient reports its timeout as a cancellation; nobody cancelled the dialog.
                _logger.LogWarning(e, "Timed out verifying the API key");
                return "Nexus Mods did not answer in time. Try again.";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Unable to verify the API key");
                return $"Could not check the API key with Nexus Mods: {e.Message}";
            }
        }, CancellationToken.None))?.Trim();

        if (string.IsNullOrEmpty(key) || verified is null) return;

        // Publish the verified account first so the credential observer, which fires once the key
        // lands, finds it cached instead of asking again, and so it replaces any earlier user. The
        // semaphore makes a check still running against the old credential store its result first.
        using var _ = await _verifySemaphore.WaitAsyncDisposable(CancellationToken.None);
        AccountChanged();
        _cachedUserInfo.Store(verified);
        _userInfo.OnNext(verified);
        var stored = await _credentials.SetApiKeyAsync(key, CancellationToken.None);
        if (stored is not SecretWriteResult.Written)
            _logger.LogWarning("The API key was not saved ({Result}); it is used until the app closes", Describe(stored));
        await TryAddUserToDb(verified);
    }

    /// <summary>
    ///  Log out of Nexus Mods
    /// </summary>
    public async Task Logout()
    {
        AccountChanged();
        var result = await _credentials.ClearAsync(CancellationToken.None);
        AccountChanged();
        if (result is not SecretWriteResult.Written)
            _logger.LogWarning("Not every credential was removed on sign-out ({Result})", Describe(result));

        // A key supplied from outside survives a sign-out and keeps the user signed in.
        if (!_credentials.HasCredential.CurrentValue) _cachedUserInfo.Evict();
    }

    /// <summary>
    /// What the dialog and the <c>nexus-api-key</c> verb say when the key cannot be replaced.
    /// </summary>
    internal static string PinnedKeyMessage(string source) => $"The API key is set by {source}; unset it to store a different one";

    private static string Describe(SecretWriteResult result) => result switch
    {
        SecretWriteResult.Unavailable unavailable => $"{unavailable.Kind}: {unavailable.Reason}",
        SecretWriteResult.ReadOnly readOnly => $"set by {readOnly.Source}",
        _ => "written",
    };

    /// <inheritdoc />
    public async Task<bool> EnsureLoggedIn(string message, CancellationToken token = default)
    {
        if (await GetIsUserLoggedInAsync(token)) return true;
        
        // TODO: Improve this to show a special dialog to inform the user they need to log in to perform the operation
        // https://github.com/Nexus-Mods/NexusMods.App/issues/2562
        _logger.LogWarning("This operation requires login: {Message}", message);
        await LoginAsync(token);
        return await GetIsUserLoggedInAsync(token);
    }
    
    
    /// <inheritdoc/>
    public void Dispose()
    {
        // Tests and hosts dispose twice; the second call has nothing left to stop.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _verifySemaphore.Dispose();
        _observeDatomDisposable.Dispose();
        _periodicRefreshDisposable.Dispose();
        _shutdown.Dispose();
    }
}
