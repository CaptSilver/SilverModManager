using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.GuidedInstallers;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Games.Merge;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Secrets;
using SilverModManager.Abstractions.Serialization;
using SilverModManager.App.Commandline;
using SilverModManager.App.UI;
using SilverModManager.App.UI.Settings;
using SilverModManager.Backend;
using SilverModManager.CLI;
using SilverModManager.Collections;
using SilverModManager.CrossPlatform;
using SilverModManager.DataModel;
using SilverModManager.DataModel.JsonConverters;
using SilverModManager.Games.AdvancedInstaller;
using SilverModManager.Games.AdvancedInstaller.UI;
using SilverModManager.Games.FileHashes;
using SilverModManager.Games.FOMOD;
using SilverModManager.Games.FOMOD.UI;
using SilverModManager.Games.Generic;
using SilverModManager.Library;
using SilverModManager.Networking.EpicGameStore;
using SilverModManager.Networking.Forums;
using SilverModManager.Networking.GameBanana;
using SilverModManager.Networking.GitHub;
using SilverModManager.Networking.GOG;
using SilverModManager.Networking.HttpDownloader;
using SilverModManager.Networking.ModIo;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Networking.Steam;
using SilverModManager.Networking.Thunderstore;
using NexusMods.Paths;
using SilverModManager.Platform.Proton;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Platform.Proton.Launch;
using SilverModManager.ProxyConsole;
using SilverModManager.Sdk.Library;
using SilverModManager.Secrets;
using SilverModManager.Secrets.SecretService;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Settings;
using SilverModManager.SingleProcess;
using SilverModManager.Wabbajack;

namespace SilverModManager.App;

/// <summary>
/// Which service graph a process builds.
/// </summary>
public enum HostProfile
{
    /// <summary>The main process with the window and the CLI server.</summary>
    Gui,
    /// <summary>A main process without the window, the CLI server, the nxm handler or the installer views.</summary>
    Headless,
    /// <summary>A client that forwards its command to the main process.</summary>
    Slim,
    /// <summary>The Avalonia designer: the window's services, with no CLI server or sync file.</summary>
    Designer,
}

public static class Services
{
    /// <summary>Logs the reason of every stop; resolved by the window too, which tells it about the desktop lifetime.</summary>
    private static void AddShutdownExplainer(this IServiceCollection services)
    {
        services.TryAddSingleton<ShutdownExplainer>();
        services.AddHostedService(provider => provider.GetRequiredService<ShutdownExplainer>());
    }

    public static IServiceCollection AddApp(
        this IServiceCollection services,
        bool addStandardGameLocators = true,
        StartupMode? startupMode = null)
    {
        services.Configure<HostOptions>(options =>
        {
            // Sequential execution can lead to long startup times depending on number of hostedServices.
            options.ServicesStartConcurrently = true;
            // If executed sequentially, one service taking a long time can trigger the timeout,
            // preventing StopAsync of other services from being called. 
            options.ServicesStopConcurrently = true;
        });
        startupMode ??= new StartupMode();
        var profile = ProfileOf(startupMode);
        if (profile == HostProfile.Slim)
        {
            // AddOSInterop's Game Mode detector reads the environment and /proc; the full profiles get these from the
            // launch services, which the slim client does not load.
            services.TryAddSingleton<IEnvironmentReader, ProcessEnvironmentReader>();
            services.TryAddSingleton<IProcessTracker>(_ => new ProcProcessTracker("/proc"));
            services
                .AddSingleton<TimeProvider>(_ => TimeProvider.System)
                .AddFileSystem()
                .AddOSInterop()
                .AddRuntimeDependencies()
                .AddDefaultRenderers()
                .AddSettingsManager()
                .AddSingleton<JsonConverter, AbsolutePathConverter>()
                .AddSerializationAbstractions()
                .AddSettings<LoggingSettings>()
                .AddSingleProcess(Mode.Client);

            return services;
        }

        // The window's services go first: the main graph TryAdds headless fallbacks, such as the
        // non-interactive API key prompt, that must not land next to the window's own.
        if (profile is HostProfile.Gui or HostProfile.Designer)
            services.AddInteractiveServices();

        services.AddMainServices(registerProtocols: profile != HostProfile.Headless, profile, startupMode);

        switch (profile)
        {
            case HostProfile.Gui:
                // Only the window-showing process knows which executable Steam launch lines should come back to.
                services.AddSingleProcess(Mode.Main).AddLauncherShim();
                // `loadout launch` leaves the game running after the command ends, which only this process can do.
                services.AddSingleton<WindowHost>();
                // A Steam launch option's `run` hands its game to the window, which owns the database.
                services.AddSingleton<IForwardedLaunchHandler, ForwardedLaunchHandler>();
                // A game started here must leave the window's own shutdown signals alone.
                services.LeaveSignalsToHost();
                // The host's console lifetime swallows SIGTERM/SIGINT; the window has to be told to close.
                services.TryAddSingleton<DesktopShutdownOnHostStop>();
                services.AddShutdownExplainer();
                // Steam updates games while the app is closed, so managed games are checked once at startup.
                services.AddLocalBaselineStartupPass();
                services.AddSteamUpdateWatcher();
                // A download batch the last window left unfinished continues; a headless main would lose it on exit.
                services.AddModlistDownloadResumer();
                // Steam prunes manifests of old builds; each one is read and saved while it is still there.
                Games.FromSoft.Services.AddSavedManifestsStartupPass(services);
                break;
            case HostProfile.Designer:
                // The designer has no CLI server and no sync file: it must not touch the real instance's.
                break;
            case HostProfile.Headless:
                services.AddHeadlessServices(startupMode);
                services.AddShutdownExplainer();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(profile), profile, null);
        }

