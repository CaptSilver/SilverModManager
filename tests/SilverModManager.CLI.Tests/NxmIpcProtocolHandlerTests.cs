using System.Text.Json;
using DynamicData.Kernel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.CLI.Types.IpcHandlers;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Networking.NexusWebApi.Auth;
using SilverModManager.Abstractions.GOG;
using SilverModManager.Sdk;
using SilverModManager.Sdk.EventBus;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk.Settings;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Library;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Library;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// What the nxm:// handler does when the account check cannot reach Nexus Mods: a link is answered with a readable failure
/// instead of an exception, and a sign-in callback never waits on the account at all.
/// </summary>
public class NxmIpcProtocolHandlerTests
{
    private const string ModLink = "nxm://skyrim/mods/123/files/456?key=key&expires=1676541088&user_id=12345";
    private const string CollectionLink = "nxm://skyrim/collections/slug/revisions/42";
    private const string OAuthCallback = "nxm://oauth/callback?code=code&state=state";

    private readonly IEventBus _events = Substitute.For<IEventBus>();
    private readonly ILoginManager _login = Substitute.For<ILoginManager>();

    private NxmIpcProtocolHandler Handler(ILogger<NxmIpcProtocolHandler>? logger = null)
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IEventBus)).Returns(_events);
        var oauth = new OAuth(Substitute.For<IJobMonitor>(), NullLogger<OAuth>.Instance, new HttpClient(), Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Substitute.For<ISettingsManager>());
        return new NxmIpcProtocolHandler(services, logger ?? NullLogger<NxmIpcProtocolHandler>.Instance, oauth, Substitute.For<IClient>(), Substitute.For<IGameDomainToGameIdMappingCache>(), _login);
    }

    private void NexusIsDown()
    {
        _login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Throws(new HttpRequestException("Connection refused"));
        _login.GetIsUserLoggedInAsync(Arg.Any<CancellationToken>()).Throws(new HttpRequestException("Connection refused"));
    }

    private sealed class LineLog : ILogger<NxmIpcProtocolHandler>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception) + exception);
    }

    [Theory]
    [InlineData("nxm://skyrim/mods/123/files/456?key=secret&expires=1676541088&user_id=12345")]
    [InlineData("nxm://skyrim/collections/slug/revisions/42?key=secret&expires=1676541088")]
    public async Task ALinksDownloadKeyNeverReachesTheLog(string link)
    {
        NexusIsDown();
        var log = new LineLog();

        await Handler(log).Handle(link, CancellationToken.None);

        log.Lines.Should().NotBeEmpty();
        log.Lines.Should().AllSatisfy(line => line.Should().NotContain("secret").And.NotContain("1676541088"));
    }

    [Fact]
    public async Task ALinkThatIsRefusedAsInvalidNamesNoQueryValues()
    {
        var act = async () => await Handler().Handle("nxm://skyrim/mods/oops/files/456?key=secret", CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().NotContain("secret");
    }

    private IFailureReason TheFailure<TMessage>(Func<TMessage, IFailureReason> reason) where TMessage : class, IEventBusMessage
        => _events.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<TMessage>().Select(reason).Single();

    [Fact]
    public async Task ASignInCallbackNeverAsksNexusWhoIsSignedIn()
    {
        NexusIsDown();

        var act = async () => await Handler().Handle(OAuthCallback, CancellationToken.None);

        await act.Should().NotThrowAsync("the callback is how a user signs in again while Nexus Mods is unreachable");
        await _login.DidNotReceiveWithAnyArgs().GetUserInfoAsync(default);
        await _login.DidNotReceiveWithAnyArgs().GetIsUserLoggedInAsync(default);
    }

    [Fact]
    public async Task AModLinkWhileNexusDoesNotAnswerIsReportedAsAReadableRefusal()
    {
        NexusIsDown();

        var act = async () => await Handler().Handle(ModLink, CancellationToken.None);

        await act.Should().NotThrowAsync();
        TheFailure<CliMessages.ModDownloadFailed>(m => m.Reason).Should().BeOfType<FailureReason.Refused>()
            .Which.Message.Should().Contain("Nexus Mods did not answer");
    }

    [Fact]
    public async Task ACollectionLinkWhileNexusDoesNotAnswerIsReportedAsAReadableRefusal()
    {
        NexusIsDown();

        var act = async () => await Handler().Handle(CollectionLink, CancellationToken.None);

        await act.Should().NotThrowAsync();
        TheFailure<CliMessages.CollectionAddFailed>(m => m.Reason).Should().BeOfType<FailureReason.Refused>()
            .Which.Message.Should().Contain("Nexus Mods did not answer");
    }

    [Fact]
    public async Task AModLinkWhileSignedOutIsReportedAsNotLoggedIn()
    {
        _login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>((UserInfo?)null));

        await Handler().Handle(ModLink, CancellationToken.None);

        TheFailure<CliMessages.ModDownloadFailed>(m => m.Reason).Should().BeOfType<FailureReason.NotLoggedIn>();
    }

    private void SignedIn()
    {
        var user = new UserInfo { UserId = UserId.From(1), Name = "silver", UserRole = UserRole.Free, AvatarUrl = null };
        _login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>(user));
        _login.GetIsUserLoggedInAsync(Arg.Any<CancellationToken>()).Returns(true);
    }

    private sealed class FixedManagedGames(IReadOnlyList<ManagedGame> candidates)
        : ManagedGames(Substitute.For<IGameRegistry>(), Substitute.For<IConnection>(), Substitute.For<ISynchronizerService>())
    {
        public int CandidatesCalls { get; private set; }

        public override IReadOnlyList<ManagedGame> Candidates(Func<IGameData, bool> isGame)
        {
            CandidatesCalls++;
            return candidates;
        }
    }

    private sealed class ThrowingCreateDownloadJobLibrary(IServiceProvider provider, Exception toThrow)
        : NexusModsLibrary(provider)
    {
        public override Task<IJobTask<NexusModsDownloadJob, AbsolutePath>> CreateDownloadJob(
            AbsolutePath destination,
            NexusModsGameId nexusModsGameId,
            ModId modId,
            FileId fileId,
            Optional<(NXMKey, DateTime)> nxmData = default,
            CancellationToken cancellationToken = default,
            string? groupName = null)
            => throw toThrow;
    }

    private static NexusModsLibrary CreateLibrary(
        IGameDomainToGameIdMappingCache cache,
        IConnection? connection = null,
        TemporaryFileManager? temporaryFileManager = null,
        Exception? throwOnCreateDownloadJob = null)
    {
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>()).Returns(new HttpClient());
        var services = new ServiceCollection()
            .AddSingleton<ILogger<NexusModsLibrary>>(NullLogger<NexusModsLibrary>.Instance)
            .AddSingleton(httpFactory)
            .AddSingleton(connection ?? Substitute.For<IConnection>())
            .AddSingleton(Substitute.For<INexusApiClient>())
            .AddSingleton(temporaryFileManager ?? new TemporaryFileManager(new InMemoryFileSystem()))
            .AddSingleton(Substitute.For<IFileStore>())
            .AddSingleton(new JsonSerializerOptions())
            .AddSingleton(cache)
            .AddSingleton(Substitute.For<IGraphQlClient>())
            .BuildServiceProvider();

        return throwOnCreateDownloadJob is null
            ? new NexusModsLibrary(services)
            : new ThrowingCreateDownloadJobLibrary(services, throwOnCreateDownloadJob);
    }

    private static OAuth CreateOAuth()
        => new(Substitute.For<IJobMonitor>(), NullLogger<OAuth>.Instance, new HttpClient(), Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Substitute.For<ISettingsManager>());

    private sealed class ThrowingMappingCache(Exception toThrow) : IGameDomainToGameIdMappingCache
    {
        public GameDomain GetDomain(NexusModsGameId id) => throw toThrow;
        public NexusModsGameId GetId(GameDomain domain) => throw toThrow;
    }

    [Fact]
    public async Task AModLinkWithUnknownDomainEmitsModDownloadFailed()
    {
        SignedIn();
        var unknownDomain = new InvalidOperationException("Unknown game domain");
        var cache = new ThrowingMappingCache(unknownDomain);

        var services = new ServiceCollection()
            .AddSingleton(_events)
            .AddSingleton(CreateLibrary(cache))
            .AddSingleton(Substitute.For<ILibraryService>())
            .BuildServiceProvider();
        var handler = new NxmIpcProtocolHandler(services, NullLogger<NxmIpcProtocolHandler>.Instance, CreateOAuth(), Substitute.For<IClient>(), cache, _login);

        var act = () => handler.Handle(ModLink, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(unknownDomain);
        TheFailure<CliMessages.ModDownloadFailed>(m => m.Reason).Should().BeOfType<FailureReason.Unknown>()
            .Which.Exception.Should().BeSameAs(unknownDomain);
    }

    [Fact]
    public async Task ACollectionLinkWithUnknownDomainEmitsCollectionAddFailed()
    {
        SignedIn();
        var unknownDomain = new InvalidOperationException("Unknown game domain");
        var cache = new ThrowingMappingCache(unknownDomain);

        var services = new ServiceCollection()
            .AddSingleton(_events)
            .AddSingleton(CreateLibrary(cache))
            .AddSingleton(Substitute.For<ILibraryService>())
            .AddSingleton(Substitute.For<IConnection>())
            .BuildServiceProvider();
        var handler = new NxmIpcProtocolHandler(services, NullLogger<NxmIpcProtocolHandler>.Instance, CreateOAuth(), Substitute.For<IClient>(), cache, _login);

        var act = () => handler.Handle(CollectionLink, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(unknownDomain);
        TheFailure<CliMessages.CollectionAddFailed>(m => m.Reason).Should().BeOfType<FailureReason.Unknown>()
            .Which.Exception.Should().BeSameAs(unknownDomain);
    }

    [Fact]
    public async Task AModLinkCancelledWithOperationCanceledExceptionDoesNotEmitFailure()
    {
        SignedIn();
        var cache = new FakeMappingCache(GameDomain.From("skyrim"), NexusModsGameId.From(110));
        var tempFiles = new TemporaryFileManager(new InMemoryFileSystem());

        var services = new ServiceCollection()
            .AddSingleton(_events)
            .AddSingleton(CreateLibrary(cache, temporaryFileManager: tempFiles, throwOnCreateDownloadJob: new OperationCanceledException("cancelled")))
            .AddSingleton(Substitute.For<ILibraryService>())
            .AddSingleton<IExpectedNexusDownloads>(new ExpectingDownloads(expected: true))
            .AddSingleton(tempFiles)
            .BuildServiceProvider();
        var handler = new NxmIpcProtocolHandler(services, NullLogger<NxmIpcProtocolHandler>.Instance, CreateOAuth(), Substitute.For<IClient>(), cache, _login);

        var act = () => handler.Handle(ModLink, CancellationToken.None);

        await act.Should().NotThrowAsync();
        _events.DidNotReceive().Send(Arg.Any<CliMessages.ModDownloadFailed>());
    }

    [Fact]
    public async Task ACollectionLinkCancelledWithOperationCanceledExceptionDoesNotEmitFailure()
    {
        SignedIn();
        var skyrimId = NexusModsGameId.From(110);
        var cache = new FakeMappingCache(GameDomain.From("skyrim"), skyrimId);

        var gameData = Substitute.For<IGameData>();
        gameData.NexusModsGameId.Returns(Optional<NexusModsGameId>.Create(skyrimId));
        var installation = new GameInstallation(
            new GameLocatorResult
            {
                Game = gameData,
                Path = default,
                Store = GameStore.Unknown,
                StoreIdentifier = "skyrim",
                LocatorIds = [],
                Locator = Substitute.For<IGameLocator>(),
            },
            default);

        var registry = Substitute.For<IGameRegistry>();
        registry.LocateGameInstallations().Returns([installation]);
        var sync = Substitute.For<ISynchronizerService>();
        sync.TryGetLastAppliedLoadout(installation, out Arg.Any<SilverModManager.Sdk.Loadouts.Loadout.ReadOnly>()).Returns(true);
        var connection = Substitute.For<IConnection>();
        connection.Db.Throws(new OperationCanceledException("cancelled"));
        var managedGames = new FixedManagedGames([new ManagedGame(installation, HasAppliedLoadout: true)]);
        var tempFiles = new TemporaryFileManager(new InMemoryFileSystem());

        var services = new ServiceCollection()
            .AddSingleton(_events)
            .AddSingleton(CreateLibrary(cache, connection, tempFiles))
            .AddSingleton(Substitute.For<ILibraryService>())
            .AddSingleton(connection)
            .AddSingleton(registry)
            .AddSingleton(sync)
            .AddSingleton<ManagedGames>(managedGames)
            .AddSingleton(tempFiles)
            .BuildServiceProvider();
        var handler = new NxmIpcProtocolHandler(services, NullLogger<NxmIpcProtocolHandler>.Instance, CreateOAuth(), Substitute.For<IClient>(), cache, _login);

        var act = () => handler.Handle(CollectionLink, CancellationToken.None);

        await act.Should().NotThrowAsync();
        _events.DidNotReceive().Send(Arg.Any<CliMessages.CollectionAddFailed>());
    }

    [Fact]
    public async Task NxmHandlerUsesInjectedManagedGamesSingletonInsteadOfConstructingOne()
    {
        SignedIn();
        var cache = new FakeMappingCache(GameDomain.From("skyrim"), NexusModsGameId.From(110));
        var managedGames = new FixedManagedGames([]);

        var services = new ServiceCollection()
            .AddSingleton<ILogger<NxmIpcProtocolHandler>>(NullLogger<NxmIpcProtocolHandler>.Instance)
            .AddSingleton(_events)
            .AddSingleton(CreateOAuth())
            .AddSingleton(Substitute.For<IClient>())
            .AddSingleton<IGameDomainToGameIdMappingCache>(cache)
            .AddSingleton(_login)
            .AddSingleton<ManagedGames>(managedGames)
            .AddSingleton(CreateLibrary(cache))
            .AddSingleton(Substitute.For<ILibraryService>())
            .AddSingleton(Substitute.For<IConnection>())
            .BuildServiceProvider();
        var handler = ActivatorUtilities.CreateInstance<NxmIpcProtocolHandler>(services);

        await handler.Handle(CollectionLink, CancellationToken.None);

        managedGames.CandidatesCalls.Should().Be(1);
        TheFailure<CliMessages.CollectionAddFailed>(m => m.Reason).Should().BeOfType<FailureReason.GameNotManaged>();
    }
}
