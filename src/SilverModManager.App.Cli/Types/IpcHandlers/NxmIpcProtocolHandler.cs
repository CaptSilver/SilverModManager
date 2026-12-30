using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Sdk.EventBus;
using SilverModManager.Abstractions.GOG;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Networking.NexusWebApi.Auth;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.Settings;
using R3;

namespace SilverModManager.CLI.Types.IpcHandlers;

/// <summary>
/// a handler for nxm:// urls
/// </summary>
// ReSharper disable once InconsistentNaming
public class NxmIpcProtocolHandler : IIpcProtocolHandler
{
    /// <inheritdoc/>
    public string Protocol => "nxm";

    /// <inheritdoc/>
    public bool IsRegistrationWanted(ISettingsManager settings) => settings.Get<NxmHandlerSettings>().RegisterAsDefaultHandler;

    /// <inheritdoc/>
    public Observable<Unit> RegistrationTurnedOn(ISettingsManager settings)
        => settings.GetChanges<NxmHandlerSettings>().Where(static changed => changed.RegisterAsDefaultHandler).Select(static _ => Unit.Default);

    private readonly ILogger<NxmIpcProtocolHandler> _logger;
    private readonly ILoginManager _loginManager;
    private readonly OAuth _oauth;
    private readonly IGameDomainToGameIdMappingCache _cache;

    private readonly IServiceProvider _serviceProvider;
    private readonly IClient _client;
    private readonly IEventBus _eventBus;
    private readonly ManagedGames? _managedGames;

    /// <summary>
    /// constructor
    /// </summary>
    public NxmIpcProtocolHandler(
        IServiceProvider serviceProvider,
        ILogger<NxmIpcProtocolHandler> logger,
        OAuth oauth,
        IClient client,
        IGameDomainToGameIdMappingCache cache,
        ILoginManager loginManager,
        ManagedGames? managedGames = null)
    {
        _serviceProvider = serviceProvider;
        _eventBus = serviceProvider.GetRequiredService<IEventBus>();

        _logger = logger;
        _oauth = oauth;
        _client = client;
        _cache = cache;
        _loginManager = loginManager;
        _managedGames = managedGames ?? serviceProvider.GetService<ManagedGames>();
    }

    /// <inheritdoc/>
    public async Task Handle(string url, CancellationToken cancel)
    {
        var parsed = NXMUrl.Parse(url);

        // NOTE(erri120): don't log OAuth callbacks, they contain sensitive information
        if (parsed is not NXMOAuthUrl && parsed is not NXMGogAuthUrl) _logger.LogDebug("Received NXM URL: {Url}", parsed.ForLog);
        else _logger.LogDebug("Received URL of type {Type}", parsed.GetType());

        switch (parsed)
        {
            case NXMOAuthUrl oauthUrl:
                _oauth.AddUrl(oauthUrl);
                break;
            case NXMGogAuthUrl gogUrl:
                _client.AuthUrl(gogUrl);
                break;
            case NXMProtocolRegistrationCheck protocolRegistrationTest:
                _eventBus.Send(new CliMessages.TestProtocolRegistration(protocolRegistrationTest.Id));
                break;
            case NXMModUrl modUrl:
                await HandleModUrl(modUrl, cancel);
                break;
            case NXMCollectionUrl collectionUrl:
                await HandleCollectionUrl(collectionUrl, cancel);
                break;
            default:
                _logger.LogWarning("Unknown NXM URL type: {Url}", parsed.ForLog);
                break;
        }
    }

    /// <summary>
    /// Why a download cannot start for want of an account, or null when someone is signed in. Nexus Mods not answering is
    /// its own refusal: reading it as "not logged in" would send a signed-in user to the sign-in page.
    /// </summary>
    private async Task<IFailureReason?> SignInFailure(CancellationToken cancel)
    {
        try
        {
            if (await NexusAccountLookup.User(_loginManager, cancel) is not null) return null;
        }
        catch (LoadoutVerbRefusedException refusal)
        {
            _logger.LogWarning(refusal, "Download failed: the account check got no answer");
            return new FailureReason.Refused(refusal.Message);
        }

        _logger.LogWarning("Download failed: User is not logged in");
        return new FailureReason.NotLoggedIn();
    }

