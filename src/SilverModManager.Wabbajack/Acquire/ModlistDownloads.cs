using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Settings;
using SilverModManager.Wabbajack.Library;

namespace SilverModManager.Wabbajack.Acquire;

/// <summary>What starting a modlist's downloads came to.</summary>
/// <param name="AlreadyRunning">The list's downloads were already under way, so nothing was started.</param>
/// <param name="Counts">How the list's archives stand, from the plan the run was started with (or is working on).</param>
public sealed record DownloadStart(ModlistInfo Modlist, bool AlreadyRunning, PlanCounts Counts);

/// <summary>Another modlist's downloads are under way, and the acquirer works on one list at a time.</summary>
public sealed class DownloadBusyException(string message) : UserFacingException(message)
{
    public override string Title => "Downloads already running";
}

/// <summary>The downloads go on after the command ends, which only the process that shows the window can allow.</summary>
public sealed class WindowRequiredException(string message) : UserFacingException(message)
{
    public override string Title => "Window not open";
}

/// <summary>
/// Starts a modlist's archive downloads without a page, for the command line and for the restart after a close, and
/// runs them in the app's acquirer, so the modlist page shows them like any other batch.
/// </summary>
public sealed class ModlistDownloads(
    ISettingsManager settings,
    IModlistPlanner planner,
    IArchiveAcquirer acquirer,
    IModlistCatalog catalog,
    ILogger<ModlistDownloads> logger)
{
    private readonly Lock _lock = new();
    private LibraryFileId? _starting;

    /// <summary>
    /// Plans the list against the library, starts the run and returns without waiting for it. The run belongs to the
    /// app, not to the caller: a command that disconnects does not stop it. <see cref="Cancel"/> does.
    /// <paramref name="target"/> is the loadout the list will install into, so the game files it names are matched
    /// against that loadout's game; null plans against the library alone.
    /// </summary>
    /// <exception cref="DownloadBusyException">Another list's downloads are under way.</exception>
    public async Task<DownloadStart> Start(ModlistInfo modlist, CancellationToken cancellationToken, LoadoutId? target = null)
    {
        if (Claim(modlist) is { } running) return running;

        try
        {
            var plan = (await planner.BuildPlan(modlist.Id, target, null, cancellationToken)).Plan;
            var counts = PlanCounts.Of(plan);
            var run = acquirer.Run(plan, null, CancellationToken.None);
            _ = Observe(run, modlist.Name, counts.Automatic);
            return new DownloadStart(modlist, false, counts);
        }
        finally
        {
            lock (_lock) _starting = null;
        }
    }

    /// <summary>Takes the right to start a run, or says why not: this list is already on, or another one is.</summary>
    private DownloadStart? Claim(ModlistInfo modlist)
    {
        lock (_lock)
        {
            var busy = _starting ?? (acquirer.Status is { IsRunning: true } status ? status.Modlist : null);
            if (busy is null)
            {
                _starting = modlist.Id;
                return null;
            }

            if (busy == modlist.Id) return new DownloadStart(modlist, true, PlanCounts.Of(acquirer.Plan));
            var other = catalog.List().FirstOrDefault(m => m.Id == busy)?.Name ?? "another modlist";
            throw new DownloadBusyException($"The downloads of {MarkdownText.Code(other)} are running. Cancel them first, or wait for them to finish.");
        }
    }

    /// <summary>Stops the downloads that are under way, whichever list they are for.</summary>
    public void Cancel() => acquirer.Cancel();

    /// <summary>
    /// Starts again the downloads the last session left unfinished, if it left any. Archives already in the library
    /// plan as present and partial downloads resume where the download job can, so this repeats only what is missing.
    /// Returns when the run ends; <paramref name="cancellationToken"/> is the app closing, which keeps the flag.
    /// </summary>
    public async Task Resume(CancellationToken cancellationToken)
    {
        if (PendingDownload.Read(settings) is not { } id) return;

        var modlist = catalog.List().FirstOrDefault(m => m.Id == id);
        if (modlist is null)
        {
            logger.LogWarning("The download that was under way before the restart is for a modlist that is no longer in the library; dropping it");
            PendingDownload.Set(settings, null);
            return;
        }

        // Planning a big list takes minutes; a start that arrives meanwhile must see this list as taken.
        try
        {
            if (Claim(modlist) is not null)
            {
                logger.LogInformation("Not resuming the download of '{List}': it was started again already", modlist.Name);
                return;
            }
        }
        catch (DownloadBusyException busy)
        {
            logger.LogInformation("Not resuming the download of '{List}': {Reason}", modlist.Name, busy.Message);
            return;
        }

        logger.LogInformation("Resuming the download of '{List}' after a restart", modlist.Name);
        try
        {
            Task run;
            int toFetch;
            try
            {
                var plan = (await planner.BuildPlan(id, null, null, cancellationToken)).Plan;
                toFetch = PlanCounts.Of(plan).Automatic;
                run = acquirer.Run(plan, null, cancellationToken);
            }
            finally
            {
                lock (_lock) _starting = null;
            }

            await run;
            // Observe words the end of a started run; the resume keeps its own failure branches (and the flag they clear), so it logs here.
            if (toFetch == 0) logger.LogInformation("The resumed download of '{List}' ended; nothing was downloaded because no archive was left to fetch automatically", modlist.Name);
            else logger.LogInformation("The resumed download of '{List}' ended after setting out to fetch {Count} archives", modlist.Name, toFetch);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The app is closing again; the flag stays for the start after this one.
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("The resumed download of '{List}' was cancelled", modlist.Name);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not resume the download of '{List}': {Reason}", modlist.Name, e.Message);
            PendingDownload.Set(settings, null);
        }
    }

    /// <summary>
    /// Logs how the run ended. A run does not throw for an archive that failed (the row keeps the reason), so the count
    /// is of the archives it set out to fetch, not of those that arrived.
    /// </summary>
    private async Task Observe(Task run, string name, int toFetch)
    {
        try
        {
            await run;
            if (toFetch == 0) logger.LogInformation("The download run of '{List}' ended; nothing was downloaded because no archive was left to fetch automatically", name);
            else logger.LogInformation("The download run of '{List}' ended after setting out to fetch {Count} archives", name, toFetch);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("The download of '{List}' was cancelled", name);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The download of '{List}' failed: {Reason}", name, e.Message);
        }
    }
}

/// <summary>Picks up the downloads the last session left unfinished, once the app is up.</summary>
public sealed class ModlistDownloadResumer(ModlistDownloads downloads, ILogger<ModlistDownloadResumer> logger) : IHostedService
{
    private readonly CancellationTokenSource _closing = new();
    private Task _resume = Task.CompletedTask;

    // The run can take hours and planning a big list takes minutes; neither may hold up the start of the app.
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _resume = Task.Run(async () =>
        {
            try
            {
                await downloads.Resume(_closing.Token);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Resuming the interrupted download failed");
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _closing.CancelAsync();
        await _resume.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
