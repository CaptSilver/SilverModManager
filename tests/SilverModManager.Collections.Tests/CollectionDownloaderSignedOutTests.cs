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

/// <summary>A row's download is not behind the premium gate, so the downloader itself has to say when nobody is signed in.</summary>
public class CollectionDownloaderSignedOutTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<CollectionDownloaderSignedOutTests>(helper)
{
    private sealed class Overlay(IServiceProvider host, ILoginManager login) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ILoginManager) ? login : host.GetService(serviceType);
    }

    [Fact]
    public async Task Download_WhenSignedOut_RefusesInsteadOfDoingNothing()
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>((UserInfo?)null));
        var downloader = new CollectionDownloader(new Overlay(ServiceProvider, login));

        var act = async () => await downloader.Download(default(SilverModManager.Abstractions.NexusModsLibrary.Models.CollectionDownloadNexusMods.ReadOnly), default, CancellationToken.None);

        (await act.Should().ThrowAsync<UserFacingException>()).Which.Message.Should().Contain("Sign in");
    }

    [Fact]
    public async Task Download_WhenNexusDoesNotAnswer_RefusesReadably()
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Throws(new HttpRequestException("Connection refused"));
        var downloader = new CollectionDownloader(new Overlay(ServiceProvider, login));

        var act = async () => await downloader.Download(default(SilverModManager.Abstractions.NexusModsLibrary.Models.CollectionDownloadNexusMods.ReadOnly), default, CancellationToken.None);

        (await act.Should().ThrowAsync<UserFacingException>()).Which.Message.Should().Contain("did not answer");
    }
}
