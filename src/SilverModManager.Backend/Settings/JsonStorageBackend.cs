using System.Text;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.Backend;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
public sealed class JsonStorageBackend : IStorageBackend
{
    public StorageBackendId Id { get; } = StorageBackends.Json;

    private readonly ILogger _logger;
    private readonly Lazy<JsonSerializerOptions> _jsonOptions;
    private readonly AbsolutePath _configDirectory;

    /// <summary>
    /// Constructor.
    /// </summary>
    public JsonStorageBackend(
        ILogger<JsonStorageBackend> logger,
        IServiceProvider serviceProvider)
    {
        _logger = logger;
        _jsonOptions = new Lazy<JsonSerializerOptions>(serviceProvider.GetRequiredService<JsonSerializerOptions>);

        var fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
        _configDirectory = GetConfigsFolderPath(fileSystem);
        _configDirectory.CreateDirectory();
    }

    internal static AbsolutePath GetConfigsFolderPath(IFileSystem fileSystem)
    {
        return fileSystem.GetKnownPath(KnownPath.XDG_DATA_HOME).Combine($"{ApplicationConstants.DataDirectoryName}/Configs");
    }

    private AbsolutePath GetConfigPath<T>(string? key) where T : ISettings
    {
        return _configDirectory.Combine($"{SettingsIds.For<T>(key, '_')}.json");
    }

    // The failure logs name the type and the file only: a settings value or file may hold a secret, and a log is read by more people than the file.
    private bool Serialize<T>(Stream stream, T value, AbsolutePath configPath) where T : class
    {
        try
        {
            JsonSerializer.Serialize(stream, value, _jsonOptions.Value);
            stream.Flush();
            // Without this the rename can reach the disk before the data does, and a power cut leaves an empty file under the real name.
            if (stream is FileStream fileStream) fileStream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while serializing `{Type}` to `{ConfigPath}`", typeof(T), configPath);
            return false;
        }
    }

    private T? Deserialize<T>(string json, AbsolutePath configPath) where T : class
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, _jsonOptions.Value);
            return value;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while deserializing `{Type}` from `{ConfigPath}`", typeof(T), configPath);
            return null;
        }
    }

    /// <inheritdoc/>
    public void Save<T>(T value, string? key) where T : class, ISettings, new()
    {
        var configPath = GetConfigPath<T>(key);

        // Write beside the target and rename over it, so a failed or interrupted save leaves the previous file intact.
        var temp = configPath.Parent.Combine($"{configPath.FileName}.tmp-{Guid.NewGuid():N}");
        try
        {
            bool serialized;
            using (var stream = temp.Open(FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                serialized = Serialize(stream, value, configPath);
            }

            if (serialized) temp.FileSystem.MoveFile(temp, configPath, overwrite: true);
        }
        finally
        {
            if (temp.FileExists) temp.Delete();
        }
    }

    /// <inheritdoc/>
    public T? Load<T>(string? key) where T : class, ISettings, new()
    {
        var configPath = GetConfigPath<T>(key);
        if (!configPath.FileExists) return null;

        using var stream = configPath.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sr = new StreamReader(stream, Encoding.UTF8);

        var json = sr.ReadToEnd();
        return Deserialize<T>(json, configPath);
    }

    /// <inheritdoc/>
    public void Dispose() {}
}
