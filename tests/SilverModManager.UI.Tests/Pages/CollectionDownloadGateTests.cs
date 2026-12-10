using FluentAssertions;
using NSubstitute;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.App.UI.Dialog;
using SilverModManager.App.UI.Pages.CollectionDownload;
using SilverModManager.App.UI.Windows;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Errors;
using SilverModManager.UI.Sdk.Dialog;
using SilverModManager.UI.Sdk.Dialog.Enums;
using SilverModManager.App.UI.Dialog.Enums;

namespace SilverModManager.UI.Tests.Pages;

/// <summary>
/// The question before a collection download: signed in, and premium. The login manager's cached user reads empty
/// right after startup, so the gate asks Nexus Mods for the account kind.
/// </summary>
public class CollectionDownloadGateTests
{
    private static ILoginManager Login(UserRole role)
    {
        var login = Substitute.For<ILoginManager>();
        login.EnsureLoggedIn(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        login.UserInfo.Returns((UserInfo?)null);
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>(new UserInfo
        {
            UserId = UserId.From(1), Name = "silver", UserRole = role, AvatarUrl = null,
        }));
        return login;
    }

    [Fact]
    public async Task APremiumAccountPasses_EvenWhileTheCachedUserIsEmpty()
    {
        var windows = Substitute.For<IWindowManager>();

        var allowed = await CollectionDownloadGate.EnsureCanDownloadCollections(Login(UserRole.Premium), windows, Substitute.For<IOSInterop>(), CancellationToken.None);

        allowed.Should().BeTrue();
        await windows.DidNotReceiveWithAnyArgs().ShowDialog(default!, default);
    }

    [Fact]
    public async Task AFreeAccountSeesThePremiumDialogAndIsTurnedAway()
    {
        var windows = Substitute.For<IWindowManager>();
        windows.ShowDialog(Arg.Any<IDialog>(), Arg.Any<DialogWindowType>()).Returns(new StandardDialogResult());

        var allowed = await CollectionDownloadGate.EnsureCanDownloadCollections(Login(UserRole.Free), windows, Substitute.For<IOSInterop>(), CancellationToken.None);

        allowed.Should().BeFalse();
        await windows.ReceivedWithAnyArgs(1).ShowDialog(default!, default);
    }

    [Fact]
    public async Task WhenNexusDoesNotAnswer_RefusesReadablyWithoutThePremiumDialog()
    {
        var login = Login(UserRole.Premium);
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns<ValueTask<UserInfo?>>(_ => throw new HttpRequestException("Connection refused"));
        var windows = Substitute.For<IWindowManager>();

        var act = () => CollectionDownloadGate.EnsureCanDownloadCollections(login, windows, Substitute.For<IOSInterop>(), CancellationToken.None);

        await act.Should().ThrowAsync<UserFacingException>();
        await windows.DidNotReceiveWithAnyArgs().ShowDialog(default!, default);
    }
}
