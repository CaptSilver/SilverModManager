using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Paths;
using SilverModManager.Abstractions.Downloads;
using SilverModManager.Networking.HttpDownloader;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Wabbajack.Acquire;

/// <summary>
/// An <see cref="HttpDownloadJob"/> that is the whole download, so the Downloads page lists it. It downloads exactly as
/// the base job does, with its resume and pause. The base job is not listed itself because the HTTP job inside a
/// Nexus Mods or library download would then be listed twice; use this one only as the outermost job.
/// </summary>
public sealed record TrackedHttpDownloadJob : HttpDownloadJob, ITrackedDownloadJob
{
    /// <inheritdoc/>
    public string DisplayName { get; init; } = "";

    /// <inheritdoc/>
    public string SourceName => Uri.Host;

    /// <inheritdoc/>
    public Uri? PageUri => DownloadPageUri;

    /// <inheritdoc/>
    public string? GroupName { get; init; }

    /// <summary>Starts a download of <paramref name="url"/> that is listed as <paramref name="name"/>, part of <paramref name="groupName"/> when given.</summary>
    public static IJobTask<HttpDownloadJob, AbsolutePath> Create(IServiceProvider provider, Uri url, string name, AbsolutePath destination, string? groupName = null)
    {
        var job = new TrackedHttpDownloadJob
        {
            Uri = url,
            // The list's address can carry a key in its query.
            DownloadPageUri = new Uri(url.GetLeftPart(UriPartial.Path)),
            Destination = destination,
            Logger = provider.GetRequiredService<ILogger<HttpDownloadJob>>(),
            Client = provider.GetRequiredService<HttpClient>(),
            DisplayName = name,
            GroupName = groupName,
        };
        return provider.GetRequiredService<IJobMonitor>().Begin<HttpDownloadJob, AbsolutePath>(job);
    }
}
