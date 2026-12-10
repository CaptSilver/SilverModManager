using FluentAssertions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.App.UI.Overlays;
using SilverModManager.App.UI.Overlays.Login;
using SilverModManager.App.UI.Windows;
using SilverModManager.Sdk;
using SilverModManager.UI.Sdk;
using NSubstitute;
using R3;

namespace SilverModManager.UI.Tests.Overlays;

public class WelcomeOverlayLoginTests
{
    [Fact]
    public async Task LoggingInFromTheWelcomeOverlayShowsTheKeyDialogInsteadOfQueueingItBehind()
    {
        var controller = new OverlayController();
        var loginManager = Substitute.For<ILoginManager>();
        loginManager.IsLoggedInObservable.Returns(System.Reactive.Linq.Observable.Return(false));

        var prompt = new ApiKeyPrompt(controller, Substitute.For<SilverModManager.Sdk.IOSInterop>());
        loginManager.LoginAsync(Arg.Any<CancellationToken>()).Returns(_ => prompt.PromptAsync((_, _) => ValueTask.FromResult<string?>(null), CancellationToken.None).AsTask());

        var welcome = new WelcomeOverlayViewModel(Substitute.For<IOSInterop>(), loginManager, Substitute.For<IWindowNotificationService>(), Substitute.For<IErrorPresenter>());
        controller.Enqueue(welcome);

        welcome.CommandLogIn.Execute(Unit.Default);

        controller.CurrentOverlay.Should().BeOfType<ApiKeyLoginOverlayViewModel>("the dialog the user asked for must not sit under the welcome overlay");
        welcome.Status.Should().Be(Status.Closed);

        ((ApiKeyLoginOverlayViewModel)controller.CurrentOverlay!).CommandCancel.Execute(Unit.Default);
        await Task.Yield();
    }

    [Fact]
    public async Task ASignInThatCannotBeConfirmedShowsTheOutageAndNoSuccessToast()
    {
        var controller = new OverlayController();
        var loginManager = Substitute.For<ILoginManager>();
        loginManager.IsLoggedInObservable.Returns(System.Reactive.Linq.Observable.Return(false));
        loginManager.LoginAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        loginManager.GetUserInfoAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask<SilverModManager.Abstractions.NexusWebApi.Types.UserInfo?>>(_ => throw new HttpRequestException("Connection refused"));
        var toasts = Substitute.For<IWindowNotificationService>();
        var errors = Substitute.For<IErrorPresenter>();
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        errors.Report(Arg.Do<Exception>(e => reported.TrySetResult(e)), Arg.Any<string>()).Returns(Task.CompletedTask);

        var welcome = new WelcomeOverlayViewModel(Substitute.For<IOSInterop>(), loginManager, toasts, errors);
        controller.Enqueue(welcome);
        welcome.CommandLogIn.Execute(Unit.Default);

        var shown = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        shown.Should().BeOfType<SilverModManager.Abstractions.Loadouts.Verbs.LoadoutVerbRefusedException>().Which.Message.Should().Contain("Nexus Mods did not answer");
        toasts.DidNotReceiveWithAnyArgs().ShowToast(default!, default, default);
    }
}
