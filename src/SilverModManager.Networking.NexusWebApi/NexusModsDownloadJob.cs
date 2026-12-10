using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.HttpDownloads;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.HttpDownloader;
using NexusMods.Paths;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;

namespace SilverModManager.Networking.NexusWebApi;

public class NexusModsDownloadJob : INexusModsDownloadJob, IJobDefinitionWithStart<NexusModsDownloadJob, AbsolutePath>
{
    public required ILogger Logger { private get; init; }
    public required IJobTask<IHttpDownloadJob, AbsolutePath> HttpDownloadJob { get; init; }
    public required NexusModsFileMetadata.ReadOnly FileMetadata { get; init; }

    /// <inheritdoc/>
    public string? GroupName { get; init; }

    /// <inheritdoc/>
    public AbsolutePath Destination => HttpDownloadJob.JobDefinition.Destination;

    /// <inheritdoc/>
    public string DisplayName => FileMetadata.Name;

    /// <inheritdoc/>
    public string SourceName => "Nexus Mods";

    /// <inheritdoc/>
    public Uri? PageUri => HttpDownloadJob.JobDefinition.DownloadPageUri;

    /// <inheritdoc/>
    public IJobTask? Transfer => HttpDownloadJob;

    public static IJobTask<NexusModsDownloadJob, AbsolutePath> Create(
        IServiceProvider provider,
        IJobTask<HttpDownloadJob, AbsolutePath> httpDownloadJob,
        NexusModsFileMetadata.ReadOnly fileMetadata,
        string? groupName = null)
    {
        var monitor = provider.GetRequiredService<IJobMonitor>();
        var job = new NexusModsDownloadJob
        {
            Logger = provider.GetRequiredService<ILogger<NexusModsDownloadJob>>(),
            HttpDownloadJob = httpDownloadJob,
            FileMetadata = fileMetadata,
            GroupName = groupName,
        };

        return monitor.Begin<NexusModsDownloadJob, AbsolutePath>(job);
    }

    public async ValueTask<AbsolutePath> StartAsync(IJobContext<NexusModsDownloadJob> context)
    {
        try
        {
            return await HttpDownloadJob;
        }
        catch (TaskCanceledException)
        {
            // Propagate cancellation so upstream jobs (e.g. AddDownloadJob) can abort follow-up actions.
            Logger.LogInformation("Download cancelled by user for file `{GameId}/{ModId}/{FileId}`", FileMetadata.Uid.GameId, FileMetadata.ModPage.Uid.ModId, FileMetadata.Uid.FileId);
            throw;
        }
        catch (Exception e)
        {
            // A plain refusal (the host kept dropping the connection) reaches the user through the failed job; an Error line would also open the crash dialog.
            Logger.LogFailure(e, "Exception while downloading file `{GameId}/{ModId}/{FileId}`", FileMetadata.Uid.GameId, FileMetadata.ModPage.Uid.ModId, FileMetadata.Uid.FileId);
            throw;
        }
    }

    /// <inheritdoc/>
    public ValueTask AddMetadata(ITransaction tx, LibraryFile.New libraryFile)
    {
        // The download was written to a temporary file, so the row would otherwise be named after that.
        libraryFile.FileName = ArchiveFileName(HttpDownloadJob.JobDefinition.Uri, FileMetadata.Name);
        libraryFile.GetLibraryItem(tx).Name = FileMetadata.Name;

        // Not using .New here because we can't use the LibraryItem Id and don't have the LibraryItem in this method
        tx.Add(libraryFile.Id, NexusModsLibraryItem.FileMetadataId, FileMetadata.Id);
        tx.Add(libraryFile.Id, NexusModsLibraryItem.ModPageMetadataId, FileMetadata.ModPage.Id);

        _ = new DownloadedFile.New(tx, libraryFile.Id)
        {
            DownloadPageUri = HttpDownloadJob.JobDefinition.DownloadPageUri,
            LibraryFile = libraryFile,
        };

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The archive's own name: the last segment of the download link's path, which the Nexus Mods CDN ends with the
    /// uploaded file's name. A link without one falls back to the file's name on the mod page.
    /// </summary>
    internal static RelativePath ArchiveFileName(Uri downloadLink, string pageFileName)
    {
        var segment = Uri.UnescapeDataString(downloadLink.AbsolutePath.Split('/')[^1]).Trim();
        if (segment.Length == 0 || segment is "." or "..")
            segment = pageFileName.Trim();

        // A name never holds a directory, whatever the page or the link says.
        return RelativePath.FromUnsanitizedInput(segment.Replace('/', '_').Replace('\\', '_'));
    }
}
