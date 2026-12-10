using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DynamicData.Kernel;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk.Settings;
using SilverModManager.App.UI.Controls.Navigation;
using SilverModManager.App.UI.Overlays;
using SilverModManager.App.UI.Pages.About;
using SilverModManager.App.UI.Pages.Changelog;
using SilverModManager.App.UI.Pages.Settings;
using SilverModManager.App.UI.Resources;
using SilverModManager.App.UI.Windows;
using SilverModManager.App.UI.WorkspaceSystem;
using SilverModManager.CrossPlatform;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.UI.Sdk;
using R3;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using ReactiveCommand = ReactiveUI.ReactiveCommand;
using Unit = System.Reactive.Unit;

namespace SilverModManager.App.UI.Controls.TopBar;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
public partial class TopBarViewModel : AViewModel<ITopBarViewModel>, ITopBarViewModel
{
    private readonly ILoginManager _loginManager;
    private readonly IServiceProvider _serviceProvider;
    private readonly INexusCredentialSummary _credentialSummary;
    private readonly ILogger<TopBarViewModel> _logger;
    private readonly HttpClient _httpClient;

    public ILogger Logger => _logger;
    private readonly IWindowNotificationService _notificationService;

    [Reactive] public partial string ActiveWorkspaceTitle { get; [UsedImplicitly] set; } = string.Empty;
    [Reactive] public partial string ActiveWorkspaceSubtitle { get; [UsedImplicitly] set; } = string.Empty;

    public ReactiveUI.ReactiveCommand<NavigationInformation, Unit> OpenSettingsCommand { get; }

    public ReactiveUI.ReactiveCommand<NavigationInformation, Unit> ViewChangelogCommand { get; }
    public ReactiveUI.ReactiveCommand<NavigationInformation, Unit> ViewAboutCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> ViewAppLogsCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> ShowWelcomeMessageCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenGitHubCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenStatusPageCommand { get; }
    public R3.ReactiveCommand<R3.Unit, R3.Unit> LoginCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> LogoutCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenNexusModsProfileCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenNexusModsPremiumCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> OpenNexusModsAccountSettingsCommand { get; }
    public ReactiveUI.ReactiveCommand<Unit, Unit> NewTabCommand { get; }

    [Reactive] public partial bool IsLoggedIn { get; [UsedImplicitly] set; }
    [Reactive] public partial UserRole UserRole { get; [UsedImplicitly] set; }

    [Reactive] public partial IImage? Avatar { get; private set; }

    [Reactive] public partial string? Username { get; set; } = string.Empty;

    [Reactive] public partial string AccountTooltip { get; private set; } = string.Empty;

    [Reactive] public partial IAddPanelDropDownViewModel? AddPanelDropDownViewModel { get; set; }

    [Reactive] public partial IPanelTabViewModel? SelectedTab { get; set; }

