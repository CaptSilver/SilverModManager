using JetBrains.Annotations;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Abstractions.Downloads;

/// <summary>
/// A job the Downloads page lists as one download. It is the outermost job of a transfer, whatever it produces: a job
/// that ends in a library file of its own kind (a release asset, a Thunderstore package) is listed through this, and a
/// job that ends in a downloaded file is an <see cref="ITrackedDownloadJob"/>. A job that only moves bytes for another
/// (the HTTP job inside a Nexus download) is not listed, or it would be listed twice.
/// </summary>
[PublicAPI]
public interface IListedDownload : IJobDefinition
{
    /// <summary>The name shown for the download; empty when the source has none yet; a job that is also an <see cref="IDownloadJob"/> is then listed by its destination's file name.</summary>
    string DisplayName { get; }

    /// <summary>Where the file comes from as the user knows it, such as "Nexus Mods" or "MEGA".</summary>
    string SourceName { get; }

    /// <summary>The page the file is downloaded from, without a query, which can carry a key; null when there is none.</summary>
    Uri? PageUri { get; }

    /// <summary>What the download is part of, such as the name of a modlist; null when it stands alone.</summary>
    string? GroupName => null;

    /// <summary>
    /// The job that moves the bytes when this one hands them to another, which then reports progress and takes pause,
    /// resume and cancel. Null when this job moves them itself or reports them itself.
    /// </summary>
    IJobTask? Transfer => null;
}
