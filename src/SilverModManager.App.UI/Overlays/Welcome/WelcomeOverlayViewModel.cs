using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Sdk.Settings;
using SilverModManager.App.UI.Resources;
using SilverModManager.App.UI.Settings;
using SilverModManager.App.UI.Windows;
using SilverModManager.Sdk;
using SilverModManager.UI.Sdk;
using R3;
using ReactiveUI;
using ReactiveCommand = R3.ReactiveCommand;

namespace SilverModManager.App.UI.Overlays;

public class WelcomeOverlayViewModel : AOverlayViewModel<IWelcomeOverlayViewModel>, IWelcomeOverlayViewModel
{
    public ReactiveCommand CommandOpenGitHub { get; }

    public ReactiveCommand<Unit> CommandLogIn { get; }
    public ReactiveCommand<Unit> CommandLogOut { get; }

    private readonly BindableReactiveProperty<bool> _isLoggedIn = new();
    public IReadOnlyBindableReactiveProperty<bool> IsLoggedIn => _isLoggedIn;

    public ReactiveCommand CommandClose { get; }

    public WelcomeOverlayViewModel(
        IOSInterop osInterop,
        ILoginManager loginManager,
        IWindowNotificationService notificationService,
        IErrorPresenter errorPresenter)
    {
        CommandOpenGitHub = new ReactiveCommand(_ => osInterop.OpenUri(ConstantLinks.GitHubUri));

        CommandLogIn = IsLoggedIn.AsObservable().Select(static isLoggedIn => !isLoggedIn).ToReactiveCommand<Unit>(
            executeAsync: async (_, cancellationToken) =>
            {
                // Overlays are shown one at a time. Left open, this one would hide the login dialog
                // until the user dismissed it.
                Close();

                await loginManager.LoginAsync(token: cancellationToken);
                
                if (await errorPresenter.SignedInUserOrReport(loginManager, NexusAccountReporting.SignInActivity, cancellationToken) is not null)
                    notificationService.ShowToast(Language.ToastNotification_Signed_in_successfully, ToastNotificationVariant.Success);
            },
            initialCanExecute: false
        );

        CommandLogOut = IsLoggedIn.AsObservable().ToReactiveCommand<Unit>(
            executeAsync: async (_, _) => await loginManager.Logout(),
            initialCanExecute: false
        );

        CommandClose = new ReactiveCommand(_ => base.Close());

        this.WhenActivated(disposables =>
        {
            loginManager.IsLoggedInObservable
                .ToObservable()
                .ObserveOnUIThreadDispatcher()
                .Subscribe(_isLoggedIn, static (value, property) => property.Value = value)
                .AddTo(disposables);
        });
    }

    public static IWelcomeOverlayViewModel? CreateIfNeeded(IServiceProvider serviceProvider)
    {
        var settingsManager = serviceProvider.GetRequiredService<ISettingsManager>();
        if (settingsManager.Get<WelcomeSettings>().HasShownWelcomeMessage) return null;

        settingsManager.Update<WelcomeSettings>(settings => settings with
        {
            HasShownWelcomeMessage = true,
        });

        return new WelcomeOverlayViewModel(
            osInterop: serviceProvider.GetRequiredService<IOSInterop>(),
            loginManager: serviceProvider.GetRequiredService<ILoginManager>(),
            notificationService: serviceProvider.GetRequiredService<IWindowNotificationService>(),
            errorPresenter: serviceProvider.GetRequiredService<IErrorPresenter>()
        );
    }
}