    public TopBarViewModel(
        IServiceProvider serviceProvider,
        ILogger<TopBarViewModel> logger,
        ILoginManager loginManager,
        IWindowManager windowManager,
        IOverlayController overlayController,
        IOSInterop osInterop,
        ISettingsManager settingsManager,
        IFileSystem fileSystem,
        IWindowNotificationService notificationService,
        INexusCredentialSummary credentialSummary,
        HttpClient httpClient)
    {
        _serviceProvider = serviceProvider;
        _credentialSummary = credentialSummary;
        _logger = logger;
        _httpClient = httpClient;
        _loginManager = loginManager;
        _notificationService = notificationService;

        var workspaceController = windowManager.ActiveWorkspaceController;

        OpenSettingsCommand = ReactiveCommand.Create<NavigationInformation>(info =>
            {
                var page = new PageData
                {
                    Context = new SettingsPageContext(),
                    FactoryId = SettingsPageFactory.StaticId,
                };

                var behavior = workspaceController.GetOpenPageBehavior(page, info);
                var workspace = workspaceController.ChangeOrCreateWorkspaceByContext<HomeContext>(() => page);
                workspaceController.OpenPage(workspace.Id, page, behavior);
            }
        );

        ViewChangelogCommand = ReactiveCommand.Create<NavigationInformation>(info =>
            {
                var page = new PageData
                {
                    Context = new ChangelogPageContext
                    {
                        TargetVersion = null,
                    },
                    FactoryId = ChangelogPageFactory.StaticId,
                };

                var behavior = workspaceController.GetOpenPageBehavior(page, info);
                workspaceController.OpenPage(workspaceController.ActiveWorkspace.Id, page, behavior);
            }
        );

        ViewAboutCommand = ReactiveCommand.Create<NavigationInformation>(info =>
            {
                var page = new PageData
                {
                    Context = new AboutPageContext(),
                    FactoryId = AboutPageFactory.StaticId,
                };

                var behavior = workspaceController.GetOpenPageBehavior(page, info);
                workspaceController.OpenPage(workspaceController.ActiveWorkspace.Id, page, behavior);
            }
        );

        ViewAppLogsCommand = ReactiveCommand.Create(() =>
        {
            var loggingSettings = settingsManager.Get<LoggingSettings>();
            var logPath = loggingSettings.MainProcessLogFilePath.ToPath(fileSystem);
            osInterop.OpenFileInDirectory(logPath);
        });

        ShowWelcomeMessageCommand = ReactiveCommand.Create(() =>
        {
            var welcomeOverlayViewModel = serviceProvider.GetRequiredService<IWelcomeOverlayViewModel>();
            overlayController.Enqueue(welcomeOverlayViewModel);
        });

        var canLogin = this.WhenAnyValue(x => x.IsLoggedIn).Select(isLoggedIn => !isLoggedIn).ToObservable();
        LoginCommand = canLogin.ToReactiveCommand<R3.Unit, R3.Unit>(async (_, _) =>
            {
                await Login();
                return R3.Unit.Default;
            }, awaitOperation: AwaitOperation.Parallel, configureAwait: false
        );

        var canLogout = this.WhenAnyValue(x => x.IsLoggedIn);
        LogoutCommand = ReactiveCommand.CreateFromTask(Logout, canLogout);

        OpenNexusModsProfileCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var userInfo = await ErrorPresenter.SignedInUserOrReport(_loginManager, NexusAccountReporting.SignInActivity);
            if (userInfo is null) return;

            var uri = NexusModsUrlBuilder.GetProfileUri(userInfo.UserId);
            osInterop.OpenUri(uri);
        });

        NewTabCommand = ReactiveCommand.Create(() =>
            {
                var workspaceId = workspaceController.ActiveWorkspaceId;
                var panelId = (workspaceController.ActiveWorkspace.SelectedPanel
                    ?? throw new InvalidOperationException("The active workspace has no selected panel to open a tab in")).Id;

                workspaceController.OpenPage(workspaceId,
                    Optional<PageData>.None,
                    new OpenPageBehavior.NewTab(panelId)
                );
            }
        );

        OpenNexusModsAccountSettingsCommand = ReactiveCommand.Create(() => osInterop.OpenUri(NexusModsUrlBuilder.UserSettingsUri));
        OpenNexusModsPremiumCommand = ReactiveCommand.Create( () => osInterop.OpenUri(NexusModsUrlBuilder.UpgradeToPremiumUri));
        OpenGitHubCommand = ReactiveCommand.Create( () => osInterop.OpenUri(ConstantLinks.GitHubUri));
        OpenStatusPageCommand = ReactiveCommand.Create(() => osInterop.OpenUri(ConstantLinks.StatusPageUri));

        this.WhenActivated(d =>
            {
                _loginManager.AvatarObservable
                    // Switch: a newer avatar supersedes a load in flight, and deactivating cancels it.
                    .Select(uri => System.Reactive.Linq.Observable.FromAsync(ct => LoadImage(uri, ct)))
                    .Switch()
                    .OnUI()
                    .SubscribeWithErrorLogging(image => Avatar = image)
                    .DisposeWith(d);

                _loginManager.IsLoggedInObservable
                    .OnUI()
                    .BindToVM(this, vm => vm.IsLoggedIn)
                    .DisposeWith(d);

                _loginManager.UserRoleObservable
                    .OnUI()
                    .BindToVM(this, vm => vm.UserRole)
                    .DisposeWith(d);

                _loginManager.UserInfoObservable
                    .Select(u => u?.Name)
                    .ObserveOnUIThreadDispatcher()
                    .Subscribe(name =>
                    {
                        Username = name ?? "";
                        AccountTooltip = AccountTooltipText.Describe(Username, _credentialSummary);
                    })
                    .DisposeWith(d);

                workspaceController.WhenAnyValue(controller => controller.ActiveWorkspace.Title)
                    .BindToVM(this, vm => vm.ActiveWorkspaceTitle)
                    .DisposeWith(d);

                workspaceController.WhenAnyValue(controller => controller.ActiveWorkspace.Subtitle)
                    .BindToVM(this, vm => vm.ActiveWorkspaceSubtitle)
                    .DisposeWith(d);

                workspaceController.WhenAnyValue(controller => controller.ActiveWorkspace.SelectedTab)
                    .BindToVM(this, vm => vm.SelectedTab)
                    .DisposeWith(d);
            }
        );
    }

    private async Task<IImage?> LoadImage(Uri? uri, CancellationToken cancellationToken)
    {
        if (uri is null) return null;

        try
        {
            var bytes = await _httpClient.GetByteArrayAsync(uri, cancellationToken);
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e)
        {
            // The avatar is decoration: without it the bar shows no picture. An error here would be shown as a dialog.
            _logger.LogWarning(e, "Failed to load image: {Uri}", uri);
            return null;
        }
    }

    private async Task Login()
    {
        _logger.LogInformation("Logging into Nexus Mods");
        await _loginManager.LoginAsync();
        
        if (await ErrorPresenter.SignedInUserOrReport(_loginManager, NexusAccountReporting.SignInActivity) is not null)
            _notificationService.ShowToast(Language.ToastNotification_Signed_in_successfully, ToastNotificationVariant.Success);
    }


    // Resolved when needed: most sessions never fail a sign-in.
    private IErrorPresenter ErrorPresenter => _serviceProvider.GetRequiredService<IErrorPresenter>();

    private async Task Logout()
    {
        _logger.LogInformation("Logging out of Nexus Mods");
        await _loginManager.Logout();
    }
}