        if (addStandardGameLocators)
        {
            services.AddGameLocators();
            Games.CreationEngine.Services.AddOpenMwLocator(services);
        }

        return services;
    }

    /// <summary>
    /// Picks the service graph for a process from how it was started.
    /// </summary>
    public static HostProfile ProfileOf(StartupMode startupMode)
    {
        if (startupMode.IsAvaloniaDesigner) return HostProfile.Designer;
        if (!startupMode.RunAsMain) return HostProfile.Slim;
        return startupMode.ShowUI ? HostProfile.Gui : HostProfile.Headless;
    }

    /// <summary>
    /// Everything a main process needs, with or without a window.
    /// </summary>
    private static IServiceCollection AddMainServices(this IServiceCollection services, bool registerProtocols, HostProfile profile, StartupMode startupMode)
    {
        services
            .AddEpicGameStore()
            .AddSingleton<TimeProvider>(_ => TimeProvider.System)
            .AddDataModel()
            .AddLibrary()
            .AddLibraryModels()
            .AddJobMonitor()
            .AddNexusModsCollections()
            .AddUnattendedDiagnosticActionHandlers()
            .AddProton()
            .AddHeadlessLaunch()

            .AddSettings<LoggingSettings>()
            .AddSettings<ExperimentalSettings>()
            .AddDefaultRenderers()
            .AddDefaultParsers()

            .AddSingleton<CommandLineConfigurator>()
            .AddCLI()
            .AddSettingsManager()
            .AddAdvancedInstaller()
            .AddFileExtractors()
            .AddSerializationAbstractions()
            .AddSupportedGames()
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGames()
            .AddGameServices()
            .AddMergeEngine()
            .AddYamlUserGameInstallStore()
            .AddGenericGameSupport()
            .AddLoadoutAbstractions()
            .AddFomod()
            // Before the consumers of credentials: the window can show an unlock prompt, every other process never does.
            .AddSecrets(new SecretStoreOptions
            {
                Mode = profile == HostProfile.Gui ? SecretStoreMode.Interactive : SecretStoreMode.NonInteractive,
                SecretsFile = startupMode.SecretsFile,
                Backend = startupMode.SecretBackend,
                // A launch hands the machine to a game right after start-up and must not spend it on tidying the database.
                CompactAfterMove = !startupMode.IsHeadlessRun,
            })
            .AddSecretServiceBackend()
            .AddNexusWebApi()
            .AddForums()
            .AddHttpDownloader()
            // .AddAdvancedHttpDownloader()
            .AddFileSystem()
            .AddCleanupVerbs()
            .AddStatusVerbs()
            .AddSettingsVerbs()
            .AddDatabaseVerbs()
            .AddSteamShortcutVerbs()
            .AddSteamCli()
            .AddSteamWorkshop()
            .AddGOG()
            .AddFileHashes()
            .AddTextMergeEngine()
            .AddGitHubApi()
            .AddGameBanana()
            .AddModIo()
            .AddThunderstore()
            .AddWabbajack();

        // A process that only runs a verb or a game launch must not touch the desktop's link handlers.
        if (registerProtocols) services.AddProtocolRegistration();
        return services;
    }

    /// <summary>
    /// The window, the installer views and the app object that owns them.
    /// </summary>
    private static IServiceCollection AddInteractiveServices(this IServiceCollection services)
    {
        return services
            .AddUI()
            .AddSingleton<App>()
            .AddGuidedInstallerUi()
            .AddAdvancedInstallerUi();
    }

    /// <summary>
    /// A main process that runs verbs or a game launch without a window, a CLI server or an nxm handler.
    /// </summary>
    private static IServiceCollection AddHeadlessServices(this IServiceCollection services, StartupMode startupMode)
    {
        // The sync file is how a headless main announces itself to clients; only the server is left out.
        services
            .AddSingleton<SyncFile>()
            .AddSingleton<LaunchSessionSlot>()
            .AddSettings<CliSettings>()
            .AddTransient<CliClient>()
            .AddTransient<IGuidedInstaller, NullGuidedInstaller>()
            // A launch has to start quickly and work offline.
            .OverrideSettingsForTests<FileHashesServiceSettings>(settings => settings with { SkipUpdateCheck = true });

        // Signals must reach the launch's stop handler alone, not also stop the host under a running game.
        if (startupMode.IsHeadlessRun)
        {
            services
                .AddSingleton<IHostLifetime, NoSignalHostLifetime>()
                .AddSingleton(s => new StopHandler(s.GetRequiredService<ILoggerFactory>().CreateLogger<StopHandler>()));
        }

        return services;
    }
    
    public static IServiceCollection AddSupportedGames(this IServiceCollection services)
    {
        Games.RedEngine.Services.AddRedEngineGames(services);
        Games.StardewValley.Services.AddStardewValley(services);
        Games.Larian.BaldursGate3.Services.AddBaldursGate3(services);
        Games.Larian.DivinityOriginalSin2DE.Services.AddDivinityOriginalSin2DE(services);
        Games.Larian.DivinityOriginalSinEE.Services.AddDivinityOriginalSinEE(services);
        Games.CreationEngine.Services.AddCreationEngine(services);
        Games.MountAndBlade2Bannerlord.Services.AddMountAndBlade2Bannerlord(services);
        Games.FromSoft.Services.AddFromSoftGames(services);
        Games.REEngine.Services.AddReEngineGames(services);
        Games.LoadOrderFile.Services.AddLoadOrderFileGames(services);
        Games.Unity.Services.AddUnityGames(services);
        Games.Unreal.Services.AddUnrealGames(services);
        Games.Witcher.Services.AddWitcherGames(services);
        Games.Generic.Simple.SimpleGamesServices.AddSimpleGames(services);
        return services;
    }
}
