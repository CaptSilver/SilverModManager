using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reactive;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Logging;
using SilverModManager.Abstractions.Serialization;
using SilverModManager.Networking.HttpDownloader;
using SilverModManager.Sdk.Settings;
using SilverModManager.App.Commandline;
using SilverModManager.App.UI;
using SilverModManager.App.UI.Settings;
using SilverModManager.Backend;
using SilverModManager.Games.FileHashes;
using SilverModManager.CrossPlatform;
using SilverModManager.DataModel;
using SilverModManager.DataModel.SchemaVersions;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Storage.Abstractions;
using NexusMods.Paths;
using SilverModManager.Platform.Proton;
using SilverModManager.Platform.Proton.Launch;
using SilverModManager.Platform.Proton.Verbs;
using SilverModManager.ProxyConsole;
using SilverModManager.Sdk;
using SilverModManager.Secrets;
using SilverModManager.SingleProcess;
using SilverModManager.SingleProcess.Exceptions;
using NLog.Extensions.Logging;
using NLog.Targets;
using ReactiveUI;
using Spectre.Console;

namespace SilverModManager.App;

public class Program
{
    private static ILogger<Program>? _logger;

    internal static ILogger<Program> Logger => _logger ?? throw new InvalidOperationException($"{nameof(Program)} has no logger until the host is built");

    [STAThread]
    public static int Main(string[] args)
    {
        MainThreadData.SetMainThread();

        // Reads lock files only: no settings, logging or host, so it answers while a game or the app is running.
        var startupMode = StartupMode.Parse(args);
        if (startupMode.IsStatus)
        {
            return StatusCommand.Run(startupMode.Args, Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), "/proc/self/mountinfo", Console.Out, Console.Error);
        }

        // Usage text only: no settings, logging or host, so `run --help` can neither fail nor start a launch.
        if (startupMode.IsRunHelp)
        {
            Console.Out.WriteLine(LaunchArgs.HelpText);
            return 0;
        }

        // Checks flock and signals on this binary only: no settings, logging or host, so nothing unrelated can fail or stall it.
        if (startupMode.IsSelftestHelper)
        {
            return SelftestHelper.Run(startupMode.Args, Console.Out, Console.Error);
        }

        // Nothing is logged yet, so a settings file that cannot be read is told to the terminal and nowhere else.
        if (!ProcessStartup.TryReadSettings(ReadLoggingSettings, message => Console.Error.WriteLine(message), out var loggingSettings))
        {
            return 1;
        }

