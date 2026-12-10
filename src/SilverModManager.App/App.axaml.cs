using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Deployment;
using SilverModManager.App.UI;
using SilverModManager.App.UI.Overlays.Updater;
using SilverModManager.App.UI.Diagnostics;
using SilverModManager.App.UI.Helpers;
using SilverModManager.App.UI.Settings;
using SilverModManager.App.UI.Windows;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Settings;
using SilverModManager.UI.Sdk;
using ReactiveUI;
using Splat;
using Splat.Microsoft.Extensions.Logging;

namespace SilverModManager.App;

public class App : Application
{
    private readonly IServiceProvider _provider;
    private readonly ISettingsManager _settingsManager;

    [UsedImplicitly]
    public App(IServiceProvider provider)
    {
        _provider = provider;
        _settingsManager = provider.GetRequiredService<ISettingsManager>();
    }

    public App()
    {
        throw new UnreachableException("We don't use the Runtime Loader, so this should never be called.");
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var loggerFactory = _provider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger<App>();

        var uiCulture = _settingsManager.Get<LanguageSettings>().UICulture;
        logger.LogInformation("Using UI Culture {Culture}", uiCulture.Name);

        Thread.CurrentThread.CurrentUICulture = uiCulture;

        Locator.CurrentMutable.UnregisterCurrent(typeof(IViewLocator));
        Locator.CurrentMutable.Register(() => _provider.GetRequiredService<InjectedViewLocator>(), typeof(IViewLocator));

        Locator.CurrentMutable.UseMicrosoftExtensionsLoggingWithWrappingFullLogger(loggerFactory);
        // Views are built by XAML and cannot take constructor arguments, so they reach the logger through the locator.
        Locator.CurrentMutable.RegisterConstant(loggerFactory);

        // Before the first window exists, so every control resolves the sizes it will keep.
        var density = DensityService.Resolve(_settingsManager.Get<GameModeSettings>().Density, _provider.GetRequiredService<IGameModeDetector>().IsGameMode);
        logger.LogInformation("Using {Density} density", density);
        DensityService.Apply(this, density);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Timing records only while the logger has Trace enabled (Developer tools > Minimum logging level, then restart).
            UiTiming.Configure(loggerFactory.CreateLogger("UiTiming"));

            // Started before the window and view models are built, so a stall in their constructors is reported too.
            var watchdog = _provider.GetRequiredService<UiStallWatchdog>();
            watchdog.Start();

            MainWindow reactiveWindow;
            using (UiTiming.Measure("construct", typeof(MainWindow)))
            {
                reactiveWindow = _provider.GetRequiredService<MainWindow>();
            }

            using (UiTiming.Measure("construct", typeof(MainWindowViewModel)))
            {
                reactiveWindow.ViewModel = _provider.GetRequiredService<MainWindowViewModel>();
            }

            // The first show and layout pass runs after this method returns. They are milestones, not timed work: each
            // contains the view construction timed inside it. Measured from the end of construction so they do not
            // repeat the construct timings above.
            var constructed = Stopwatch.GetTimestamp();
            EventHandler? onOpened = null;
            onOpened = (_, _) =>
            {
                reactiveWindow.Opened -= onOpened;
                UiTiming.Milestone("first show", Stopwatch.GetElapsedTime(constructed));
            };
            reactiveWindow.Opened += onOpened;
            Dispatcher.UIThread.Post(() => UiTiming.Milestone("first idle", Stopwatch.GetElapsedTime(constructed)), DispatcherPriority.Background);
            desktop.MainWindow = reactiveWindow;
            _provider.GetService<DesktopShutdownOnHostStop>()?.Attach(desktop);
            if (_provider.GetService<ShutdownExplainer>() is { } explainer)
            {
                explainer.Attach(desktop);
                var errors = _provider.GetRequiredService<IErrorPresenter>();
                explainer.Watch(reactiveWindow, _provider.GetRequiredService<HeldMounts>(),
                    message => errors.Report(new MountedGameException(message), "closing the window"));
            }

            // Exit runs before the dispatcher stops, which is the last point where a dropped
            // D-Bus connection can still report to the UI context without aborting the process.
            desktop.Exit += (_, _) =>
            {
                watchdog.Dispose();
                try
                {
                    AvaloniaDBus.DisposeDefaultConnection();
                }
                catch (MissingMemberException e)
                {
                    logger.LogError(e, "Avalonia's D-Bus connection could not be disposed; closing the window may abort the process");
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
