using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.Errors;
using Xunit;

namespace SilverModManager.Collections.Tests;

/// <summary>
/// What the collection upload and the per-row download ask of the Nexus Mods account. The login manager's cached user
/// reads empty until its first check has finished, so both ask Nexus Mods instead of reading it.
/// </summary>
public class CollectionAccountLookupTests
{
    private static UserInfo User(UserRole role) => new() { UserId = UserId.From(1), Name = "silver", UserRole = role, AvatarUrl = null };

    private static ILoginManager LoginWithEmptyCache(UserInfo? answer)
    {
        var login = Substitute.For<ILoginManager>();
        login.UserInfo.Returns((UserInfo?)null);
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>(answer));
        return login;
    }

    [Fact]
    public async Task Upload_UsesTheAccountNexusAnswersWithWhenTheCacheIsEmpty()
    {
        var login = LoginWithEmptyCache(User(UserRole.Premium));

        var info = await CollectionCreator.RequireSignedIn(login, CancellationToken.None);

        info.Name.Should().Be("silver");
    }

    [Fact]
    public async Task Upload_RefusesReadablyWhenSignedOut()
    {
        var act = async () => await CollectionCreator.RequireSignedIn(LoginWithEmptyCache(null), CancellationToken.None);

        (await act.Should().ThrowAsync<LoadoutVerbRefusedException>()).Which.Message.Should().Contain("Sign in");
    }

    [Fact]
    public async Task Upload_RefusesReadablyWhenNexusDoesNotAnswer()
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Throws(new HttpRequestException("Connection refused"));

        var act = async () => await CollectionCreator.RequireSignedIn(login, CancellationToken.None);

        (await act.Should().ThrowAsync<LoadoutVerbRefusedException>()).Which.Message.Should().Contain("did not answer");
    }
}
