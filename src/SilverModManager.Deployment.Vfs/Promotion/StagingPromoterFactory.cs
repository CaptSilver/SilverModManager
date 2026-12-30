using Microsoft.Extensions.Logging;
using NexusMods.Paths;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.Deployment.Vfs;

/// <summary>
/// Builds the <see cref="StagingPromoter"/> for an installation. A promoter works on one
/// installation's staging directory, so the container holds this factory rather than a promoter.
/// </summary>
public sealed class StagingPromoterFactory(IPromotionSink sink, ISettingsManager settings, ILoggerFactory loggerFactory, IFileSystem fileSystem)
{
    // Staged files are ephemeral (cleared right after promotion) and FindChanged must verify real
    // bytes on disk rather than accepting a stat-only catalog hit, so promoters always hash directly.
    private readonly XxHash3FileHasher _hasher = new();

    /// <param name="root">The mounted folder; what the game wrote is recorded under it.</param>
    public StagingPromoter For(GameInstallMetadataId installation, GamePath root)
    {
        var vfsSettings = settings.Get<VfsSettings>();
        var staging = new StagingDirectory(vfsSettings.StagingLocation.ToPath(fileSystem), installation);
        return new StagingPromoter(staging, root, sink, _hasher, loggerFactory.CreateLogger<StagingPromoter>(), Size.From(vfsSettings.PromotionSizeCapBytes));
    }
}
