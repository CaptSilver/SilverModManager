using System.Net;
using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Sdk.ProxyConsole;

namespace SilverModManager.Networking.NexusWebApi.Tests;

/// <summary>
/// <c>nexus verify</c> asks Nexus Mods who the credential belongs to, so an outage has to read as an outage and not as an
/// unhandled exception.
/// </summary>
public class NexusApiVerbsTests
{
    private readonly LoginVerbsTests.RecordingRenderer _renderer = new();
    private readonly INexusApiClient _client = Substitute.For<INexusApiClient>();
    private readonly IAuthenticatingMessageFactory _factory = Substitute.For<IAuthenticatingMessageFactory>();

    [Fact]
    public async Task ARequestThatFailsIsReportedAndExitsWithOne()
    {
        _factory.Verify(_client, Arg.Any<CancellationToken>()).Throws(new HttpRequestException("Connection refused"));

        var exit = await NexusApiVerbs.VerifyAsync(_renderer, _client, _factory, CancellationToken.None);

        exit.Should().Be(1);
        _renderer.Lines.Should().ContainSingle().Which.Should().Contain("Could not verify the credential").And.Contain("Connection refused");
    }

    [Fact]
    public async Task ARequestThatTimesOutIsReportedAndExitsWithOne()
    {
        _factory.Verify(_client, Arg.Any<CancellationToken>()).Throws(new TaskCanceledException("The request timed out"));

        var exit = await NexusApiVerbs.VerifyAsync(_renderer, _client, _factory, CancellationToken.None);

        exit.Should().Be(1);
        _renderer.Lines.Should().ContainSingle().Which.Should().Contain("Could not verify the credential");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ACredentialNexusRejectsIsReportedAsNotSignedIn(HttpStatusCode status)
    {
        _factory.Verify(_client, Arg.Any<CancellationToken>()).Throws(new HttpRequestException("rejected", null, status));

        var exit = await NexusApiVerbs.VerifyAsync(_renderer, _client, _factory, CancellationToken.None);

        exit.Should().Be(1);
        _renderer.Lines.Should().Contain("Not signed in");
    }

    [Fact]
    public async Task ACancelledRunStillCancels()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _factory.Verify(_client, Arg.Any<CancellationToken>()).Throws(new OperationCanceledException(cancelled.Token));

        var act = async () => await NexusApiVerbs.VerifyAsync(_renderer, _client, _factory, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
