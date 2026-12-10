using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Abstractions.Downloads;
using NexusMods.Paths;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Settings;
using SilverModManager.Wabbajack.Acquire.Hosts;
using SilverModManager.Wabbajack.Format;
using SilverModManager.Wabbajack.Models;
using SilverModManager.Wabbajack.Library;

namespace SilverModManager.Wabbajack.Acquire;

public sealed class ArchiveAcquirer(
    ILibraryService library,
    ILibraryArchiveLocator locator,
    IConnection connection,
    IArchiveDownloadJobs downloadJobs,
    TemporaryFileManager temporaryFileManager,
    IOSInterop osInterop,
    ExpectedNexusDownloads expectedDownloads,
    TimeProvider time,
    ISettingsManager settings,
    ILogger<ArchiveAcquirer> logger,
    IHostApplicationLifetime? lifetime = null) : IArchiveAcquirer, IDisposable
{
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private ArchivePlanRow[] _rows = [];
    private LibraryFileId? _modlist;
    private HeldArchiveCheck _check = HeldArchiveCheck.NothingNeeded;
    private IDisposable? _subscription;
    private ITimer? _timer;
    private bool _recheckDue;
    private bool _expecting;
    private int _pages;
    private ArchivePlanRow[]? _running;
    private RunState? _state;
    private CancellationTokenSource? _runCancellation;

    /// <summary>What <see cref="Status"/> reads from; each run has its own, so a run that was replaced cannot write into its successor's.</summary>
    private sealed class RunState(LibraryFileId? modlist, int total, long started)
    {
        public readonly LibraryFileId? Modlist = modlist;
        public readonly int Total = total;
        public readonly long Started = started;
        /// <summary>The list's name, which the Downloads page groups the run's archives under; null when the run is not for a list in the library.</summary>
        public string? GroupName;
        public int Finished;
        public long Bytes;
        public bool IsRunning = true;
        public long? Ended;
        public readonly List<DownloadFailure> Failures = [];
        /// <summary>How the plan stood when its rows were dropped, so a finished batch still says what waits on the user.</summary>
        public PlanCounts Dropped;
    }

    public event Action<ArchivePlan>? PlanChanged;

    public event Action? PlanForgotten;

    public event Action<AcquireStatus>? StatusChanged;

    public AcquireStatus? Status
    {
        get { lock (_lock) return _state is { } state ? Snapshot(state) : null; }
    }

    // Caller holds the lock.
    private AcquireStatus Snapshot(RunState state) => new(
        state.Modlist, state.IsRunning, state.Finished, state.Total, state.Bytes,
        time.GetElapsedTime(state.Started, state.Ended ?? time.GetTimestamp()),
        state.Failures.TakeLast(AcquireStatus.FailuresKept).ToArray(),
        _rows.Length > 0 && _modlist == state.Modlist ? PlanCounts.Of(new ArchivePlan(_rows)) : state.Dropped);

    /// <summary>
    /// Hands an event to each listener on its own, so one that throws (a page touching its UI from the wrong thread,
    /// say) cannot stop a run or keep the others from hearing it.
    /// </summary>
    private void Notify<T>(Action<T>? listeners, T value) => NotifyEach(listeners, listener => ((Action<T>)listener)(value));

    private void Notify(Action? listeners) => NotifyEach(listeners, listener => ((Action)listener)());

    private void NotifyEach(Delegate? listeners, Action<Delegate> call)
    {
        if (listeners is null) return;
        foreach (var listener in listeners.GetInvocationList())
        {
            try
            {
                call(listener);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "A listener of the archive downloads threw; the downloads go on");
            }
        }
    }

    /// <summary>Changes the run's numbers and tells listeners, unless a later run has taken over the status.</summary>
    private void Record(RunState state, Action<RunState> change)
    {
        AcquireStatus snapshot;
        lock (_lock)
        {
            change(state);
            if (!ReferenceEquals(_state, state)) return;
            snapshot = Snapshot(state);
        }
        Notify(StatusChanged, snapshot);
    }

    /// <summary>
    /// The app is closing: downloads cut short now are not finished, so the restart flag has to stay for the next
    /// start to find.
    /// </summary>
    private bool IsStopping => lifetime?.ApplicationStopping.IsCancellationRequested == true;

    public void Cancel()
    {
        CancellationTokenSource? current;
        lock (_lock) current = _runCancellation;
        try
        {
            current?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run ended in the same moment.
        }
    }

    public ArchivePlan Plan
    {
        get { lock (_lock) return new ArchivePlan(_rows.ToArray(), _modlist, _check); }
    }

    public void Show(ArchivePlan plan) => Adopt(plan, expecting: false);

    // Downloads of a plan this replaces still hold their own array, so they cannot write into this one.
    private ArchivePlanRow[] Adopt(ArchivePlan plan, bool expecting)
    {
        Release();
        var rows = plan.Rows.ToArray();
        RunState? abandoned = null;
        lock (_lock)
        {
            if (_running is not null && _state is { IsRunning: true } running)
            {
                running.IsRunning = false;
                running.Ended = time.GetTimestamp();
                abandoned = running;
            }
            _rows = rows;
            _modlist = plan.Modlist;
            _check = plan.Check ?? HeldArchiveCheck.NothingNeeded;
            _expecting = expecting;
            _running = expecting ? rows : null;
        }
        // A plan shown over a run drops the run's rows, so nothing is left to finish: a restart must not revive it.
        // A run that replaces a run sets its own flag right after this.
        if (abandoned is not null)
        {
            if (!expecting) PendingDownload.Set(settings, null);
            Record(abandoned, _ => { });
        }
        UpdateExpected();
        UpdateWatching();
        // Files that arrived between building the plan and now.
        Recheck();
        // Whoever follows the plan (the Downloads pickup) learns that it now has these rows.
        Notify(PlanChanged, Plan);
        return rows;
    }

    public async Task Run(ArchivePlan plan, IProgress<AcquireProgress>? progress, CancellationToken cancellationToken)
    {
        var rows = Adopt(plan, expecting: true);
        var automatic = Enumerable.Range(0, plan.Rows.Count).Where(i => plan.Rows[i].State == ArchiveState.Automatic).ToArray();
        await DownloadAll(rows, plan.Modlist, automatic, progress, cancellationToken);
    }

    public async Task Retry(IReadOnlyCollection<FileIdentity>? archives, LibraryFileId? modlist, IProgress<AcquireProgress>? progress, CancellationToken cancellationToken)
    {
        ArchivePlanRow[] rows;
        LibraryFileId? current;
        int[] failed;
        lock (_lock)
        {
            // A run in flight owns the status and the cancellation; a retry would take both from it.
            if (_running is not null || _state is { IsRunning: true }) return;
            // The singleton shows one list at a time; another list's failed rows are not the caller's to retry.
            if (modlist is not null && modlist != _modlist) return;
            rows = _rows;
            current = _modlist;
            failed = Enumerable.Range(0, rows.Length)
                .Where(i => rows[i].CanRetry && (archives is null || archives.Contains(rows[i].Archive.XxHash64)))
                .ToArray();
            if (failed.Length == 0) return;
            foreach (var i in failed) rows[i] = rows[i] with { State = ArchiveState.Automatic, Reason = null, DownloadFailed = false };
            _running = rows;
        }
        UpdateExpected();
        Notify(PlanChanged, Plan);
        await DownloadAll(rows, current, failed, progress, cancellationToken);
    }

    /// <summary>
    /// Downloads the <paramref name="indexes"/> rows of <paramref name="rows"/>, which <see cref="_rows"/> still is, as
    /// one run: the user's "downloads at once" limit, one status, and a cancellation that <see cref="Cancel"/> reaches.
    /// What a first run and a retry have in common is here, so a retried row is fetched and checked like any other.
    /// </summary>
    private async Task DownloadAll(ArchivePlanRow[] rows, LibraryFileId? modlist, int[] indexes, IProgress<AcquireProgress>? progress, CancellationToken cancellationToken)
    {
        // Cancel() reaches the run through this, whoever started it.
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = runCancellation.Token;

        var state = new RunState(modlist, indexes.Length, time.GetTimestamp()) { GroupName = ModlistName(modlist) };
        lock (_lock)
        {
            _state = state;
            _runCancellation = runCancellation;
        }
        if (modlist is { } listed) PendingDownload.Set(settings, listed);
        Record(state, _ => { });
        progress?.Report(new AcquireProgress(0, indexes.Length));

        try
        {
            // Read per run: the user's "downloads at once" choice applies from the next run on.
            using var gate = new SemaphoreSlim(Math.Max(1, settings.Get<DownloadSettings>().MaxParallelDownloads));
            await Task.WhenAll(indexes.Select(async index =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    await Download(rows, modlist, state, index, cancellationToken);
                }
                finally
                {
                    gate.Release();
                    var finished = 0;
                    Record(state, s => finished = ++s.Finished);
                    progress?.Report(new AcquireProgress(finished, indexes.Length));
                }
            }));
        }
        finally
        {
            bool current;
            lock (_lock)
            {
                current = ReferenceEquals(_running, rows);
                if (current) _running = null;
                if (ReferenceEquals(_runCancellation, runCancellation)) _runCancellation = null;
            }
            if (current && modlist is not null && !IsStopping) PendingDownload.Set(settings, null);
            Record(state, s =>
            {
                s.IsRunning = false;
                s.Ended ??= time.GetTimestamp();
            });
            if (IsCurrent(rows) && UpdateWatching()) Notify(PlanForgotten);
        }
    }

    private async Task Download(ArchivePlanRow[] rows, LibraryFileId? modlist, RunState state, int index, CancellationToken cancellationToken)
    {
        // Still queued when a later run replaced the plan: nobody wants this archive any more.
        if (!IsCurrent(rows)) return;
        var row = RowAt(rows, index);
        IJobTask<IDownloadJob, AbsolutePath>? job = null;
        try
        {
            await using var destination = temporaryFileManager.CreateFile();
            job = await downloadJobs.Create(row, destination.Path, cancellationToken, state.GroupName);
            // The job runs on the job monitor, not on this token, so stopping the run has to stop the transfer itself.
            await using var stopTransfer = cancellationToken.Register(() => job.Job.AsContext().Cancel());
            var file = await library.AddDownload(job, new ModlistAcquisition(modlist, logger));

            if (file.XxHash64Identity() is { } downloaded && downloaded.Equals(row.Archive.XxHash64))
            {
                Update(rows, index, r => r with { State = ArchiveState.Have, Reason = null, Library = file, DownloadFailed = false });
                Record(state, s => s.Bytes += row.Archive.Size);
                // The download was started for this list, so it was fetched for it even if the plan has since been replaced.
                // A row that held an incomplete copy was completed in place; that copy is the user's own, not the list's.
                if (modlist is not null && !row.HoldsIncompleteCopy) await FetchedArchives.Mark(connection, row.Archive.XxHash64, file);
            }
            else
            {
                var page = OriginalUrl(row);
                logger.LogWarning("Downloaded '{Name}' does not match the list: expected {Expected}, got {Actual}, page {Page}; it is left for the user to fetch",
                    row.Archive.Name, row.Archive.XxHash64, file.XxHash64Identity(), page is null ? "(unknown)" : HostTransfer.Plain(page));
                Update(rows, index, r => r with { State = ArchiveState.Manual, Reason = FailureReason(r, "hash mismatch"), Page = OriginalUrl(r), DownloadFailed = true });
                Record(state, s => s.Failures.Add(new DownloadFailure(row.Archive.Name, "hash mismatch")));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (job?.Job.Status == JobStatus.Cancelled)
        {
            // Cancelled from the Downloads page rather than by this run. The user did that on purpose, so it is not a failure to report.
            Update(rows, index, r => r with { State = ArchiveState.Manual, Reason = FailureReason(r, "cancelled"), Page = OriginalUrl(r), DownloadFailed = true });
        }
        catch (Exception e)
        {
            // A host job has already said which host and page; this line would repeat it with a stack trace.
            if (ReportedFailure.IsMarked(e)) logger.LogTrace(e, "Downloading '{Name}' failed; it is left for the user to fetch", row.Archive.Name);
            else logger.LogWarning(e, "Downloading '{Name}' failed; it is left for the user to fetch", row.Archive.Name);
            Update(rows, index, r => r with { State = ArchiveState.Manual, Reason = FailureReason(r, e.Message), Page = OriginalUrl(r), DownloadFailed = true });
            Record(state, s => s.Failures.Add(new DownloadFailure(row.Archive.Name, e.Message)));
        }
    }

    private string? ModlistName(LibraryFileId? modlist)
        => modlist is { } id && WabbajackModlistLibraryFile.Load(connection.Db, id) is { } file && file.IsValid() ? file.Name : null;

    public int OpenNext(int count) => OpenPages(count, static row => row.State == ArchiveState.Browser && row.Page is not null, reopen: false);

    public int OpenWaiting(int count)
    {
        // A row that arrived since the plan was last matched must not get its page opened.
        Recheck();
        return OpenPages(count, static row => row.OffersPage, reopen: true);
    }

    /// <summary>
    /// Opens the pages of up to <paramref name="count"/> unopened rows that <paramref name="opens"/> accepts. With
    /// <paramref name="reopen"/>, a call that finds every such row opened already clears their flags first: the rows
    /// still here still wait, so a download that failed after its page was opened gets another chance.
    /// </summary>
    private int OpenPages(int count, Func<ArchivePlanRow, bool> opens, bool reopen)
    {
        List<Uri> pages = [];
        lock (_lock)
        {
            TakeUnopened(count, opens, pages);
            if (pages.Count == 0 && reopen)
            {
                for (var i = 0; i < _rows.Length; i++)
                    if (opens(_rows[i]) && _rows[i].Opened) _rows[i] = _rows[i] with { Opened = false };
                TakeUnopened(count, opens, pages);
            }
        }

        foreach (var page in pages) osInterop.OpenUri(page);
        if (pages.Count > 0) Notify(PlanChanged, Plan);
        return pages.Count;
    }

    private void TakeUnopened(int count, Func<ArchivePlanRow, bool> opens, List<Uri> pages)
    {
        for (var i = 0; i < _rows.Length && pages.Count < count; i++)
        {
            var row = _rows[i];
            if (!opens(row) || row.Opened || !row.HasWebPage || row.Page is not { } page) continue;
            _rows[i] = row with { Opened = true };
            pages.Add(page);
        }
    }

    public IDisposable Attach()
    {
        lock (_lock) _pages++;
        UpdateWatching();
        // What arrived while no page was watching.
        Recheck();
        return new PageHandle(this);
    }

    private void Detach()
    {
        lock (_lock) _pages--;
        if (UpdateWatching()) Notify(PlanForgotten);
    }

    private sealed class PageHandle(ArchiveAcquirer owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Detach();
        }
    }

    public void Recheck()
    {
        var db = connection.Db;
        var changed = false;
        List<(FileIdentity Archive, LibraryFile.ReadOnly File)>? fetched = null;
        lock (_lock)
        {
            for (var i = 0; i < _rows.Length; i++)
            {
                var row = _rows[i];
                if (row.State is not (ArchiveState.Browser or ArchiveState.SignIn or ArchiveState.Manual or ArchiveState.Unsupported)) continue;
                // A copy without the bytes the list copies out of it is not held: the row keeps waiting for a fresh copy.
                if (!_check.TryFindHeld(db, locator, row.Archive.XxHash64, out var held)) continue;
                // A Browser row is one the library lacked when the plan was built and the run sent the user to fetch,
                // so its arrival is the download the run asked for. Manual, SignIn and Unsupported rows are the user's own adds.
                if (row.State == ArchiveState.Browser && !row.HoldsIncompleteCopy && _expecting && _modlist is not null
                    && locator.FindTopLevelByXxHash64(db, row.Archive.XxHash64) is { } topLevel)
                    (fetched ??= []).Add((row.Archive.XxHash64, topLevel));
                _rows[i] = row with { State = ArchiveState.Have, Reason = null, Library = held, DownloadFailed = false };
                changed = true;
            }
        }

        if (fetched is not null) _ = MarkFetched(fetched);

        if (!changed) return;
        UpdateExpected();
        UpdateWatching();
        Notify(PlanChanged, Plan);
    }

    private async Task MarkFetched(List<(FileIdentity Archive, LibraryFile.ReadOnly File)> fetched)
    {
        try
        {
            foreach (var (archive, file) in fetched) await FetchedArchives.Mark(connection, archive, file);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not record which archives were fetched for a modlist");
        }
    }

    public void Release()
    {
        StopWatching();
        expectedDownloads.Clear(this);
    }

    /// <summary>
    /// The library is only worth watching for a page that shows the plan or a run that is downloading it. With
    /// neither, the subscription goes and so do the rows: scanning every row on every database revision of the
    /// whole app for a plan nobody looks at is what this exists to avoid. What the user fetched in the meantime is
    /// matched when a page comes back, which shows its plan again and looks the rows up afresh. The Nexus Mods
    /// files the plan expects are kept apart from the rows, so the nxm handler still accepts them.
    /// </summary>
    /// <returns>Whether it dropped rows, so the plan now reads as empty.</returns>
    private bool UpdateWatching()
    {
        lock (_lock)
        {
            if (_pages > 0 || _running is not null)
            {
                if (_subscription is null)
                {
                    _timer = time.CreateTimer(_ => RecheckDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _subscription = connection.Revisions.Subscribe(_ => ScheduleRecheck());
                }
                return false;
            }

            StopWatching();
            var dropped = _rows.Length > 0;
            if (dropped && _state is { } state && state.Modlist == _modlist) state.Dropped = PlanCounts.Of(new ArchivePlan(_rows));
            _rows = [];
            return dropped;
        }
    }

    private void StopWatching()
    {
        lock (_lock)
        {
            _subscription?.Dispose();
            _subscription = null;
            _timer?.Dispose();
            _timer = null;
            _recheckDue = false;
        }
    }

    /// <summary>Many revisions in a row cost one scan, after <see cref="RecheckInterval"/>.</summary>
    private void ScheduleRecheck()
    {
        lock (_lock)
        {
            if (_timer is null || _recheckDue) return;
            _recheckDue = true;
            _timer.Change(RecheckInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void RecheckDue()
    {
        lock (_lock)
        {
            if (!_recheckDue) return;
            _recheckDue = false;
        }
        Recheck();
    }

    public void Dispose() => Release();

    private bool IsCurrent(ArchivePlanRow[] rows)
    {
        lock (_lock) return ReferenceEquals(rows, _rows);
    }

    private ArchivePlanRow RowAt(ArchivePlanRow[] rows, int index)
    {
        lock (_lock) return rows[index];
    }

    /// <summary>Changes a row of <paramref name="rows"/>, unless a later run has replaced that plan.</summary>
    private void Update(ArchivePlanRow[] rows, int index, Func<ArchivePlanRow, ArchivePlanRow> change)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(rows, _rows)) return;
            rows[index] = change(rows[index]);
        }
        UpdateExpected();
        Notify(PlanChanged, Plan);
    }

    /// <summary>Only Browser rows are expected: the user is sent to Nexus Mods for exactly those.</summary>
    private void UpdateExpected()
    {
        ArchivePlanRow[] rows;
        LibraryFileId? modlist;
        lock (_lock)
        {
            rows = _expecting ? _rows.ToArray() : [];
            modlist = _modlist;
        }

        // The nxm handler records a file the plan expects for the list's game, not for the first game of its domain.
        var destination = new ModlistAcquisition(modlist, logger).Destination(connection.Db);
        GameId? game = destination.IsUnknown ? null : destination.Games.Single();
        expectedDownloads.Set(this, rows
            .Where(r => r.State == ArchiveState.Browser)
            .SelectMany(r => ExpectedFile(r.Archive.State)), game);
    }

    private static IEnumerable<(GameDomain, ModId, FileId)> ExpectedFile(DownloadState state)
    {
        if (state is NexusState nexus && WabbajackGames.NexusDomainFor(nexus.GameName) is { } domain)
            yield return (domain, ModId.From((uint)nexus.ModId), FileId.From((uint)nexus.FileId));
    }

    /// <summary>
    /// What the row shows once its download failed. A row the list gave through the Manual downloader keeps the list's
    /// prompt beside the reason, so the user is told what the list asked for as well as what went wrong.
    /// </summary>
    private static string FailureReason(ArchivePlanRow row, string reason)
        => row.Archive.State is ManualState { Prompt: { Length: > 0 } prompt } ? $"{reason}. The list says: {prompt}" : reason;

    /// <summary>Where the user can get the archive themselves when the app could not.</summary>
    private static Uri? OriginalUrl(ArchivePlanRow row) => row.Page ?? row.Archive.State switch
    {
        ManualState manual => manual.Url,
        HttpState http => http.Url,
        WabbajackCdnState cdn => cdn.Url,
        MegaState mega => mega.Url,
        GoogleDriveState drive => GoogleDriveDownloadJob.PageFor(drive.Id),
        MediaFireState mediaFire => mediaFire.Url,
        ModDbState modDb => modDb.Url,
        _ => null,
    };
}
