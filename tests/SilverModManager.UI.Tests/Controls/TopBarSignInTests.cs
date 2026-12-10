using System.Reactive.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.App.UI.Controls.TopBar;
using SilverModManager.App.UI.Overlays;
using SilverModManager.App.UI.Windows;
using SilverModManager.Sdk;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk.Settings;
using SilverModManager.UI.Sdk;

namespace SilverModManager.UI.Tests.Controls;

/// <summary>
/// The sign-in and profile commands of the top bar run where an exception only reaches the log. When Nexus Mods does not
/// answer the account check, the user is told so instead of seeing nothing, and is not told they signed in.
/// </summary>
public class TopBarSignInTests(IServiceProvider provider) : AUiTest(provider)
{
    private readonly ILoginManager _login = Substitute.For<ILoginManager>();
    private readonly IErrorPresenter _errors = Substitute.For<IErrorPresenter>();
    private readonly IWindowNotificationService _toasts = Substitute.For<IWindowNotificationService>();
    private readonly IOSInterop _os = Substitute.For<IOSInterop>();

    private static UserInfo User() => new() { UserId = UserId.From(7), Name = "silver", UserRole = UserRole.Free, AvatarUrl = null };

    private void NexusDoesNotAnswer()
        => _login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Throws(new HttpRequestException("Connection refused"));

    private async Task<TopBarViewModel> TopBar()
    {
        _login.AvatarObservable.Returns(Observable.Return<Uri?>(null));
        _login.UserInfoObservable.Returns(R3.Observable.Never<UserInfo?>());
        _login.IsLoggedInObservable.Returns(Observable.Return(false));
        _login.UserRoleObservable.Returns(Observable.Never<UserRole>());
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IErrorPresenter)).Returns(_errors);

        TopBarViewModel? created = null;
        await OnUi(() =>
        {
            created = new TopBarViewModel(services, NullLogger<TopBarViewModel>.Instance,
                _login, Substitute.For<IWindowManager>(), Substitute.For<IOverlayController>(),
                _os, Substitute.For<ISettingsManager>(), Substitute.For<IFileSystem>(),
                _toasts, Substitute.For<INexusCredentialSummary>(), new HttpClient());
            created.Activator.Activate();
            return Task.CompletedTask;
        });
        return created ?? throw new InvalidOperationException("The top bar was not created");
    }

    [Fact]
    public async Task ASignInThatCannotBeConfirmedShowsTheOutageAndNoSuccessToast()
    {
        NexusDoesNotAnswer();
        var topBar = await TopBar();

        topBar.LoginCommand.Execute(R3.Unit.Default);

        await Eventually(() => _errors.Received(1).Report(
            Arg.Is<Exception>(e => e is LoadoutVerbRefusedException && e.Message.Contains("Nexus Mods did not answer")), Arg.Any<string>()));
        _toasts.DidNotReceiveWithAnyArgs().ShowToast(default!, default, default);
    }

    [Fact]
    public async Task ASignInThatSucceedsShowsTheSuccessToast()
    {
        _login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>(User()));
        var topBar = await TopBar();

        topBar.LoginCommand.Execute(R3.Unit.Default);

        await Eventually(() => _toasts.ReceivedWithAnyArgs(1).ShowToast(default!, default, default));
        await _errors.DidNotReceiveWithAnyArgs().Report(default!, default!);
    }

    [Fact]
    public async Task OpeningTheProfileWhileNexusDoesNotAnswerShowsTheOutage()
    {
        NexusDoesNotAnswer();
        var topBar = await TopBar();

        topBar.OpenNexusModsProfileCommand.Execute().Subscribe();

        await Eventually(() => _errors.Received(1).Report(
            Arg.Is<Exception>(e => e is LoadoutVerbRefusedException), Arg.Any<string>()));
        _os.DidNotReceiveWithAnyArgs().OpenUri(default!);
    }
}
