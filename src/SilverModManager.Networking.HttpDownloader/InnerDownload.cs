using NexusMods.Paths;
using System.ComponentModel;
using System.Reactive.Disposables;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Networking.HttpDownloader;

/// <summary>
/// Runs the <see cref="HttpDownloadJob"/> inside a job that downloads, checks and adds a file to the library. The
/// transfer is a job of its own and stays untracked, so the Downloads page lists only the outer job; this passes the
/// outer job's cancel down to it and its progress and byte count up, which is what the page reads from the outer job.
/// </summary>
public static class InnerDownload
{
    /// <summary>
    /// Starts <paramref name="download"/> and waits for it. Cancelling <paramref name="outer"/> cancels it. Its progress,
    /// rate and byte count are copied onto <paramref name="outer"/> and <paramref name="state"/> until it ends.
    /// <paramref name="started"/> is given the transfer's task as soon as it exists.
    /// </summary>
    public static async Task<AbsolutePath> Run(
        IJobContext outer, HttpDownloadJob download, ReportedDownloadState state, Action<IJobTask<HttpDownloadJob, AbsolutePath>>? started = null)
    {
        var monitor = outer.Monitor;

        // A job that runs several transfers in turn (one per CDN link) reuses the state, so the last transfer's size
        // must not show while the next one has not reported its own.
        state.ContentLength = default;
        state.TotalBytesDownloaded = Size.Zero;
        var transfer = monitor.Begin<HttpDownloadJob, AbsolutePath>(download);
        started?.Invoke(transfer);
        using var mirror = new CompositeDisposable();

        // Rate updates are not replayed, so one the transfer sent before this subscribed is simply missed.
        transfer.Job.ObservableRateOfProgress
            .Subscribe(rate => { if (rate.HasValue) outer.SetRateOfProgress(rate.Value); })
            .DisposeWith(mirror);

        // The byte count is read straight from the transfer rather than through WhenAnyValue: that reads the current
        // value and then starts listening, and the transfer sets the length in that gap as it starts. The handler is
        // attached first and the values read after, so no change slips between the two, and a transfer already
        // part-way when this starts still shows how far it is. Each call reads the values itself under the lock, so
        // two threads reporting at once leave the newest values behind.
        if (transfer.Job.GetJobStateData<IHttpDownloadState>() is { } inner)
        {
            var gate = new object();
            void Copy()
            {
                lock (gate)
                {
                    var total = inner.ContentLength.HasValue ? (long)inner.ContentLength.Value.Value : (long?)null;
                    var done = (long)inner.TotalBytesDownloaded.Value;
                    state.Report(done, total);
                    if (total is > 0) outer.SetPercent((double)Math.Min(done, total.Value), (double)total.Value);
                }
            }

            PropertyChangedEventHandler changed = (_, _) => Copy();
            inner.PropertyChanged += changed;
            Disposable.Create(() => inner.PropertyChanged -= changed).DisposeWith(mirror);
            Copy();
        }

        // The transfer is a job of its own, so cancelling the outer job doesn't reach it unless passed on.
        await using (outer.CancellationToken.Register(() => monitor.Cancel(transfer)))
        {
            try
            {
                return await transfer;
            }
            finally
            {
                // The outer job goes on to hash and add the file; the last transfer rate would otherwise stay on the row.
                outer.SetRateOfProgress(0);
            }
        }
    }
}
