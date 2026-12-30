using System.Text.Json;
using SilverModManager.Sdk.Hashes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SilverModManager.Abstractions.Library.Installers;
using SilverModManager.Abstractions.Loadouts;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Paths.Trees;
using NexusMods.Paths.Trees.Traits;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Games.RedEngine.ModInstallers;

public class RedModInstaller : ALibraryArchiveInstaller
{
    public RedModInstaller(IServiceProvider serviceProvider) : base(serviceProvider, serviceProvider.GetRequiredService<ILogger<RedModInstaller>>())
    {
        _fileStore = serviceProvider.GetRequiredService<IFileStore>();
    }
    
    private static readonly RelativePath InfoJson = "info.json";
    private static readonly RelativePath Mods = "mods";
    private readonly IFileStore _fileStore;
    
    private async Task<RedModInfo?> ReadInfoJson(Hash hash, CancellationToken cancellationToken)
    {
        await using var stream = await _fileStore.GetFileStream(FileIdentity.XxHash3(hash), cancellationToken);
        return await JsonSerializer.DeserializeAsync<RedModInfo>(stream, cancellationToken: cancellationToken);
    }

    public override async ValueTask<InstallerResult> ExecuteAsync(
        LibraryArchive.ReadOnly libraryArchive,
        LoadoutItemGroup.New loadoutGroup,
        ITransaction tx,
        Loadout.ReadOnly loadout,
        CancellationToken cancellationToken)
    {
        var tree = LibraryArchiveTreeExtensions.GetTree(libraryArchive);
        var infosList = new List<(KeyedBox<RelativePath, LibraryArchiveTree>  File, RedModInfo InfoJson)>();
        var archiveName = libraryArchive.AsLibraryFile().FileName.ToString();

        foreach (var f in tree.GetFiles())
        {
            if (f.Key().FileName != InfoJson)
                continue;

            RedModInfo? infoJson;
            try
            {
                infoJson = await ReadInfoJson(f.Item.LibraryFile.Value.Hash, cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new InvalidRedModManifestException(archiveName, f.Item.Path, ex);
            }

            if (infoJson is null)
                throw new InvalidRedModManifestException(archiveName, f.Item.Path);

            infosList.Add((f, infoJson));
        }

        if (infosList.Count == 0) return new NotSupported(Reason: $"Archive contains no valid redmod files named `{InfoJson}`");

        foreach (var (file, infoJson) in infosList.OrderBy(x => x.InfoJson.Name))
        {
            // Only the archive root has no parent, and a file is never the root.
            var modFolder = file.Parent() ?? throw new InvalidOperationException($"`{InfoJson}` at `{file.Item.Path}` has no folder to install the mod from");
            var parentName = modFolder.Segment();

            foreach (var childNode in modFolder.GetFiles().OrderBy(f => f.Item.Path))
            {
                var relativePath = childNode.Item.Path.RelativeTo(modFolder.Item.Path);
                var joinedPath = Mods.Join(parentName).Join(relativePath);

                _ = childNode.ToLoadoutFile(loadout.Id, loadoutGroup.Id, tx, new GamePath(LocationId.Game, joinedPath));
            }
        }

        return new Success();
    }
}

internal class RedModInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
    
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;
    
    [JsonPropertyName("description")]
    public string? Description { get; set; } = string.Empty;
}
