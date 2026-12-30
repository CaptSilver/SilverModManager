using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Games.StardewValley.Emitters;
using SilverModManager.Games.TestFramework;
using SilverModManager.StandardGameLocators.TestHelpers;
using StardewModdingAPI.Toolkit;
using Xunit;

namespace SilverModManager.Games.StardewValley.Tests;

public class SMAPIGameVersionDiagnosticEmitterTests : ALoadoutDiagnosticEmitterTest<SMAPIGameVersionDiagnosticEmitterTests, StardewValley, SMAPIGameVersionDiagnosticEmitter>
{
    public SMAPIGameVersionDiagnosticEmitterTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper) { }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddStardewValley()
            .AddUniversalGameLocator<StardewValley>(new Version("1.6.4"));
    }

    [Theory]
    [InlineData("1.6.12", "4.1.6")]
    [InlineData("1.5.6", "3.18.6")]
    public async Task Test_TryGetLastSupportedSMAPIVersion(string rawGameVersion, string rawExpectedSMAPIVersion)
    {
        var gameToSMAPIMappings = await Emitter.FetchGameToSMAPIMappings(CancellationToken.None);

        SMAPIGameVersionDiagnosticEmitter.TryGetLastSupportedSMAPIVersion(
            gameToSMAPIMappings!,
            new SemanticVersion(rawGameVersion),
            out var supportedSMAPIVersion
        ).Should().BeTrue();

        supportedSMAPIVersion.Should().NotBeNull();
        supportedSMAPIVersion!.ToString().Should().Be(rawExpectedSMAPIVersion);
    }

    [Fact]
    public async Task Test_SuggestSMAPI_LogsFoundNoDetailsWhenGameVersionMissing()
    {
        var loadout = await CreateLoadout();
        var logger = new RecordingLogger<SMAPIGameVersionDiagnosticEmitter>();
        using var httpClient = new HttpClient(new EmptyJsonObjectHandler());
        var emitter = new SMAPIGameVersionDiagnosticEmitter(
            logger,
            httpClient,
            ServiceProvider.GetRequiredService<IGameDomainToGameIdMappingCache>()
        );

        var expectedGameVersion = Helpers.GetGameVersion(loadout);
        var diagnostics = await emitter.Diagnose(loadout, TestContext.Current.CancellationToken).ToArrayAsync(TestContext.Current.CancellationToken);

        diagnostics.Should().BeEmpty();
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains($"Found no details for game version {expectedGameVersion}", StringComparison.Ordinal));
    }

    private sealed class EmptyJsonObjectHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