    private async Task HandleCollectionUrl(NXMCollectionUrl collectionUrl, CancellationToken cancel)
    {
        try
        {
            if (await SignInFailure(cancel) is { } signInFailure)
            {
                _eventBus.Send(new CliMessages.CollectionAddFailed(signInFailure));
                return;
            }

            var domain = GameDomain.From(collectionUrl.Game);

            var game = GetManagedGameFor(domain);
            if (game is null)
            {
                _logger.LogWarning("Collection add aborted: {Game} is not a managed game", collectionUrl.Game);
                _eventBus.Send(new CliMessages.CollectionAddFailed(new FailureReason.GameNotManaged(collectionUrl.Game)));
                return;
            }

            var nexusModsLibrary = _serviceProvider.GetRequiredService<NexusModsLibrary>();
            var library = _serviceProvider.GetRequiredService<ILibraryService>();
            var connection = _serviceProvider.GetRequiredService<IConnection>();
            var temporaryFileManager = _serviceProvider.GetRequiredService<TemporaryFileManager>();
            _eventBus.Send(new CliMessages.CollectionAddStarted());

            await using var destination = temporaryFileManager.CreateFile();

            var slug = collectionUrl.Collection.Slug;
            var revision = collectionUrl.Revision;

            var db = connection.Db;
            var list = db.Datoms(
                (NexusModsCollectionLibraryFile.CollectionSlug, slug),
                (NexusModsCollectionLibraryFile.CollectionRevisionNumber, revision)
            );

            if (!list.Select(id => NexusModsCollectionLibraryFile.Load(db, id)).TryGetFirst(x => x.IsValid(), out var collectionFile))
            {
                var downloadJob = nexusModsLibrary.CreateCollectionDownloadJob(destination, collectionUrl.Collection.Slug, collectionUrl.Revision, cancel);
                // The handler opens no loadout and the link names no modlist, so only the domain's loadouts can say.
                var libraryFile = await library.AddDownload(downloadJob, new NxmAcquisition(_cache[domain]));

                if (!libraryFile.TryGetAsNexusModsCollectionLibraryFile(out collectionFile))
                    throw new InvalidOperationException("The library file is not a NexusModsCollectionLibraryFile");
            }

            var collectionRevision = await nexusModsLibrary.GetOrAddCollectionRevision(collectionFile, collectionUrl.Collection.Slug, collectionUrl.Revision, cancel);

            _eventBus.Send(new CliMessages.CollectionAddSucceeded(collectionRevision));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Collection add cancelled by user for {Game}/{Slug}/{Revision}", collectionUrl.Game, collectionUrl.Collection.Slug, collectionUrl.Revision);
        }
        catch (Exception e)
        {
            _eventBus.Send(new CliMessages.CollectionAddFailed(new FailureReason.Unknown(e)));
            throw;
        }
    }

    private async Task HandleModUrl(NXMModUrl modUrl, CancellationToken cancel)
    {
        try
        {
            if (await SignInFailure(cancel) is { } signInFailure)
            {
                _eventBus.Send(new CliMessages.ModDownloadFailed(signInFailure));
                return;
            }

            var nexusModsLibrary = _serviceProvider.GetRequiredService<NexusModsLibrary>();
            var library = _serviceProvider.GetRequiredService<ILibraryService>();

            var domain = GameDomain.From(modUrl.Game);
            var expectedDownloads = _serviceProvider.GetService<IExpectedNexusDownloads>();
            var expected = expectedDownloads?.IsExpected(domain, modUrl.ModId, modUrl.FileId) ?? false;

            // A modlist that expects the file says which of the domain's games it is for, and that wins over the loadouts:
            // the domain alone cannot tell Skyrim SE from Skyrim VR.
            IAcquisitionContext AcquisitionFor() => expectedDownloads is not null && expectedDownloads.TryGetExpectedGame(domain, modUrl.ModId, modUrl.FileId, out var plannedGame)
                ? new GameAcquisition(plannedGame)
                : new NxmAcquisition(_cache[domain]);

            // An expected file is one the app asked the user to download, so the library holding a row for it is no reason to refuse.
            if (!expected)
            {
                var (alreadyDownloaded, items) = await nexusModsLibrary.IsAlreadyDownloaded(modUrl, cancellationToken: cancel);
                if (alreadyDownloaded)
                {
                    _logger.LogInformation("File `{Game}/{ModId}/{FileId}` has already been downloaded and will be skipped", modUrl.Game, modUrl.ModId, modUrl.FileId);
                    // Asking for it again from a game's page makes it that game's file too.
                    var acquisition = AcquisitionFor();
                    foreach (var item in items) await library.Adopt(item.AsLibraryItem(), acquisition);
                    _eventBus.Send(new CliMessages.ModDownloadFailed(new FailureReason.AlreadyExists(items.First().AsLibraryItem().Name)));
                    return;
                }

                var game = GetManagedGameFor(domain);
                if (game is null)
                {
                    _logger.LogWarning("Mod download aborted: {Game} is not a managed game", modUrl.Game);
                    _eventBus.Send(new CliMessages.ModDownloadFailed(new FailureReason.GameNotManaged(modUrl.Game)));
                    return;
                }
            }

            var temporaryFileManager = _serviceProvider.GetRequiredService<TemporaryFileManager>();

            _eventBus.Send(new CliMessages.ModDownloadStarted());

            await using var destination = temporaryFileManager.CreateFile();
            var downloadJob = await nexusModsLibrary.CreateDownloadJob(destination, modUrl, cancellationToken: cancel);

            var libraryFile = await library.AddDownload(downloadJob, AcquisitionFor());

            _eventBus.Send(new CliMessages.ModDownloadSucceeded(libraryFile.AsLibraryItem()));
        }
        catch (OperationCanceledException)
        {
            // User-initiated cancellation should not be treated as an error
            _logger.LogInformation("Mod download cancelled by user for {Game}/{ModId}/{FileId}", modUrl.Game, modUrl.ModId, modUrl.FileId);
            // Don't rethrow OperationCanceledException for user-initiated cancellations
            // Don't send ModDownloadFailed event for user-initiated cancellations
        }
        catch (Exception e)
        {
            _eventBus.Send(new CliMessages.ModDownloadFailed(new FailureReason.Unknown(e)));
            throw;
        }
    }

    private GameInstallation? GetManagedGameFor(GameDomain domain)
    {
        var gameId = _cache[domain];
        var managedGames = _managedGames ?? _serviceProvider.GetRequiredService<ManagedGames>();
        return managedGames
            .Candidates(game => game.NexusModsGameId == gameId)
            .FirstOrDefault()?.Installation;
    }
}