        var steps = CreateSteps(loggingSettings);
        return ProcessStartup.Run(startupMode, args, steps);
    }

    private static LoggingSettings ReadLoggingSettings()
    {
        using var settingsHost = BuildSettingsHost();
        return settingsHost.Services.GetRequiredService<ISettingsManager>().Get<LoggingSettings>();
    }

    private static ProcessStartupSteps CreateSteps(LoggingSettings loggingSettings) => new()
    {
        BuildHost = startupMode =>
        {
            var host = BuildHost(startupMode, loggingSettings);
            _logger = host.Services.GetRequiredService<ILogger<Program>>();

            // Before anything can send a request: every handler picks the default proxy up when it is first used.
            // The slim client profile has no downloader, so the setting isn't registered there.
            var settingsManager = host.Services.GetRequiredService<ISettingsManager>();
            if (settingsManager.Configs.ContainsKey(typeof(HttpProxySettings)))
                HttpProxy.Apply(settingsManager.Get<HttpProxySettings>(), Logger);
            return host;
        },
        ReadSyncInfo = services => services.GetRequiredService<SyncFile>().GetSyncInfo(),
        CanConnect = (services, port) => CanConnectToProcess(services.GetRequiredService<ILogger<Program>>(), port, services),
        IsOurProcess = IsOurProcess,
        ClearStaleMain = (services, pid) => services.GetRequiredService<SyncFile>().ReleaseStale(pid),
        OpenDatabase = OpenDatabase,
        TryClaimMain = (services, kind, port) => services.GetRequiredService<SyncFile>().TrySetMain(kind, port),
        ReleaseMain = services => services.GetRequiredService<SyncFile>().ReleaseMain(),
        CloseDatabase = CloseDatabase,
        ReleaseLaunchSession = services => services.GetService<LaunchSessionSlot>()?.Current?.Release(),
        Notify = (services, message) => services.GetRequiredService<IDesktopNotifier>().Notify("SilverModManager", message),
        InstallGlobalHandlers = services =>
        {
            var logger = services.GetRequiredService<ILogger<Program>>();
            TaskScheduler.UnobservedTaskException += (sender, eventArgs) =>
            {
                LogMessages.UnobservedTaskException(logger, eventArgs.Exception, sender, sender?.GetType());
                eventArgs.SetObserved();
            };

            RxApp.DefaultExceptionHandler = Observer.Create<Exception>(ex =>
            {
                LogMessages.UnobservedReactiveThrownException(logger, ex);
            });
        },
        RunCliAsMain = (services, startupMode) => RunCliTaskAsMain(services, startupMode),
        RunCliRemotely = (services, startupMode) => RunCliTaskRemotely(services, startupMode),
        RunLaunch = LaunchRun.RunAsync,
        TryPassThrough = LaunchRun.TryPassThroughAsync,
        ForwardLaunch = LaunchRun.ForwardAsync,
        DescribeHeadlessMain = (services, kind, pid) => HeadlessMainRefusal.Describe(kind, pid, services.GetRequiredService<IEnvironmentReader>().Get("XDG_RUNTIME_DIR")),
        RunMcp = Mcp.McpServerRunner.RunAsync,
        RunUi = services => Startup.Main(services, []),
    };

    /// <summary>
    /// Closes the connection, the store and the RocksDB backend under it, in that order.
    /// </summary>
    /// <remarks>
    /// Only the backend's dispose closes RocksDB and lets go of its lock file. The container would get to it
    /// when the host is disposed, but that is after the sync file slot is released, and the next main opens
    /// the database as soon as it holds the slot. All three disposes are idempotent, so the container's later
    /// pass is harmless.
    /// </remarks>
    public static void CloseDatabase(IServiceProvider services)
    {
        (services.GetService<IConnection>() as IDisposable)?.Dispose();
        (services.GetService<IDatomStore>() as IDisposable)?.Dispose();
        (services.GetService<IStoreBackend>() as IDisposable)?.Dispose();
    }

    private static void OpenDatabase(IServiceProvider services)
    {
        var dataModelSettings = services.GetRequiredService<ISettingsManager>().Get<DataModelSettings>();
        var fileSystem = services.GetRequiredService<IFileSystem>();
        var osInterop = services.GetRequiredService<IOSInterop>();

        var modelExists = dataModelSettings.MnemonicDBPath.ToPath(fileSystem).DirectoryExists();

        // Both apps would treat a game folder managed by the other as their own, so a
        // loadout left applied by upstream gets recorded as the game's original state.
        if (UpstreamData.Exists(fileSystem))
        {
            Logger.LogWarning("Upstream Nexus Mods App data found at {Path}; unmanage shared games there first", UpstreamData.DataModelPath(fileSystem));
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var archiveLocation = dataModelSettings.ArchiveLocations[0].ToPath(fileSystem);
                var mount = await osInterop.GetFileSystemMount(archiveLocation);
                if (mount is not null) Logger.LogInformation("Archives are stored at {Path} on mount {Mount}", archiveLocation, mount);
                else Logger.LogWarning("Failed to find file system mount for {Path}", archiveLocation);
            }
            catch (Exception e)
            {
                Logger.LogWarning(e, "Failed to get file system mounts");
            }
        });

        var migration = services.GetRequiredService<MigrationService>();
        if (modelExists)
        {
            // The copy has to be taken before the migrations: afterwards it would hold the already-changed database,
            // and a failed or unwanted update could not be undone from it.
            if (migration.WouldChangeAnExistingDatabase) BackUpBeforeMigrating(services);

            // Run the migrations. GetResult rather than Wait, so a failure reaches the startup's report unwrapped.
            migration.MigrateAll().GetAwaiter().GetResult();
        }
        else
        {
            // Otherwise, perform the initial setup
            migration.InitialSetup().GetAwaiter().GetResult();
        }

        // Bounded and never prompting: a keyring that is down leaves the app signed out, it does not stop it starting.
        SecretStartup.PrimeAsync(services, CancellationToken.None).Wait();
    }

    // A backup that cannot be taken (no free space, an unwritable folder) is reported but does not keep the app from
    // starting: the person may still want to open it to free the space.
    private static void BackUpBeforeMigrating(IServiceProvider services)
    {
        try
        {
            var time = services.GetRequiredService<TimeProvider>();
            var result = services.GetRequiredService<DatabaseBackup>()
                .Take(DatabaseBackupReason.BeforeMigration, ApplicationConstants.Version.ToString(), time.GetUtcNow());
            Logger.LogInformation("Backed up the database to {Path} before running migrations; removed the previous backup: {Removed}", result.Backup.Folder, result.Removed ?? "none");
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "The database could not be backed up before running migrations; continuing without a backup");
        }
    }

    internal static bool IsOurProcess(Process process)
    {
        try
        {
            // The window and the command line client are the same binary, so a main of ours has this process's name.
            using var current = Process.GetCurrentProcess();
            return string.Equals(process.ProcessName, current.ProcessName, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            // Unreadable (the process just exited, or belongs to another user): not proof that it is someone else's.
            return true;
        }
    }

    private const int HeartbeatAttempts = 2;

    /// <summary>
    /// Whether the main process on <paramref name="port"/> says who it is. Only the greeting is asked for, so nothing
    /// the main is busy with can delay the answer. One miss is retried: the first connection may just have landed
    /// while the main was catching up.
    /// </summary>
    internal static async Task<bool> CanConnectToProcess(ILogger logger, int port, IServiceProvider services)
    {
        var client = services.GetRequiredService<CliClient>();

        for (var attempt = 1; attempt <= HeartbeatAttempts; attempt++)
        {
            try
            {
                await client.ProbeAsync();
                return true;
            }
            catch (VersionMismatch e)
            {
                // It answered, so it is alive: another build is no reason to close the user's window. The command that
                // follows is refused in words.
                logger.LogInformation("The process on `{Port}` is another build: {Reason}", port, e.Message);
                return true;
            }
            catch (Exception e) when (e is NoMainProcessStarted or HeadlessMainRunning)
            {
                // The slot emptied (or changed hands) between the read that sent us here and the probe, so there is no
                // window to be unreachable. Startup reads the slot again and decides; counting it busy would refuse a
                // start that has nothing in its way.
                logger.LogInformation("The main process on `{Port}` is gone: {Reason}", port, e.Message);
                return true;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Exception connecting to process on `{Port}` (attempt {Attempt} of {Attempts})", port, attempt, HeartbeatAttempts);
            }
        }

        return false;
    }

    private static async Task<int> RunCliTaskRemotely(IServiceProvider services, StartupMode startupMode)
    {
        var client = services.GetRequiredService<CliClient>();
        var syncFile = services.GetRequiredService<SyncFile>();
        try
        {
            return await client.ExecuteCommand(startupMode.Args, AnsiConsole.Console);
        }
        catch (NoMainProcessStarted _) when (!startupMode.StartsUiWhenNoMainRunning)
        {
            // The verb needs the main process because that is what owns the database. Run
            // it in a headless main that exits when the verb is done. Starting a plain main
            // (no arguments) would open the UI and leave the process running.
            var interop = services.GetRequiredService<IOSInterop>();
            var ownExe = interop.GetRunningExecutablePath(out var _);
            Logger.LogInformation("No main process started, running verb in headless main {OwnExe}", ownExe);
            var processInfo = new ProcessStartInfo
            {
                FileName = ownExe.ToString(),
                // Inherit stdio so the verb's output reaches this terminal.
                UseShellExecute = false,
            };
            foreach (var arg in startupMode.HeadlessMainArgs) processInfo.ArgumentList.Add(arg);

            using var process = Process.Start(processInfo);
            if (process is null)
            {
                Logger.LogError("Failed to start headless main {OwnExe}", ownExe);
                return 1;
            }

            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (NoMainProcessStarted _)
        {
            var interop = services.GetRequiredService<IOSInterop>();
            var ownExe = interop.GetRunningExecutablePath(out var _);
            Logger.LogInformation("No main process started, starting {OwnExe}", ownExe);
            var processInfo = new ProcessStartInfo
            {
                FileName = ownExe.ToString(),
                Arguments = "",
                UseShellExecute = true,
            };
            var process = Process.Start(processInfo);
            if (process is null)
            {
                Logger.LogError("Failed to start main process {OwnExe}", ownExe);
                return 1;
            }
            else
            {
                Logger.LogInformation("Started main process {OwnExe} with id {ProcessId}", ownExe, process.Id);
            }

            var st = Stopwatch.StartNew();
            while (!syncFile.IsMainRunning)
            {
                await Task.Delay(100);
                if (st.Elapsed > TimeSpan.FromSeconds(60))
                {
                    Logger.LogError("Main process {OwnExe} did not start", ownExe);
                    return 1;
                }
            }

            return await client.ExecuteCommand(startupMode.Args, AnsiConsole.Console);
        }
    }

    /// <summary>
    /// Runs the CLI task in this process. 
    /// </summary>
    private static Task<int> RunCliTaskAsMain(IServiceProvider provider, StartupMode startupMode)
    {
        if (!startupMode.ExecuteCli)
            return Task.FromResult(0);
        var configurator = provider.GetRequiredService<CommandLineConfigurator>();
        Logger.LogInformation("Starting with Spectre.Cli");
        return configurator.RunAsync(startupMode.Args, new SpectreRenderer(AnsiConsole.Console), CancellationToken.None);
    }

    private static IHost BuildSettingsHost()
    {
        var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddSingleton(FileSystem.Shared)
                .AddSettingsManager()
                .AddSerializationAbstractions()
                .AddStorageBackend<JsonStorageBackend>()
                .AddSettings<LoggingSettings>()
                .AddSettings<ExperimentalSettings>()
                .AddSettings<CliSettings>()
            )
            .ConfigureLogging((_, builder) => builder
                .ClearProviders()
                .SetMinimumLevel(LogLevel.Trace)
            )
            .Build();

        return host;
    }

    /// <summary>
    /// Constructs the host for the application, if <paramref name="slimMode"/> is true, the host will not register
    /// most of the services, and will only register what is required to proxy the app to the main process.
    /// <paramref name="isAvaloniaDesigner"/> should be set to true when constructing the host for the Avalonia Designer
    /// and will use the in memory database 
    /// </summary>
    private static IHost BuildHost(
        StartupMode startupMode,
        LoggingSettings loggingSettings)
    {
        var observableTarget = new ObservableLoggingTarget();
        var host = new HostBuilder().ConfigureServices(services =>
        {
            var s = services.AddApp(startupMode: startupMode).Validate();

            // Registered whatever ShowExceptions says: that setting hides crash dialogs only, and refusals logged
            // through the same source still have to reach the user. The consumer applies the setting.
            s.AddSingleton<IObservableExceptionSource, ObservableLoggingTarget>(_ => observableTarget);

            if (startupMode.IsAvaloniaDesigner)
            {
                s.OverrideSettingsForTests<DataModelSettings>(settings => settings with { UseInMemoryDataModel = true, });
                s.OverrideSettingsForTests<FileHashesServiceSettings>(settings => settings with { UseInMemoryLocalBaseline = true, });
            }
        })
        .ConfigureLogging((_, builder) => AddLogging(observableTarget, builder, loggingSettings, startupMode))
        .Build();

        return ApplicationConstants.IsDebug ? new DebuggingHost(host) : host;
    }

    /// <summary>
    /// The MCP server always logs to stderr: a Release build defaults the console setting off, and the client's server
    /// log is the only place a stdio server's problems show up.
    /// </summary>
    public static bool WantsConsoleTarget(LoggingSettings settings, StartupMode startupMode) => settings.LogToConsole || startupMode.IsMcp;

    /// <summary>
    /// The console log target. An <c>mcp</c> process writes it to stderr, because its stdout carries the protocol and a
    /// log line there would corrupt a frame.
    /// </summary>
    public static ConsoleTarget CreateConsoleTarget(StartupMode startupMode) => new("console")
    {
        Layout = "${processtime} [${level:uppercase=true}] ${message:withexception=true}",
        StdErr = startupMode.IsMcp,
    };

    private static void AddLogging(ObservableLoggingTarget observableLoggingTarget, ILoggingBuilder loggingBuilder, LoggingSettings settings, StartupMode startupMode)
    {
        var fs = FileSystem.Shared;

        const string defaultLayout = "${processtime} [${level:uppercase=true}] (${logger}) ${message:withexception=true}";
        const string defaultHeader = "############ SilverModManager log file - ${longdate} ############";

        var (logFile, archiveFile) = LogFileSelection.Select(settings, startupMode);
        var fileTarget = new FileTarget("file")
        {
            FileName = logFile.ToPath(fs).GetFullPath(),
            ArchiveFileName = archiveFile.ToPath(fs).GetFullPath(),
        };

        fileTarget.ArchiveOldFileOnStartup = true;
        fileTarget.MaxArchiveDays = settings.MaxArchivedFiles;
        fileTarget.Layout = defaultLayout;
        fileTarget.Header = defaultHeader;

        var sinks = new List<NLog.Targets.Target>();
        if (WantsConsoleTarget(settings, startupMode)) sinks.Add(CreateConsoleTarget(startupMode));
        sinks.Add(fileTarget);
        sinks.Add(observableLoggingTarget);

        // Own factory instead of NLog's global one, so the exit hooks flush exactly the writers built here.
        var factory = new NLog.LogFactory { Configuration = LoggingSetup.CreateConfiguration(sinks) };
        LoggingSetup.FlushOnProcessEnd(factory);

        LoggingSetup.ConfigureBuilder(loggingBuilder, factory, settings.MinimumLevel, LoggingSetup.PerFileRequested(new ProcessEnvironmentReader()));
    }

    /// <summary>
    /// Don't Delete this method. It's used by the Avalonia Designer.
    /// </summary>
    // ReSharper disable once UnusedMember.Local
    // ReSharper disable once UnusedMember.Global
    public static AppBuilder BuildAvaloniaApp()
    {
        var startupMode = new StartupMode()
        {
            RunAsMain = true,
            ShowUI = false,
            ExecuteCli = false,
            IsAvaloniaDesigner = true,
            Args = [],
            OriginalArgs = [],
        };

        var host = BuildHost(startupMode, LoggingSettings.CreateDefault());

        host.StartAsync().GetAwaiter().GetResult();

        DesignerUtils.Activate(host.Services);

        return Startup.BuildAvaloniaApp(host.Services);
    }
}

