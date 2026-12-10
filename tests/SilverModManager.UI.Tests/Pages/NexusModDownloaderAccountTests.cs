using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.App.UI.Pages.Diagnostics.SaveToLibrary;
using SilverModManager.Games.FromSoft.Cleanup.SaveToLibrary;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;

namespace SilverModManager.UI.Tests.Pages;

/// <summary>
/// The save-to-library step picks between the download API and the file's page by the account kind Nexus Mods reports.
/// An outage must not read as a free account, which would send a premium user to the browser.
/// </summary>
public class NexusModDownloaderAccountTests
{
    private sealed class FakeMappingCache : IGameDomainToGameIdMappingCache
    {
        public GameDomain GetDomain(NexusModsGameId id) => GameDomain.From("skyrimspecialedition");
        public NexusModsGameId GetId(GameDomain domain) => NexusModsGameId.From(1704);
    }

    private static (NexusModDownloader Downloader, IOSInterop Os) Downloader(ILoginManager login)
    {
        var os = Substitute.For<IOSInterop>();
        var provider = new ServiceCollection()
            .AddSingleton(login)
            .AddSingleton(os)
            .AddSingleton<IGameDomainToGameIdMappingCache>(new FakeMappingCache())
            .BuildServiceProvider();
        return (new NexusModDownloader(provider), os);
    }

    private static Task<ModDownloadResult> Download(NexusModDownloader downloader) =>
        downloader.DownloadAsync(NexusModsGameId.From(1704), LoadoutId.From(1), new ModToSave("mod", "a mod", "1", 10, 20), CancellationToken.None);

    [Fact]
    public async Task AFreeAccountOpensTheFilePage_EvenWhileTheCachedUserIsEmpty()
    {
        var login = Substitute.For<ILoginManager>();
        login.UserInfo.Returns((UserInfo?)null);
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>(new UserInfo
        {
            UserId = UserId.From(1), Name = "silver", UserRole = UserRole.Free, AvatarUrl = null,
        }));
        var (downloader, os) = Downloader(login);

        (await Download(downloader)).Should().Be(ModDownloadResult.OpenedInBrowser);
        os.ReceivedWithAnyArgs(1).OpenUri(default!);
    }

    [Fact]
    public async Task WhenNexusDoesNotAnswer_RefusesReadablyInsteadOfOpeningTheBrowser()
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns<ValueTask<UserInfo?>>(_ => throw new HttpRequestException("Connection refused"));
        var (downloader, os) = Downloader(login);

        var act = () => Download(downloader);

        await act.Should().ThrowAsync<LoadoutVerbRefusedException>();
        os.DidNotReceiveWithAnyArgs().OpenUri(default!);
    }
}
