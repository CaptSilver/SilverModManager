using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Sdk.Settings;
using NexusMods.Paths;
using SilverModManager.Sdk;

namespace SilverModManager.SingleProcess;

/// <summary>
/// Settings for the CLI server.
/// </summary>
public class CliSettings() : ISettings
{
    /// <inheritdoc />
    public static string SettingsId => "SilverModManager.SingleProcess.CliSettings";

    public static ISettingsBuilder Configure(ISettingsBuilder settingsBuilder)
    {
        return settingsBuilder.ConfigureDefault(CreateDefault).ConfigureBackend(StorageBackendOptions.Use(StorageBackends.Json)).ConfigureProperty(
            x => x.StartCliBackend,
            new PropertyOptions<CliSettings, bool>
            {
                Section = Sections.DeveloperTools,
                DisplayName = "Start CLI Backend",
                DescriptionFactory = _ => "On application start, opens a local socket that accepts CLI commands.",
            },
            new BooleanContainerOptions()
        );
    }

    /// <summary>
    /// Default constructor for the settings
    /// </summary>
    /// <param name="provider"></param>
    /// <returns></returns>
    internal static CliSettings CreateDefault(IServiceProvider provider)
    {
        var fs = provider.GetRequiredService<IFileSystem>();
        var directory = fs.GetKnownPath(KnownPath.XDG_RUNTIME_DIR);

        return new CliSettings
        {
            SyncFile = directory.Combine($"{ApplicationConstants.DataDirectoryName}-sync_file.sync"),
        };
    }

    /// <summary>
    /// If true the CLI backend will be started, otherwise it will not be started, and CLI commands will not be available.
    /// </summary>
    public bool StartCliBackend { get; set; } = true;

    /// <summary>
    /// The path to the sync file, this file is used to publish the process id of the main process. The socket it listens on and its access token are files beside it.
    /// </summary>
    public AbsolutePath SyncFile { get; set; } = default;
    
}
