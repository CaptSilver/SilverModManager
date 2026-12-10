using JetBrains.Annotations;

namespace SilverModManager.Abstractions.Downloads;

/// <summary>
/// A listed download whose result is the downloaded file: the outermost job of a transfer, whatever host it comes from.
/// A job that only moves bytes for another (the HTTP job inside a Nexus download) is not tracked, or it would be listed twice.
/// </summary>
[PublicAPI]
public interface ITrackedDownloadJob : IDownloadJob, IListedDownload;