file class DebuggingHost : IHost
{
    private readonly IHost _inner;
    private readonly ILogger _logger;

    public DebuggingHost(IHost inner)
    {
        _inner = inner;
        _logger = inner.Services.GetRequiredService<ILogger<DebuggingHost>>();
    }

    public Task StartAsync(CancellationToken cancellationToken) => _inner.StartAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken) => _inner.StopAsync(cancellationToken);
    public IServiceProvider Services => _inner.Services;

    [SuppressMessage("ReSharper", "LocalizableElement")]
    public void Dispose()
    {
        // NOTE(erri120): I'm doing reflection and you can't stop me.
        if (_inner.Services is not ServiceProvider services) throw new NotSupportedException();

        var rootPropertyInfo = services.GetType().GetProperty(name: "Root", BindingFlags.Instance | BindingFlags.NonPublic);
        if (rootPropertyInfo is null) throw new NotSupportedException();

        var root = rootPropertyInfo.GetMethod?.Invoke(services, parameters: null);
        if (root is not IServiceScope scope) throw new NotSupportedException();
        if (scope.GetType().Name != "ServiceProviderEngineScope") throw new NotSupportedException();

        var fieldInfo = scope.GetType().GetField("_disposables", BindingFlags.NonPublic | BindingFlags.Instance);
        if (fieldInfo is null) throw new NotSupportedException();

        var fieldValue = fieldInfo.GetValue(scope);
        if (fieldValue is not List<object> tempList) throw new NotSupportedException();

        var disposableServices = tempList.ToArray();
        Log("Disposing `{0}` services", disposableServices.Length);

        Reloaded.Memory.Utilities.Box<bool> didDispose = false;

        _ = Task.Run(async () =>
        {
            var delay = TimeSpan.FromSeconds(5);
            await Task.Delay(delay);

            // ReSharper disable once AccessToModifiedClosure
            bool isDisposed = didDispose;
            if (isDisposed) return;

            Log("Failed to dispose `{0}` services withing `{1}` seconds", disposableServices.Length, delay.TotalSeconds);
            foreach (var disposableService in disposableServices)
            {
                var disposableType = disposableService switch
                {
                    IDisposable => "sync",
                    IAsyncDisposable => "async",
                    _ => throw new NotSupportedException(),
                };

                Log("Type={0} HashCode={1} DisposableType={2}", disposableService.GetType(), disposableService.GetHashCode(), disposableType);
            }

            // NOTE(erri120): If you landed here, that means the app is probably stuck shutting down.
            // Use this opportunity to further debug the issue. You can see all the services that need
            // disposing by inspecting the variables above and checking the logs.
            if (Debugger.IsAttached) Debugger.Break();
            // if (ApplicationConstants.IsCI) Environment.Exit(exitCode: 1);
        });

        _inner.Dispose();
        didDispose = true;
    }

    private void Log(string format, params object?[] arguments)
    {
        _logger.LogDebug(format, arguments);
        if (ApplicationConstants.IsCI) Console.WriteLine(format, arguments);
    }
}
