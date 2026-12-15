using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.CLI.Types.IpcHandlers;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Networking.NexusWebApi.Auth;
using SilverModManager.Abstractions.GOG;
using SilverModManager.Sdk;
using SilverModManager.Sdk.EventBus;
using SilverModManager.Sdk.Settings;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Library;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Games;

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
}
