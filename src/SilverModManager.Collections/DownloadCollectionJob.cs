using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Collections;

/// <summary>
/// Per-item outcomes that prevented a collection from finishing its downloads automatically.
/// </summary>
public sealed record DownloadCollectionResult(
    IReadOnlyList<DownloadCollectionJob.FailedItem> FailedItems,
    IReadOnlyList<(CollectionDownload.ReadOnly Download, Uri Uri)> ManualOnlyItems)
{
    public bool HasFailures => FailedItems.Count > 0;
    public bool HasManualOnly => ManualOnlyItems.Count > 0;
    public bool HasMissingItems => HasFailures || HasManualOnly;
}

public class DownloadCollectionJob : IJobDefinitionWithStart<DownloadCollectionJob, DownloadCollectionResult>
{
    public required ILogger<DownloadCollectionJob> Logger { get; init; }
    public required CollectionRevisionMetadata.ReadOnly RevisionMetadata { get; init; }
    public required CollectionDownloader.ItemType ItemType { get; init; }
    public required CollectionDownloader Downloader { get; init; }
    public required IDb Db { get; init; }
    public required LoadoutId Target { get; init; }
    public required int MaxDegreeOfParallelism { get; init; }

    private readonly ConcurrentQueue<FailedItem> _failedItems = new();
    private readonly ConcurrentQueue<(CollectionDownload.ReadOnly Download, Uri Uri)> _manualOnlyItems = new();

    /// <summary>
    /// The items that failed to download, with the exception behind each failure. Complete once the job finishes.
    /// </summary>
    public IReadOnlyList<FailedItem> FailedItems => _failedItems.ToArray();

    /// <summary>
    /// The external items the host refused to serve directly and marked manual-only. Complete once the job finishes.
    /// </summary>
    public IReadOnlyList<(CollectionDownload.ReadOnly Download, Uri Uri)> ManualOnlyItems => _manualOnlyItems.ToArray();

    /// <summary>
    /// A collection item whose download threw an exception.
    /// </summary>
    public record FailedItem(CollectionDownload.ReadOnly Download, string Name, Exception Exception)
    {
        public string Reason => Exception.Message;
    }

    public async ValueTask<DownloadCollectionResult> StartAsync(IJobContext<DownloadCollectionJob> context)
    {
        _failedItems.Clear();
        _manualOnlyItems.Clear();

        var downloads = RevisionMetadata.Downloads.ToArray();

        await Parallel.ForAsync(fromInclusive: 0, toExclusive: downloads.Length, parallelOptions: new ParallelOptions
        {
            CancellationToken = context.CancellationToken,
            MaxDegreeOfParallelism = MaxDegreeOfParallelism == -1 ? Environment.ProcessorCount : MaxDegreeOfParallelism,
        }, body: async (index, token) =>
        {
            var download = downloads[index];
            if (!CollectionDownloader.DownloadMatchesItemType(download, ItemType)) return;
            if (CollectionDownloader.GetStatus(download, Db).IsDownloaded()) return;

            try
            {
                if (download.TryGetAsCollectionDownloadNexusMods(out var nexusModsDownload))
                {
                    await Downloader.Download(nexusModsDownload, Target, token);
                }
                else if (download.TryGetAsCollectionDownloadExternal(out var externalDownload))
                {
                    await Downloader.Download(externalDownload, Target, token);
                    var currentDb = Downloader.CurrentDb;
                    if (externalDownload.Rebase(currentDb).IsManualOnly && !CollectionDownloader.GetStatus(download, currentDb).IsDownloaded())
                    {
                        _manualOnlyItems.Enqueue((download, externalDownload.Uri));
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // ignored
            }
            catch (Exception e)
            {
                Logger.LogFailure(e, "Exception while downloading `{DownloadName}` from `{CollectionName}/{RevisionNumber}`", download.Name, download.CollectionRevision.Collection.Slug, download.CollectionRevision.RevisionNumber);
                _failedItems.Enqueue(new FailedItem(download, download.Name, e));
            }
        });

        return new DownloadCollectionResult(
            _failedItems.OrderBy(static item => item.Download.ArrayIndex).ToArray(),
            _manualOnlyItems.OrderBy(static item => item.Download.ArrayIndex).ToArray());
    }
}
