using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Steam;
using SilverModManager.Abstractions.Steam.DTOs;
using SilverModManager.Abstractions.Steam.Values;
using SilverModManager.Networking.Steam.DTOs;
using SilverModManager.Networking.Steam.Exceptions;
using NexusMods.Paths;
using SilverModManager.Sdk.IO;
using Polly;
using Polly.Retry;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;

namespace SilverModManager.Networking.Steam;

/// <summary>
/// Base class for a Steam session. Steam works in a rather strange way. Internally it communicates
/// via websockets. This means that many of the operations require sending a message, then listening
/// on a separate callback handler for the response. This class attempts to abstract this process and
/// provide a cleaner interface for other parts of the app.
/// </summary>
public class Session : ISteamSession
{
    private volatile bool _isConnected;
    private volatile bool _isLoggedOn;
    private ExceptionDispatchInfo? _loginFailure;

    internal readonly ILogger<Session> _logger;
    private readonly IAuthInterventionHandler _handler;

    /// <summary>
    /// The handler of the <see cref="Connect(IAuthInterventionHandler, CancellationToken)"/> call that started the login
    /// in progress, or null. A verb brings its own terminal; the registered handler serves everything else.
    /// </summary>
    private IAuthInterventionHandler? _loginHandler;

    /// <summary>
    /// Base steam component, this is used for communicating with the Steam network.
    /// </summary>
    private readonly SteamClient _steamClient;
    
    /// <summary>
    /// The component used for user related operations.
    /// </summary>
    private readonly SteamUser _steamUser;
    
    /// <summary>
    /// The component used for getting information about apps (games)
    /// </summary>
    private readonly SteamApps _steamApps;
    
    /// <summary>
    /// Component for getting content information (actual game data)
    /// </summary>
    private readonly SteamContent _steamContent;
    
    /// <summary>
    /// CDN data, used to get download locations for game data.
    /// </summary>
    private readonly Client _cdnClient;

    private readonly CallbackManager _callbacks;
    private readonly ISteamConnection _connection;
    private readonly IAuthStorage _authStorage;
    private readonly CDNPool _cdnPool;

    private ConcurrentDictionary<(AppId, DepotId), byte[]> _depotKeys = new();
    private ConcurrentDictionary<(AppId, DepotId, ManifestId, string Branch), ulong> _manifestRequestCodes = new();
    internal readonly ResiliencePipeline _pipeline;

    /// <summary>
    /// The transport calls <see cref="ConnectedAsync"/> makes on SteamKit, split out so the connect/reconnect loop
    /// can be exercised without opening a live socket to Steam.
    /// </summary>
    internal interface ISteamConnection
    {
        bool IsConnected { get; }
        void Connect();
        void Disconnect();
        void DrainCallbacks();
        Task RunWaitCallbackAsync(CancellationToken cancellationToken);
    }

    private sealed class SteamKitConnection(SteamClient client, CallbackManager callbacks) : ISteamConnection
    {
        public bool IsConnected => client.IsConnected;
        public void Connect() => client.Connect();
        public void Disconnect() => client.Disconnect();
        public void DrainCallbacks()
        {
            while (client.GetCallback() is not null) { }
        }
        public Task RunWaitCallbackAsync(CancellationToken cancellationToken) => callbacks.RunWaitCallbackAsync(cancellationToken);
    }

    public Session(ILogger<Session> logger, IAuthInterventionHandler handler, IAuthStorage storage)
        : this(logger, handler, storage, connection: null)
    {
    }

    internal Session(ILogger<Session> logger, IAuthInterventionHandler handler, IAuthStorage storage, ISteamConnection? connection)
    {
        _logger = logger;
        _handler = handler;
        _authStorage = storage;

        var steamConfiguration = SteamConfiguration.Create(configurator =>
        {
            // The client will dispose of these on its own
            configurator.WithHttpClientFactory(_ => new HttpClient());
        });
        _steamClient = new SteamClient(steamConfiguration);
        _steamUser = RequireHandler<SteamUser>(_steamClient);
        _steamApps = RequireHandler<SteamApps>(_steamClient);
        _steamContent = RequireHandler<SteamContent>(_steamClient);
        _cdnClient = new Client(_steamClient);
        _cdnPool = new CDNPool(this);
        
        // Some parts of this interface use callbacks instead of more natural async methods. So we need to register
        // those callbacks here.
        _callbacks = new CallbackManager(_steamClient);
        _connection = connection ?? new SteamKitConnection(_steamClient, _callbacks);
        _callbacks.Subscribe(WrapAsync<SteamClient.ConnectedCallback>(ConnectedCallback));
        // Not wrapped in Task.Run: the waiter in ConnectedAsync returns from RunWaitCallbackAsync as soon as these
        // handlers return, and it has to find the logon or disconnect outcome already stored.
        _callbacks.Subscribe<SteamClient.DisconnectedCallback>(callback => HandleDisconnect(callback.UserInitiated));
        _callbacks.Subscribe<SteamUser.LoggedOnCallback>(callback => HandleLogon(callback.Result, callback.ExtendedResult));
        _callbacks.Subscribe(WrapAsync<SteamApps.LicenseListCallback>(LicenseListCallback));

        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions())
            .AddTimeout(TimeSpan.FromSeconds(10))
            .Build();
    }

    /// <summary>
    /// The Steam Content module
    /// </summary>
    internal SteamContent Content => _steamContent;
    
    /// <summary>
    /// The CDN client, used for downloading game data.
    /// </summary>
    internal Client CDNClient => _cdnClient;
    
    /// <summary>
    /// The CDN pool, used for downloading game data.
    /// </summary>
    internal CDNPool CDNPool => _cdnPool;

    private Task LicenseListCallback(SteamApps.LicenseListCallback arg)
    {
        return Task.CompletedTask;
    }
    
    internal bool IsLoggedOn => _isLoggedOn;

    internal Exception? LoginFailure => Volatile.Read(ref _loginFailure)?.SourceException;

    /// <summary>
    /// Records the outcome of a logon. Runs inline on the callback pump and does no awaiting, so the result is
    /// visible to the waiter before its wait returns.
    /// </summary>
    internal void HandleLogon(EResult result, EResult extendedResult)
    {
        var rejection = LogonRejection.For(result);
        if (rejection is null)
        {
            _isConnected = true;
            _isLoggedOn = true;
            _logger.LogInformation("Logged on to Steam network.");
            return;
        }

        // Without this the waiter in ConnectedAsync would spin until some unrelated callback arrived, and a
        // rejected token used to be reported as a success. Hand the failure over and disconnect so it wakes up.
        _logger.LogWarning("Steam rejected the logon: {Result} ({ExtendedResult})", result, extendedResult);
        Volatile.Write(ref _loginFailure, ExceptionDispatchInfo.Capture(rejection));
        _isLoggedOn = false;
        _isConnected = false;
        _connection.Disconnect();
    }

    /// <summary>
    /// Records a disconnect from Steam. Runs inline on the callback pump so the waiter in
    /// <see cref="ConnectedAsync"/> sees the cleared state and any connect failure before its next wait.
    /// </summary>
    internal void HandleDisconnect(bool userInitiated = false)
    {
        var wasLoggedOn = _isLoggedOn;
        _isLoggedOn = false;
        _isConnected = false;
        _logger.LogInformation("Disconnected from Steam network.");

        if (!wasLoggedOn)
        {
            // Keep an earlier login failure (e.g. rejected token or unavailable keyring) that triggered this disconnect.
            var reason = userInitiated
                ? "Disconnected from Steam before sign-in completed."
                : "Could not reach Steam. Try again in a moment.";
            Interlocked.CompareExchange(
                ref _loginFailure,
                ExceptionDispatchInfo.Capture(new SteamLoginException(reason)),
                null);
        }
    }
    
    private async Task ConnectedCallback(SteamClient.ConnectedCallback callback)
    {
        _isConnected = true;
        try
        {
            await new SteamLogin(_authStorage, new SteamKitAuthenticator(this, ActiveHandler), _logger, Environment.GetEnvironmentVariable).RunAsync();
        }
        catch (Exception ex)
        {
            // This runs detached from the caller, so an exception left here would vanish and leave ConnectedAsync
            // waiting forever. Hand it over instead; disconnecting delivers a callback so the waiter wakes up and
            // sees it, and the next ConnectedAsync starts a fresh connection.
            _logger.LogWarning(ex, "Steam login failed");
            Volatile.Write(ref _loginFailure, ExceptionDispatchInfo.Capture(ex));
            _isConnected = false;
            _connection.Disconnect();
        }
    }

    /// <summary>
    /// Runs the authentication steps against the real Steam network.
    /// </summary>
    private sealed class SteamKitAuthenticator(Session session, IAuthInterventionHandler handler) : ISteamAuthenticator
    {
        public async Task<SteamCredentials> AuthenticateWithPasswordAsync(string username, string password)
        {
            var authSession = await session._steamClient.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = username,
                Password = password,
            });

            var pollResponse = await authSession.PollingWaitForResultAsync();
            return new SteamCredentials(pollResponse.AccountName, pollResponse.RefreshToken);
        }

        public async Task<SteamCredentials> AuthenticateWithQrAsync()
        {
            var authSession = await session._steamClient.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails());

            // Steam swaps the code for a fresh one every half minute or so; the callback runs on SteamKit's own thread,
            // so the handler is the one captured when the login began, not whatever is current by then.
            using var qr = new QrPresenter(handler, () => authSession.ChallengeURL);
            authSession.ChallengeURLChanged = qr.Show;

            qr.Show();
            var pollResponse = await authSession.PollingWaitForResultAsync();
            return new SteamCredentials(pollResponse.AccountName, pollResponse.RefreshToken);
        }

        public void LogOn(SteamCredentials credentials) => session._steamUser.LogOn(new SteamUser.LogOnDetails
        {
            Username = credentials.AccountName,
            AccessToken = credentials.RefreshToken,
        });
    }

    // SteamClient registers these handlers itself; a missing one means the SteamKit version changed its defaults.
    private static T RequireHandler<T>(SteamClient client) where T : ClientMsgHandler =>
        client.GetHandler<T>() ?? throw new InvalidOperationException($"SteamClient has no {typeof(T).Name} handler registered");

    /// <summary>
    /// Wraps an async action in a synchronous action.
    /// </summary>
    private Action<T> WrapAsync<T>(Func<T, Task> action)
    {
        return arg => Task.Run(async () => await action(arg));
    }

    /// <inheritdoc />
    public async Task Connect(CancellationToken token)
    {
        await ConnectedAsync(token);
    }

    /// <inheritdoc />
    public async Task Connect(IAuthInterventionHandler handler, CancellationToken token)
    {
        using var scope = BeginLogin(handler);
        await ConnectedAsync(token);
    }

    /// <inheritdoc />
    public void LogOff()
    {
        if (!_isLoggedOn && !_isConnected && !_connection.IsConnected) return;
        _logger.LogInformation("Logging off Steam: the stored login was forgotten.");
        _isLoggedOn = false;
        _isConnected = false;
        _connection.Disconnect();
    }

    /// <summary>
    /// The handler that shows a QR code for the login in progress: the one its caller brought, else the registered one.
    /// </summary>
    internal IAuthInterventionHandler ActiveHandler => Volatile.Read(ref _loginHandler) ?? _handler;

    /// <summary>
    /// Makes <paramref name="handler"/> the one the login started now shows its QR code through, until the scope is
    /// disposed. A login already under way keeps the handler it began with: a second caller joins it rather than
    /// moving its code to another terminal.
    /// </summary>
    internal IDisposable BeginLogin(IAuthInterventionHandler handler)
    {
        var owned = Interlocked.CompareExchange(ref _loginHandler, handler, null) is null;
        return new LoginScope(owned ? this : null, handler);
    }

    private sealed class LoginScope(Session? owner, IAuthInterventionHandler handler) : IDisposable
    {
        public void Dispose()
        {
            if (owner is not null) Interlocked.CompareExchange(ref owner._loginHandler, null, handler);
        }
    }

    public async Task<ProductInfo> GetProductInfoAsync(AppId appId, CancellationToken cancellationToken = default)
    {
        await ConnectedAsync(cancellationToken);

        var jobs = await _steamApps.PICSGetProductInfo(new SteamApps.PICSRequest(appId.Value), null);
        if (jobs.Failed) throw new Exception($"Failed to get product info for app `{appId}`");

        var results = jobs.Results;
        if (results is null || results.Count == 0) throw new Exception($"Found no product info for app `{appId}`");

        return ProductInfoParser.Parse(results[0]);
    }

    /// <summary>
    /// Performs a login if required, returns once the login is complete
    /// </summary>
    private async Task ConnectedAsync(CancellationToken cancellationToken)
    {
        if (!_isConnected || !_connection.IsConnected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Callbacks only pump while ConnectedAsync is waiting, so an idle drop leaves stale flags and an
            // unconsumed DisconnectedCallback behind. Clear both before reconnecting so the old disconnect does
            // not fail the fresh attempt.
            _isLoggedOn = false;
            _isConnected = false;
            Volatile.Write(ref _loginFailure, null);
            _connection.DrainCallbacks();
            _connection.Connect();
        }
        
        while (!_isLoggedOn)
        {
            Volatile.Read(ref _loginFailure)?.Throw();
            await _connection.RunWaitCallbackAsync(cancellationToken);
        }
    }

    public async Task<ulong> GetManifestRequestCodeAsync(AppId appId, DepotId depotId, ManifestId manifestId, string branch, CancellationToken cancellationToken = default)
    {
        if (_manifestRequestCodes.TryGetValue((appId, depotId, manifestId, branch), out var found))
            return found;
        await ConnectedAsync(cancellationToken);
        
        var requestCodeResult = await _steamContent.GetManifestRequestCode(depotId.Value, appId.Value, manifestId.Value, branch);
        if (requestCodeResult == 0)
        {
            _logger.LogWarning("Failed to get request code for depot {0} manifest {1}", depotId.Value, manifestId.Value);
            throw new FailedToGetRequestCode(appId, depotId, manifestId);
        }

        _logger.LogInformation("Got request code depot {1} manifest {2}", depotId.Value, manifestId.Value);

        _manifestRequestCodes.TryAdd((appId, depotId, manifestId, branch), requestCodeResult);
        return requestCodeResult;
    }
    
    /// <summary>
    /// Get a depot decryption key for a given depot.
    /// </summary>
    public async Task<byte[]> GetDepotKey(AppId appId, DepotId depotId, CancellationToken cancellationToken = default)
    {
        // Try to get the cached key first
        
        if (_depotKeys.TryGetValue((appId, depotId), out var keyBytes))
            return keyBytes;
        await ConnectedAsync(cancellationToken);
        
        var key = await _steamApps.GetDepotDecryptionKey(depotId.Value, appId.Value);
        if (key.Result != EResult.OK)
        {
            _logger.LogWarning("Failed to get depot key for depot `{DepotId}`", depotId.Value);
            throw new Exception($"Failed to get depot key for depot `{depotId.Value}`");
        }

        _logger.LogInformation("Got depot key for depot `{DepotId}`", depotId.Value);
        _depotKeys.TryAdd((appId, depotId), key.DepotKey);
        
        return key.DepotKey;
    }

    public async Task<Manifest> GetManifestContents(AppId appId, DepotId depotId, ManifestId manifestId, string branch, CancellationToken token = default)
    {
        await ConnectedAsync(token);
        return await _pipeline.ExecuteAsync(async token => await _cdnPool.GetManifestContents(appId, depotId, manifestId,
                branch, token
            ), token
        );
    }

    public Stream GetFileStream(AppId appId, Manifest manifest, RelativePath file)
    {
        var chunkedProvider = new DepotChunkProvider(this, appId, manifest.DepotId,
            manifest, file
        );
        // 48 1MB chunks, 32 preloaded
        return new ChunkedStream<DepotChunkProvider>(chunkedProvider, capacity: 48, preFetch: 32);
    }
}
