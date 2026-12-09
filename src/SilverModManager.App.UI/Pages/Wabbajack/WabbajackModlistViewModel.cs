using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Avalonia.Media.Imaging;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Extensions;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.App.UI.Extensions;
using SilverModManager.App.UI.Helpers;
using SilverModManager.App.UI.Pages.Diagnostics;
using SilverModManager.App.UI.Pages.LibraryPage.Collections;
using SilverModManager.App.UI.Windows;
using SilverModManager.App.UI.WorkspaceSystem;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.Forums;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.Loadouts.Install;
using SilverModManager.UI.Sdk;
using SilverModManager.UI.Sdk.Icons;
using SilverModManager.Wabbajack.Acquire;
using SilverModManager.Wabbajack.Format;
using SilverModManager.Wabbajack.Install;
using SilverModManager.Wabbajack.Models;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using Loadout = SilverModManager.Sdk.Loadouts.Loadout;

namespace SilverModManager.App.UI.Pages.Wabbajack;

[UsedImplicitly]
public partial class WabbajackModlistViewModel : APageViewModel<IWabbajackModlistViewModel>, IWabbajackModlistViewModel
{
    private readonly IConnection _connection;
    private readonly IWabbajackModlistService _service;
    private readonly IArchiveAcquirer _acquirer;
    private readonly IServiceProvider _provider;
    private readonly ILogger<WabbajackModlistViewModel>? _logger;

    private static readonly TimeSpan RevisionThrottle = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PlanThrottle = TimeSpan.FromMilliseconds(250);
    private readonly object _rowsLock = new();

    // The lists the page shows are edited in place when a row changes, so the lines of the other rows stay as they are.
    // Both are touched on the UI thread only, like the plan that feeds them.
    private ObservableCollection<WabbajackArchiveRow> _needsYou = [];
    private ObservableCollection<WabbajackArchiveRow>? _filtered;
    private readonly Subject<Unit> _revealNeedsYou = new();

    private WabbajackModlistDetails? _details;
    private ArchivePlan _plan = new([]);
    private CancellationTokenSource? _acquireCancellation;
    private WabbajackModlistLoadoutGroupId? _groupId;

    // The rows this page built from the store and so disposes; the running install's own rows belong to the job.
    private ModInstallRows? _storeRows;

    // The rows of a list that is not installing yet, and the folder-to-archive map that sets their state from the archive
    // table. Both belong to the picked loadout and are null while the pick has no map.
    private ModInstallRows? _planRows;
    private IReadOnlyDictionary<string, FileIdentity>? _mainArchiveByFolder;
    private bool _loadStarted;

    // The phase the log last named, so it says each once rather than at every count.
    private PlanPhase? _loggedPhase;

    // False from the moment a pick starts planning until its plan arrives, and after a plan that failed.
    // Only a pick that planned successfully sets it; the acquirer re-announcing a plan must not.
    private bool _planReady;
    private readonly HashSet<ForumSite> _accountsChangedWhileBusy = [];

    // Download plans the list again before it starts, and the button is off for that time.
    private bool _isPreparingDownloads;

    // True while a run this page started is under way. A run from anywhere else (the command line, the restart after
    // a close) is the acquirer's to finish, and showing a plan over it would abandon it.
    private bool _ownsRun;

    // The install run the page shows, whether it started it or found it already going; null when none is.
    private IWabbajackInstallRun? _followed;
    private Task _followedCompletion = Task.CompletedTask;
    private IDisposable _followedProgress = Disposable.Empty;
    private int _followHolds;
    private bool _hasUnfinishedInstall;

    [Reactive] public partial LibraryFileId FileId { get; set; }

    private LoadoutId? _pinnedLoadout;

    public LoadoutId? PinnedLoadout
    {
        get => _pinnedLoadout;
        set
        {
            this.RaiseAndSetIfChanged(ref _pinnedLoadout, value);
            this.RaisePropertyChanged(nameof(IsLoadoutPinned));
        }
    }

    public bool IsLoadoutPinned => _pinnedLoadout is not null;

    [Reactive] public partial string Name { get; private set; } = "";

    /// <summary>One row per mod folder: the running install's while one is followed, otherwise read from the store.</summary>
    [Reactive] public partial IModInstallRows Mods { get; private set; } = ModInstallRows.Empty;
    [Reactive] public partial string Author { get; private set; } = "";
    [Reactive] public partial string Version { get; private set; } = "";
    [Reactive] public partial string GameName { get; private set; } = "";
    [Reactive] public partial string ArchiveCountText { get; private set; } = "";
    [Reactive] public partial string ArchiveSizeText { get; private set; } = "";
    [Reactive] public partial string Description { get; private set; } = "";
    [Reactive] public partial Uri? ReadmeUri { get; private set; }
    [Reactive] public partial WabbajackStatus Status { get; private set; }
    [Reactive] public partial WabbajackStatus RunningStatus { get; private set; }
    [Reactive] public partial AcquireProgress? Downloads { get; private set; }
    [Reactive] public partial Bitmap? Banner { get; private set; }

    [Reactive] public partial IReadOnlyList<WabbajackLoadoutChoice> LoadoutChoices { get; private set; } = [WabbajackLoadoutChoice.CreateNew];
    [Reactive] public partial WabbajackLoadoutChoice? SelectedLoadout { get; private set; }

    [Reactive] public partial IReadOnlyList<WabbajackArchiveRow> Archives { get; private set; } = [];
    [Reactive] public partial IReadOnlyList<WabbajackArchiveRow> NeedsYou { get; private set; } = [];
    [Reactive] public partial string NeedsYouHeading { get; private set; } = "";
    [Reactive] public partial bool HasNeedsYou { get; private set; }
    [Reactive] public partial WabbajackArchiveFilter ArchiveFilter { get; set; }
    [Reactive] public partial IReadOnlyList<WabbajackArchiveRow> VisibleArchives { get; private set; } = [];
    [Reactive] public partial bool CanShowMissing { get; private set; }
    public ReactiveCommand<Unit, Unit> CopyNeedsYouCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowMissingCommand { get; }
    public IObservable<Unit> NeedsYouRevealRequested => _revealNeedsYou;
    [Reactive] public partial string AcquireText { get; private set; } = "";
    [Reactive] public partial string InboxText { get; private set; } = "";
    [Reactive] public partial string ExtractedSizeText { get; private set; } = "";
    [Reactive] public partial string FreeSpaceText { get; private set; } = "";
    [Reactive] public partial bool IsFreeSpaceWarning { get; private set; }
    [Reactive] public partial IReadOnlyList<WabbajackGameFileChoice> GameFilesReplaced { get; private set; } = [];

    [Reactive] public partial bool SkipMissingArchives { get; set; }
    [Reactive] public partial bool PickUpFromDownloads { get; set; }
    [Reactive] public partial bool HasWaitingArchives { get; private set; }
    [Reactive] public partial string PickUpTooltip { get; private set; } = "";
    [Reactive] public partial bool CanInstall { get; private set; }
    [Reactive] public partial bool CanDownload { get; private set; }
    [Reactive] public partial bool HasFailedDownloads { get; private set; }

    /// <summary>Try again starts downloads, so it waits for what Download waits for, except that it needs no archive left to start.</summary>
    [Reactive] public partial bool CanRetryDownloads { get; private set; }
    [Reactive] public partial string InstallBlockedReason { get; private set; } = "";
    [Reactive] public partial string DownloadBlockedReason { get; private set; } = "";

    /// <summary>Says the game differs from the one the list was made for; empty when it does not or while archives are still to get.</summary>
    [Reactive] public partial WabbajackNote GameFilesNote { get; private set; } = new("", false);
    [Reactive] public partial string OpenNextFiveBlockedReason { get; private set; } = "";
    [Reactive] public partial bool IsPlanning { get; private set; }
    [Reactive] public partial string CheckText { get; private set; } = "";
    [Reactive] public partial double CheckFraction { get; private set; }
    [Reactive] public partial bool IsCheckIndeterminate { get; private set; }
    [Reactive] public partial bool IsDownloading { get; private set; }
    [Reactive] public partial bool HasStartedDownloads { get; private set; }
    [Reactive] public partial bool IsInstalling { get; private set; }
    private WabbajackInstallStatus _installStatus;

    /// <summary>
    /// What the running install shows, as one value: the page's status line and the collection header both read it,
    /// so neither can draw a bar for one snapshot under the text of another.
    /// </summary>
    public WabbajackInstallStatus InstallStatus
    {
        get => _installStatus;
        private set
        {
            this.RaiseAndSetIfChanged(ref _installStatus, value);
            this.RaisePropertyChanged(nameof(ProgressText));
            this.RaisePropertyChanged(nameof(ProgressFraction));
        }
    }

    public string ProgressText => InstallStatus.Text ?? "";
    public double ProgressFraction => InstallStatus.Fraction;
    [Reactive] public partial string ErrorText { get; private set; } = "";
    [Reactive] public partial bool CanResume { get; private set; }
    [Reactive] public partial bool IsInstalled { get; private set; }
    [Reactive] public partial string? SupersededBy { get; private set; }
    [Reactive] public partial string? OtherVersion { get; private set; }
    [Reactive] public partial IReadOnlyList<WabbajackSkippedRow> SkippedFiles { get; private set; } = [];

    public ReactiveCommand<WabbajackLoadoutChoice, Unit> SelectLoadoutCommand { get; }
    public ReactiveCommand<Unit, Unit> InstallCommand { get; }
    public ReactiveCommand<Unit, Unit> DownloadCommand { get; }
    public ReactiveCommand<WabbajackArchiveRow, Unit> RetryArchiveCommand { get; }
    public ReactiveCommand<Unit, Unit> RetryFailedCommand { get; }
    public ReactiveCommand<WabbajackArchiveRow, Unit> OpenPageCommand { get; }
    public ReactiveCommand<WabbajackArchiveRow, Unit> SignInToSourceCommand { get; }
    public ReactiveCommand<WabbajackArchiveRow, Unit> InstallArchiveCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenNextFiveCommand { get; }
    public ReactiveCommand<Unit, Unit> ChooseDownloadsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> UseDefaultDownloadsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> CheckInboxCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenInboxFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenHealthCheckCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenReadmeCommand { get; }

    public WabbajackModlistViewModel(
        IWindowManager windowManager,
        IConnection connection,
        IWabbajackModlistService service,
        IArchiveAcquirer acquirer,
        IServiceProvider provider) : base(windowManager)
    {
        _connection = connection;
        _service = service;
        _acquirer = acquirer;
        _provider = provider;
        _logger = provider.GetService<ILogger<WabbajackModlistViewModel>>();

        TabIcon = IconValues.Download;
        TabTitle = "Modlist";

        // Any of these can change whether Install is allowed.
        this.WhenAnyValue(vm => vm.SkipMissingArchives, vm => vm.IsPlanning, vm => vm.IsDownloading, vm => vm.HasStartedDownloads, vm => vm.SupersededBy, vm => vm.OtherVersion)
            .Subscribe(_ => Recompute());

        // Eleven inputs decide the one status line; a single subscription keeps them from being refreshed by hand at every setter.
        this.WhenAnyValue(
                vm => vm.ErrorText, vm => vm.InstallStatus, vm => vm.CheckText, vm => vm.CheckFraction,
                vm => vm.IsCheckIndeterminate, vm => vm.IsDownloading, vm => vm.Downloads, vm => vm.InstallBlockedReason, vm => vm.GameFilesNote, vm => vm.DownloadBlockedReason, vm => vm.AcquireText,
                (error, install, check, checkFraction, indeterminate, isDownloading, downloads, installReason, gameFilesNote, downloadReason, plan) =>
                    WabbajackModlistText.Status(error, install.Text ?? "", check, checkFraction, indeterminate, isDownloading, downloads, installReason, gameFilesNote, downloadReason, plan))
            .Subscribe(status => Status = status);

        // The check, the downloads and the install all report through the header, one step at a time.
        this.WhenAnyValue(
                vm => vm.InstallStatus, vm => vm.CheckText, vm => vm.CheckFraction, vm => vm.IsCheckIndeterminate, vm => vm.IsDownloading, vm => vm.Downloads,
                WabbajackModlistText.Running)
            .Subscribe(status => RunningStatus = status);

        OpenReadmeCommand = ReactiveCommand.Create(
            () => { if (ReadmeUri is { } readme) _provider.GetRequiredService<IOSInterop>().OpenUri(readme); },
            this.WhenAnyValue(vm => vm.ReadmeUri).Select(uri => uri is not null));
        SelectLoadoutCommand = ReactiveCommand.CreateFromTask<WabbajackLoadoutChoice>(async choice => await Guarded(token => SelectLoadoutAsync(choice, token)));
        InstallCommand = ReactiveCommand.CreateFromTask(InstallAsync, this.WhenAnyValue(vm => vm.CanInstall));
        OpenPageCommand = ReactiveCommand.Create<WabbajackArchiveRow>(row =>
        {
            if (row.Plan.Page is { } page) _provider.GetRequiredService<IOSInterop>().OpenUri(page);
        });
        SignInToSourceCommand = ReactiveCommand.CreateFromTask<WabbajackArchiveRow>(async (row, token) =>
        {
            if (row.Site is not { } site) return;
            // The flow tells the user how it ended, so nothing is thrown back into the command.
            await _provider.GetRequiredService<IForumSignInFlow>().Run(site, token);
        });
        InstallArchiveCommand = ReactiveCommand.CreateFromTask<WabbajackArchiveRow>(async row =>
        {
            if (row.Plan.State != ArchiveState.Have || row.Plan.Library is not { } library || SelectedLoadout?.Id is not { } loadout) return;
            await Guarded(token => _service.InstallArchive(LibraryFileId.From(library.Id), loadout, token));
        });
        // Not while a pick is still planning: its plan would replace the one Download starts on.
        DownloadCommand = ReactiveCommand.CreateFromTask(
            async () => await Guarded(DownloadAsync),
            this.WhenAnyValue(vm => vm.CanDownload).CombineLatest(SelectLoadoutCommand.IsExecuting, (can, picking) => can && !picking));
        RetryArchiveCommand = ReactiveCommand.CreateFromTask<WabbajackArchiveRow>(
            async row => { if (row.CanRetry) await Guarded(_ => RetryAsync([row.Plan.Archive.XxHash64])); },
            this.WhenAnyValue(vm => vm.CanRetryDownloads));
        RetryFailedCommand = ReactiveCommand.CreateFromTask(
            async () => await Guarded(_ => RetryAsync(null)),
            this.WhenAnyValue(vm => vm.HasFailedDownloads, vm => vm.CanRetryDownloads, (failed, can) => failed && can));
        // The nxm handler only expects the files once Download has run, so opening their pages before that would be refused.
        CopyNeedsYouCommand = ReactiveCommand.CreateFromTask(
            async () => await Guarded(_ => _provider.GetRequiredService<IAvaloniaInterop>().SetClipboardTextAsync(WabbajackNeedsYou.CopyText(_needsYou))),
            this.WhenAnyValue(vm => vm.HasNeedsYou));
        ShowMissingCommand = ReactiveCommand.Create(() =>
        {
            if (HasNeedsYou) _revealNeedsYou.OnNext(Unit.Default);
            else ArchiveFilter = WabbajackArchiveFilter.Missing;
        }, this.WhenAnyValue(vm => vm.CanShowMissing));
        this.WhenAnyValue(vm => vm.ArchiveFilter).Skip(1).Subscribe(_ => ShowFiltered(rebuild: true));
        OpenNextFiveCommand = ReactiveCommand.Create(() => { _acquirer.OpenNext(IArchiveAcquirer.OpenBatchSize); }, this.WhenAnyValue(vm => vm.HasStartedDownloads));
        CheckInboxCommand = ReactiveCommand.CreateFromTask(async () => await Guarded(async token => ShowUnmatched(await _service.CheckInbox(token))));
        OpenInboxFolderCommand = ReactiveCommand.Create(() => _service.OpenInboxFolder());
        ChooseDownloadsFolderCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            await Guarded(token => _service.ChooseDownloadsFolder(token));
            ShowPickUpTooltip();
        });
        UseDefaultDownloadsFolderCommand = ReactiveCommand.Create(() =>
        {
            _service.UseDefaultDownloadsFolder();
            ShowPickUpTooltip();
        });

        PickUpFromDownloads = _service.PickUpFromDownloads;
        ShowPickUpTooltip();
        this.WhenAnyValue(vm => vm.PickUpFromDownloads)
            .Skip(1)
            .Subscribe(on =>
            {
                _service.PickUpFromDownloads = on;
                lock (_rowsLock)
                {
                    foreach (var row in Archives) row.PickUpHint = on;
                }
                ShowPickUpTooltip();
            });
        OpenHealthCheckCommand = ReactiveCommand.Create(OpenHealthCheck);

        // Deactivation is not the end of the page: switching to another tab deactivates it, and the user may be
        // going to watch the downloads. So the archives keep coming, and the Nexus Mods files the page opened stay
        // expected, until the next run replaces this plan: another loadout here, or another modlist's page.
        this.WhenActivated(d =>
        {
            // The acquirer matches the rows to the library only while a page like this one is active.
            _acquirer.Attach().DisposeWith(d);
            // It forgets a plan nobody shows, so a page that comes back to an empty one gives its plan back. Another
            // list's plan is left alone: its page or its downloads still need it.
            if (_planReady && _plan.Rows.Count > 0 && _acquirer.Plan.Rows.Count == 0) _acquirer.Show(_plan);

            // Every archive that finishes announces the whole plan, and a big list has hundreds finishing a second apart
            // at most. The first announcement shows at once; a burst after it is shown as the plan as it stands then.
            Observable.FromEvent<Action<ArchivePlan>, ArchivePlan>(h => h, h => _acquirer.PlanChanged += h, h => _acquirer.PlanChanged -= h)
                .Where(IsThisList)
                .ThrottleAfterFirst(PlanThrottle, TaskPoolScheduler.Default)
                .Select(announced => _acquirer.Plan.Rows.Count > 0 && IsThisList(_acquirer.Plan) ? _acquirer.Plan : announced)
                // The throttle's trailing plan arrives on a pool thread; the rows and commands it updates are bound.
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(ApplyPlan)
                .DisposeWith(d);
            // Rows of a forum wait for a sign-in or were fetched with one; either way the account decides how they
            // are classified, so a sign-in or sign-out checks the list again.
            if (_provider.GetService<IForumAccounts>() is { } accounts)
            {
                accounts.ChangedSites()
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(site => _ = RecheckAfterAccountChange(site))
                    .DisposeWith(d);
                // A change that came while the page was busy is checked once it stops.
                this.WhenAnyValue(vm => vm.IsPlanning, vm => vm.IsDownloading, vm => vm.IsInstalling, (planning, downloading, installing) => planning || downloading || installing)
                    .DistinctUntilChanged()
                    .Where(busy => !busy)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => RecheckPendingAccountChanges())
                    .DisposeWith(d);
            }

            // Rows that changed while the page was away.
            if (_loadStarted && IsThisList(_acquirer.Plan)) ApplyPlan(_acquirer.Plan);

            // A batch started elsewhere shows here as it runs and ends. Its status comes from whichever thread runs
            // the batch (a CLI verb's, a restart's), so it crosses to the UI thread before touching the page.
            Observable.FromEvent<Action<AcquireStatus>, AcquireStatus>(h => h, h => _acquirer.StatusChanged += h, h => _acquirer.StatusChanged -= h)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(ShowRunStatus)
                .DisposeWith(d);
            if (_loadStarted && _acquirer.Status is { } current) ShowRunStatus(current);

            // The group, its enabled state and its skip rows change underneath the page while an install runs.
            _connection.Revisions
                .ThrottleAfterFirst(RevisionThrottle, TaskPoolScheduler.Default)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ => RefreshInstalledState())
                .DisposeWith(d);

            // An install started before this page existed (the user navigated away and back) is still going.
            FollowRunningInstall().DisposeWith(d);

            if (!_loadStarted) _ = LoadAsync(CancellationToken.None);
        });
    }

    private Task RecheckAfterAccountChange(ForumSite site)
    {
        // Not while a check, a download or an install is under way: each owns the plan until it ends. Run skips the
        // rows that wait for a sign-in, so one can be signed in mid-download; the change is kept for when it ends.
        if (IsBusyWithPlan)
        {
            _accountsChangedWhileBusy.Add(site);
            return Task.CompletedTask;
        }

        return RecheckForSites([site]);
    }

    private void RecheckPendingAccountChanges()
    {
        if (_accountsChangedWhileBusy.Count == 0 || IsBusyWithPlan) return;
        var sites = _accountsChangedWhileBusy.ToArray();
        _accountsChangedWhileBusy.Clear();
        _ = RecheckForSites(sites);
    }

    // Download's own plan counts: it is not IsPlanning, but a second check started under it would cancel the run
    // the person just pressed.
    private bool IsBusyWithPlan => !_planReady || IsPlanning || _isPreparingDownloads || IsDownloading || IsInstalling;

    // One check covers every site, so several sites that changed together start it once.
    private async Task RecheckForSites(IReadOnlyCollection<ForumSite> sites)
    {
        if (SelectedLoadout is not { } choice) return;
        if (!_plan.Rows.Any(row => row.Archive.State is LoversLabState && sites.Contains(ForumSite.LoversLab)
                                   || row.Archive.State is VectorPlexusState && sites.Contains(ForumSite.VectorPlexus))) return;

        await Guarded(token => SelectLoadoutAsync(choice, token));
    }

    /// <summary>Shows a run this page did not start: whether it is going and how far it has got.</summary>
    private void ShowRunStatus(AcquireStatus status)
    {
        if (status.Modlist != FileId)
        {
            // Another list's batch starting or ending changes whether this page may start its own.
            Recompute();
            return;
        }
        if (_ownsRun) return;
        // A finished run's last status stays on the acquirer; it is only worth showing while the run is going.
        if (!status.IsRunning && !IsDownloading) return;
        Downloads = new AcquireProgress(status.Finished, status.Total);
        HasStartedDownloads = true;
        IsDownloading = status.IsRunning;
        Recompute();
    }

    // The acquirer is one singleton for every modlist page; a plan of another list's archives is not this page's.
    private bool IsThisList(ArchivePlan plan)
        => plan.Modlist is { } modlist
            ? modlist == FileId
            : plan.Rows.Select(row => row.Archive).SequenceEqual(_plan.Rows.Select(row => row.Archive));

    private void ShowUnmatched(IReadOnlyList<UnmatchedInbox> unmatched)
    {
        InboxText = unmatched.Count == 0
            ? ""
            : $"In the inbox but not part of this list: {string.Join(", ", unmatched.Select(file => file.FileName))}";
    }

    public async Task PrepareInstallAsync(CancellationToken cancellationToken)
    {
        if (!_loadStarted)
        {
            await LoadAsync(cancellationToken);
            return;
        }

        // IsPlanning is set on the UI thread and cleared when the check ends, so it can be waited on from anywhere.
        await this.WhenAnyValue(vm => vm.IsPlanning).Where(planning => !planning).FirstAsync().ToTask(cancellationToken);
    }

    /// <summary>Reads the list, offers the loadouts of its game and builds the archive table for the first of them.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        _loadStarted = true;
        IsPlanning = true;
        // The list's name is not known yet, so this first line stays out of the log.
        ShowCheck(new PlanProgress(PlanPhase.ReadingList), log: false);
        // From the pick on, the pick itself ends the planning; ending it here too would end a newer pick's.
        var handedOver = false;
        try
        {
            await Guarded(async token =>
            {
                // Parsing the list and decoding its banner take seconds for a big list; on the UI thread the bar could not move.
                _details = await Task.Run(() => _service.Open(FileId, token), token);
                Name = _details.Name;
                Author = _details.Author;
                Version = _details.Version;
                GameName = _details.GameType;
                ArchiveCountText = $"{_details.ArchiveCount} archives";
                ArchiveSizeText = _details.ArchiveSize.ToString();
                Banner = _details.Banner;
                TabTitle = _details.Name;

                // Read after Open so the name and stats show before the list is parsed; the plan below reuses the parse.
                await ShowBlurb(token);

                RefreshLoadoutChoices();
                // Without a loadout of the game, "Create new loadout" is the only way forward, so it starts out picked.
                // An install of this list that is already going decides the pick, so the page shows it instead of
                // offering Install for another loadout.
                var running = PinnedLoadout is null ? _service.RunningInstall(FileId)?.Loadout : null;
                var first = LoadoutChoices.FirstOrDefault(choice => choice.Id is not null && choice.Id == running)
                    ?? LoadoutChoices.FirstOrDefault(choice => choice.Id is not null)
                    ?? WabbajackLoadoutChoice.CreateNew;
                handedOver = true;
                await SelectLoadoutAsync(first, token);
            }, cancellationToken);
        }
        finally
        {
            if (!handedOver)
            {
                IsPlanning = false;
                ClearCheck();
            }
        }
    }

    // A list that cannot be read fails again in the check below, with the message the page shows; the header just goes without.
    private async Task ShowBlurb(CancellationToken token)
    {
        try
        {
            var blurb = await Task.Run(() => _service.ReadBlurb(FileId, token), token);
            Description = blurb.Description;
            ReadmeUri = blurb.Readme;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger?.LogDebug(e, "No description for '{List}'", Name);
        }
    }

    /// <summary>
    /// Picks the loadout to install into and builds the archive table against it. Nothing is downloaded and, for
    /// "Create new loadout", nothing is created: that waits for Download and Install. A pick made while an earlier
    /// one is still being checked replaces it: the earlier check is cancelled and its result is dropped.
    /// </summary>
    public async Task SelectLoadoutAsync(WabbajackLoadoutChoice choice, CancellationToken cancellationToken)
    {
        if (_details is null) throw new InvalidOperationException("The list was not opened yet");

        SelectedLoadout = choice;
        if (_followHolds > 0) AttachToRunningInstall();
        _planReady = false;
        IsPlanning = true;

        // Downloads for the previous pick are not wanted any more, and neither is its check. A run this page did not
        // start is not the previous pick's.
        _acquireCancellation?.Cancel();
        ClearPlanRows();
        var pick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _acquireCancellation = pick;
        var token = pick.Token;
        // The pick above cancelled this page's own run, if it had one; that run is gone as far as the page cares, even
        // while the acquirer is still winding it down.
        var cancelledOwnRun = _ownsRun;
        _ownsRun = false;
        HasStartedDownloads = false;
        IsDownloading = false;

        var started = Stopwatch.GetTimestamp();
        _loggedPhase = null;
        _logger?.LogInformation("Checking modlist '{List}' ({Archives} archives) against {Loadout}", Name, _details.ArchiveCount, choice.Name);
        ShowCheck(new PlanProgress(PlanPhase.ReadingList));
        try
        {
            var planned = await OffUi(progress => _service.BuildPlan(FileId, choice.Id, progress, token), token);
            var replaced = await OffUi(progress => _service.GameFilesReplaced(FileId, choice.Id, progress, token), token);
            if (token.IsCancellationRequested)
            {
                _logger?.LogInformation(
                    "Check of modlist '{List}' dropped: {Reason}", Name,
                    cancellationToken.IsCancellationRequested ? "the page was closed" : "another loadout was picked");
                return;
            }

            GameFilesReplaced = replaced.Select(path => new WabbajackGameFileChoice(path)).ToArray();
            var plan = UsePlanned(planned, rebuildRows: true);

            // Show is what makes the plan the acquirer's current one: from here on it matches the rows to whatever
            // reaches the library, without fetching anything.
            var otherRun = !cancelledOwnRun && !_ownsRun && _acquirer.Status is { IsRunning: true };
            if (otherRun)
            {
                // Showing a plan would abandon the batch that is running, so this one is only drawn.
                _planReady = true;
                ApplyPlan(IsThisList(_acquirer.Plan) && _acquirer.Plan.Rows.Count > 0 ? _acquirer.Plan : plan);
                if (_acquirer.Status is { } running) ShowRunStatus(running);
            }
            else
            {
                Downloads = null;
                _acquirer.Show(plan);
                _planReady = true;
                // The acquirer keeps no rows when no page is active (the user left while planning); the page then
                // shows the plan as built, and the next activation gives it back and looks the rows up.
                var shown = _acquirer.Plan;
                ApplyPlan(shown.Rows.Count > 0 ? shown : plan);
            }
            RefreshInstalledState();

            var counts = WabbajackModlistText.Counts(plan);
            _logger?.LogInformation(
                "Checked modlist '{List}' in {Seconds:0.0} s: {Ready} ready, {ToGet} to get, {ByHand} by hand, {Differing} game files differ, {NotNeeded} not needed",
                Name, Stopwatch.GetElapsedTime(started).TotalSeconds, counts.Ready, counts.ToGet, counts.ByHand, counts.GameFilesDiffer, counts.NotNeeded);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogInformation("Check of modlist '{List}' cancelled: another loadout was picked", Name);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger?.LogWarning(e, "Checking modlist '{List}' failed after {Seconds:0.0} s: {Reason}", Name, Stopwatch.GetElapsedTime(started).TotalSeconds, e.Message);
            throw;
        }
        finally
        {
            // Only the newest pick owns the page's state; a replaced one finishing late must leave it alone.
            if (ReferenceEquals(_acquireCancellation, pick))
            {
                IsPlanning = false;
                ClearCheck();
                Recompute();
            }
        }
    }

    // Hashing and lookups over a big list take long enough to freeze the window when they run on the UI thread.
    private Task<T> OffUi<T>(Func<IProgress<PlanProgress>, Task<T>> work, CancellationToken token)
    {
        var progress = new InlineProgress<PlanProgress>(report =>
        {
            if (!token.IsCancellationRequested) ShowCheck(report);
        });
        return Task.Run(() => work(progress), token);
    }

    private void ShowCheck(PlanProgress progress, bool log = true)
    {
        CheckText = WabbajackModlistText.Checking(progress);
        CheckFraction = WabbajackModlistText.CheckFraction(progress);
        IsCheckIndeterminate = WabbajackModlistText.IsIndeterminate(progress);

        // Each phase is logged once, when it begins.
        if (!log || _loggedPhase == progress.Phase) return;
        _loggedPhase = progress.Phase;
        _logger?.LogInformation("Checking modlist '{List}': {Phase}", Name, CheckText);
    }

    private void ClearCheck()
    {
        CheckText = "";
        CheckFraction = 0;
        IsCheckIndeterminate = false;
    }

    // Reports go straight to the callback on the reporting thread. Progress<T> would post each to the captured
    // context, which is the UI thread this check is being kept off.
    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    /// <summary>
    /// Starts the downloads that need no one and expects the Nexus Mods files the user fetches in the browser. The
    /// list is planned again first, so a download that failed earlier is tried again.
    /// </summary>
    private async Task DownloadAsync(CancellationToken cancellationToken)
    {
        ErrorText = "";
        _acquireCancellation?.Cancel();
        _acquireCancellation = new CancellationTokenSource();
        var token = _acquireCancellation.Token;

        _isPreparingDownloads = true;
        Recompute();
        try
        {
            PlannedModlist planned;
            try
            {
                _loggedPhase = null;
                ShowCheck(new PlanProgress(PlanPhase.ReadingList));
                planned = await OffUi(progress => _service.BuildPlan(FileId, SelectedLoadout?.Id, progress, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            // Another loadout was picked while planning; its own plan and folder map are the ones on the page now.
            if (token.IsCancellationRequested) return;
            // Only a pick builds rows; this plan is for the loadout that pick already built them for.
            var plan = UsePlanned(planned, rebuildRows: false);

            MarkDownloadsStarted();
            var run = _acquirer.Run(plan, new Progress<AcquireProgress>(OnDownloadProgress), token);
            ApplyPlan(_acquirer.Plan);
            _ = ObserveDownloads(run, token);
        }
        finally
        {
            _isPreparingDownloads = false;
            if (!IsPlanning) ClearCheck();
            Recompute();
            // Preparing is a plain field, so the busy-to-idle subscription cannot see it end. A sign-in that came
            // meanwhile is checked now unless a run or another check took over.
            RecheckPendingAccountChanges();
        }
    }

    /// <summary>
    /// Downloads again the rows whose download failed (one archive, or every failed row for null) through the acquirer's
    /// own retry, so they run under the same limits and checks as the first attempt. The list is not planned again:
    /// the rows keep the classification they had. Like Download, it stops when another loadout is picked.
    /// </summary>
    private Task RetryAsync(IReadOnlyCollection<FileIdentity>? archives)
    {
        if (!CanRetryDownloads) return Task.CompletedTask;
        ErrorText = "";
        _acquireCancellation?.Cancel();
        _acquireCancellation = new CancellationTokenSource();
        var token = _acquireCancellation.Token;

        // Another page may have taken the shared acquirer over since this one last showed its rows; put them back, so
        // the retry fetches this list's failures and not that list's.
        if (!IsThisList(_acquirer.Plan) && _plan.Rows.Count > 0) _acquirer.Show(_plan);

        MarkDownloadsStarted();
        var run = _acquirer.Retry(archives, _plan.Modlist, new Progress<AcquireProgress>(OnDownloadProgress), token);
        // The retry has already put its rows back to waiting; a plan the acquirer forgot is not worth showing.
        if (IsThisList(_acquirer.Plan) && _acquirer.Plan.Rows.Count > 0) ApplyPlan(_acquirer.Plan);
        _ = ObserveDownloads(run, token);
        return Task.CompletedTask;
    }

    // Download and Try again both run as this page's own batch.
    private void MarkDownloadsStarted()
    {
        Downloads = null;
        HasStartedDownloads = true;
        IsDownloading = true;
        _ownsRun = true;
    }

    private async Task ObserveDownloads(Task run, CancellationToken token)
    {
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            _logger?.LogWarning(e, "Getting the archives of '{List}' failed", Name);
            ErrorText = e.Message;
        }
        finally
        {
            // A run that a newer pick cancelled must not clear the flag of the run that replaced it.
            if (!token.IsCancellationRequested)
            {
                _ownsRun = false;
                IsDownloading = false;
                Recompute();
            }
        }
    }

    private void OnDownloadProgress(AcquireProgress progress)
    {
        Downloads = progress;
    }

    private void ApplyPlan(ArchivePlan plan)
    {
        _plan = plan;
        ShowArchives(plan);
        // Kept current even while a run's or the store's rows are shown: the page swaps back to them without a new
        // plan when the pick changes to a loadout without the list, a run ends without one, or the list is removed.
        if (_planRows is { } planRows && _mainArchiveByFolder is { } mainArchives)
            WabbajackPlanRows.Update(planRows, mainArchives, plan);

        var (estimate, isLowerBound) = WabbajackModlistText.ExtractedSize(plan);
        ExtractedSizeText = estimate.ToString();
        var note = WabbajackModlistText.FreeSpace(estimate, isLowerBound, _service.FreeSpace());
        FreeSpaceText = note.Text;
        IsFreeSpaceWarning = note.IsWarning;

        AcquireText = WabbajackModlistText.PlanSummary(plan);
        HasWaitingArchives = plan.Rows.Any(row => row.State.WaitsForUser());
        HasFailedDownloads = plan.Rows.Any(row => row.CanRetry);
        ShowPickUpTooltip();
        Recompute();
    }

    // The same archives in the same order keep their row objects and each takes its new plan row, so the table updates
    // the lines that changed. Other archives are another list or another pick, and get new rows.
    private void ShowArchives(ArchivePlan plan)
    {
        bool replaced;
        lock (_rowsLock)
        {
            var current = Archives;
            replaced = current.Count != plan.Rows.Count || current.Where((row, i) => !Equals(row.Plan.Archive, plan.Rows[i].Archive)).Any();
            if (replaced) Archives = plan.Rows.Select(row => new WabbajackArchiveRow(row) { PickUpHint = PickUpFromDownloads }).ToArray();
            else
                for (var i = 0; i < current.Count; i++) current[i].Update(plan.Rows[i]);
        }
        ShowNeedsYou(replaced);
        ShowFiltered(replaced);
    }

    // A row that changed is added to or removed from the section where it belongs; the entries around it are not touched.
    private void ShowNeedsYou(bool rebuild)
    {
        var wanted = Archives.Where(row => row.NeedsYou).OrderBy(row => row, WabbajackNeedsYou.Order).ToList();
        if (rebuild)
        {
            _needsYou = new ObservableCollection<WabbajackArchiveRow>(wanted);
            NeedsYou = _needsYou;
        }
        else ListReconcile.Reconcile(_needsYou, wanted);
        HasNeedsYou = wanted.Count > 0;
        NeedsYouHeading = wanted.Count == 0 ? "" : WabbajackNeedsYou.Heading(wanted.Count);
    }

    private void ShowFiltered(bool rebuild)
    {
        if (ArchiveFilter == WabbajackArchiveFilter.All)
        {
            _filtered = null;
            VisibleArchives = Archives;
            return;
        }
        var wanted = Archives.Where(row => WabbajackNeedsYou.Matches(ArchiveFilter, row.Plan)).ToList();
        if (rebuild || _filtered is null)
        {
            _filtered = new ObservableCollection<WabbajackArchiveRow>(wanted);
            VisibleArchives = _filtered;
        }
        else ListReconcile.Reconcile(_filtered, wanted);
    }

    private void ShowPickUpTooltip()
        => PickUpTooltip = !PickUpFromDownloads
            ? "Pickup is off"
            : _service.IsWatchingDownloads
                ? $"Watching {_service.DownloadsFolderText}"
                : $"Not watching: {_service.DownloadsFolderText} is not a folder that exists";

    private void Recompute()
    {
        CanShowMissing = _planReady && !IsPlanning && _plan.Rows.Any(row => !WabbajackModlistText.IsAvailable(row));
        var hasLoadout = SelectedLoadout is not null;
        InstallBlockedReason = WabbajackModlistText.InstallBlockedReason(hasLoadout, IsPlanning, _planReady, IsInstalling, _plan, SkipMissingArchives, SupersededBy, OtherVersion);
        GameFilesNote = WabbajackModlistText.GameFilesNote(_plan);
        DownloadBlockedReason = WabbajackModlistText.DownloadBlockedReason(IsPlanning, _isPreparingDownloads, _planReady, IsDownloading, _plan, IsInstalling);
        // The acquirer works on one list at a time; starting here would abandon the other list's batch.
        var otherListRuns = _acquirer.Status is { IsRunning: true } running && running.Modlist != FileId;
        if (DownloadBlockedReason == "" && otherListRuns)
            DownloadBlockedReason = "Another modlist's downloads are running. Cancel them or wait for them to finish.";
        OpenNextFiveBlockedReason = WabbajackModlistText.OpenNextFiveBlockedReason(HasStartedDownloads, DownloadBlockedReason, _plan);

        // The reasons are the single source: a button is on exactly when it has none to give.
        CanInstall = InstallBlockedReason == "";
        CanDownload = DownloadBlockedReason == "";
        CanRetryDownloads = _planReady && !IsPlanning && !_isPreparingDownloads && !IsDownloading && !IsInstalling && !otherListRuns;
        // Resume would start a second install into the loadout the running one writes into.
        CanResume = _hasUnfinishedInstall && !IsInstalling;
    }

    private void RefreshLoadoutChoices()
    {
        // A pinned page is for one loadout: nothing else to pick, and no new loadout to create. The loadout can be
        // removed while its page is still open, and then there is nothing to pick at all.
        if (PinnedLoadout is { } pinned)
        {
            var loadout = Loadout.Load(_connection.Db, pinned);
            LoadoutChoices = loadout.IsValid() ? [new WabbajackLoadoutChoice(pinned, loadout.Name)] : [];
            return;
        }

        var game = _details?.Game;
        var choices = new List<WabbajackLoadoutChoice>();
        if (game is { } gameId)
        {
            var db = _connection.Db;
            var ids = WabbajackModlistText.LoadoutsFor(
                Loadout.All(db).Where(loadout => loadout.IsVisible() && GameInstallMetadata.Game.TryGetValue(loadout.Installation, out _))
                    .Select(loadout => (loadout.LoadoutId, GameInstallMetadata.Game.TryGetValue(loadout.Installation, out var g) ? g : default)),
                gameId);
            choices.AddRange(ids.Select(id => new WabbajackLoadoutChoice(id, Loadout.Load(db, id).Name)));
        }

        choices.Add(WabbajackLoadoutChoice.CreateNew);
        LoadoutChoices = choices;
    }

    private void RefreshInstalledState()
    {
        try
        {
            var db = _connection.Db;
            WabbajackModlistLoadoutGroup.ReadOnly? found = null;
            if (SelectedLoadout?.Id is { } loadoutId)
            {
                found = WabbajackModlistLoadoutGroup.All(db)
                    .Where(group => group.ModlistId.Value == FileId.Value)
                    .Where(group => group.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadoutId)
                    .Select(group => (WabbajackModlistLoadoutGroup.ReadOnly?)group)
                    .FirstOrDefault();
            }

            _groupId = found?.WabbajackModlistLoadoutGroupId;
            IsInstalled = found is not null;
            var install = SelectedLoadout?.Id is { } inLoadout ? WabbajackModlistInstallState.ReadInstall(db, FileId, inLoadout) : null;
            SupersededBy = install?.SupersededBy;
            OtherVersion = install?.OtherVersion;
            _hasUnfinishedInstall = SelectedLoadout?.Id is { } resumable && WabbajackModlistInstallState.Read(db, FileId, resumable) == WabbajackModlistCardState.Incomplete;
            CanResume = _hasUnfinishedInstall && !IsInstalling;
            SkippedFiles = found is { } owner
                ? WabbajackSkippedFile.All(db).Where(skipped => skipped.GroupId == owner.WabbajackModlistLoadoutGroupId).Select(skipped => new WabbajackSkippedRow(skipped.To, skipped.Reason, skipped.Kind)).ToArray()
                : [];
            // The live rows stay until the run is over: a commit of the install is a revision too, and reading the
            // store for every one of them would be work per directive that also swaps the live rows away.
            if (_followed is null) ShowStoreRows(db);
        }
        catch (Exception e)
        {
            // A revision can land while the group is being removed; the next one corrects the state.
            _logger?.LogDebug(e, "Could not read the installed state of '{List}'", Name);
        }
    }

    private void ShowStoreRows(IDb db)
    {
        if (_groupId is not { } group)
        {
            // Nothing is installed here, so the rows are the plan's, or none when the pick has no folder map.
            IModInstallRows planned = _planRows ?? ModInstallRows.Empty;
            if (!ReferenceEquals(Mods, planned)) ShowMods(planned, owned: null);
            return;
        }

        var read = InstalledModRows.Read(db, group);
        if (_storeRows is { } shown && InstalledModRows.Same(shown, read)) read.Dispose();
        else ShowMods(read, read);
    }

    // Keeps the rows and map a check brought for the page. A pick builds new rows from the folders; a later plan of the
    // same pick only refreshes the map, so the rows the page shows stay the same objects.
    private ArchivePlan UsePlanned(PlannedModlist planned, bool rebuildRows)
    {
        _mainArchiveByFolder = planned.MainArchiveByFolder;
        if (planned.Folders is null) ClearPlanRows();
        else if (rebuildRows || _planRows is null)
        {
            ClearPlanRows();
            _planRows = WabbajackPlanRows.Build(planned.Folders);
        }
        return planned.Plan;
    }

    private void ClearPlanRows()
    {
        var replaced = _planRows;
        if (replaced is null) return;
        _planRows = null;
        _mainArchiveByFolder = null;
        if (ReferenceEquals(Mods, replaced)) ShowMods(ModInstallRows.Empty, owned: null);
        replaced.Dispose();
    }

    // Swaps the rows the page shows and lets go of the store rows it replaced.
    private void ShowMods(IModInstallRows next, ModInstallRows? owned)
    {
        var replaced = _storeRows;
        _storeRows = owned;
        Mods = next;
        replaced?.Dispose();
    }

    private async Task InstallAsync()
    {
        var picked = SelectedLoadout ?? throw new InvalidOperationException("No loadout is selected");
        ErrorText = "";
        ShowInstallStatus(new WabbajackInstallStatus(WabbajackModlistText.Progress(ModlistInstallProgress.Snapshot.Empty), 0));
        IsInstalling = true;
        Recompute();

        var keep = GameFilesReplaced.Where(file => file.Keep).Select(file => file.Path).ToHashSet();
        try
        {
            var target = picked.Id ?? await CreatePickedLoadout();
            await Follow(_service.StartInstall(FileId, target, new InstallOptions(SkipMissingArchives, keep)));
        }
        catch (OperationCanceledException)
        {
            ShowInstallStatus(default);
        }
        catch (Exception e)
        {
            // A refusal to start (another install is writing into the loadout) or a loadout that could not be created.
            _logger?.LogWarning(e, "Installing '{List}' failed", Name);
            ErrorText = e.Message;
            ShowInstallStatus(default);
        }
        finally
        {
            if (_followed is null)
            {
                IsInstalling = false;
                RefreshInstalledState();
                Recompute();
            }
        }
    }

    public IDisposable FollowRunningInstall()
    {
        _followHolds++;
        AttachToRunningInstall();
        return Disposable.Create(() =>
        {
            // The last one to let go ends the page's view of the run: a page nobody shows has no use for every snapshot
            // of an install that writes hundreds of thousands of files. The next hold finds the run again.
            if (--_followHolds == 0 && _followed is not null) StopFollowing();
        });
    }

    /// <summary>
    /// Follows the run into the selected or pinned loadout. With no loadout yet, the run of this list wherever it
    /// writes: an unpinned page does not know the loadout until it has picked one, and the run may be into any.
    /// </summary>
    public void AttachToRunningInstall()
    {
        var loadout = SelectedLoadout?.Id ?? PinnedLoadout;
        var run = loadout is { } id ? _service.RunningInstall(FileId, id)
            : SelectedLoadout is null ? _service.RunningInstall(FileId)
            : null;
        if (run is not null)
        {
            _ = Follow(run);
            return;
        }

        // The run being shown writes into a loadout that is not the one picked now.
        if (_followed is { } other && other.Loadout != loadout) StopFollowing();
    }

    /// <summary>Shows <paramref name="run"/> until it ends. Following the run already shown changes nothing.</summary>
    private Task Follow(IWabbajackInstallRun run)
    {
        if (ReferenceEquals(_followed, run)) return _followedCompletion;

        StopFollowing();
        _followed = run;
        ShowMods(run.Mods, owned: null);
        IsInstalling = true;
        if (ProgressText == "") ShowInstallStatus(new WabbajackInstallStatus(WabbajackModlistText.Progress(ModlistInstallProgress.Snapshot.Empty), 0));
        Recompute();

        // Progress comes from the install job's thread, one snapshot per item. Only the latest is worth showing, and
        // a job per snapshot would back the UI thread up so that the views fed from this status (the page's and the
        // collection header's, which hop through further queues) each show a different moment of the run.
        _followedProgress = WabbajackInstallStatusFeed.Follow(run.Progress)
            .ObserveLatestOn(RxApp.MainThreadScheduler)
            .Subscribe(status =>
            {
                if (ReferenceEquals(_followed, run)) ShowInstallStatus(status);
            });
        return _followedCompletion = AwaitRun(run);
    }

    private async Task AwaitRun(IWabbajackInstallRun run)
    {
        try
        {
            await run.Completion;
        }
        catch (OperationCanceledException)
        {
            // Cancelled from the Jobs list: nothing to report, the page just stops showing it.
        }
        catch (Exception e)
        {
            _logger?.LogWarning(e, "Installing '{List}' failed", Name);
            if (ReferenceEquals(_followed, run)) ErrorText = e.Message;
        }
        finally
        {
            // Another pick may have moved the page on to a different run, or none.
            if (ReferenceEquals(_followed, run)) StopFollowing();
        }
    }

    // Ends the page's view of the run and brings the rest of the page up to date with what the run left.
    private void StopFollowing()
    {
        _followedProgress.Dispose();
        _followedProgress = Disposable.Empty;
        _followed = null;
        ShowInstallStatus(default);
        IsInstalling = false;
        RefreshInstalledState();
        Recompute();
    }

    private void ShowInstallStatus(WabbajackInstallStatus status)
    {
        InstallStatus = status;
    }

    // "Create new loadout" is only a pick until Install; this is where the loadout comes into being.
    private async Task<LoadoutId> CreatePickedLoadout()
    {
        var game = _details?.Game ?? throw new InvalidOperationException($"The app has no title for the list's game ({_details?.GameType})");
        var created = await _service.CreateLoadout(game, CancellationToken.None);
        RefreshLoadoutChoices();
        SelectedLoadout = LoadoutChoices.First(choice => choice.Id == created);
        return created;
    }

    private void OpenHealthCheck()
    {
        var target = SelectedLoadout?.Id ?? throw new InvalidOperationException("No loadout is selected");
        var pageData = new PageData
        {
            FactoryId = DiagnosticListPageFactory.StaticId,
            Context = new DiagnosticListPageContext { LoadoutId = target },
        };
        GetWorkspaceController().OpenPage(WorkspaceId, pageData, new OpenPageBehavior.NewTab(PanelId));
    }

    public IErrorPresenter ErrorPresenter => _provider.GetRequiredService<IErrorPresenter>();

    public async Task AddDroppedFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var files = paths.Select(path => FileSystem.Shared.FromUnsanitizedFullPath(path)).Where(path => path.FileExists).ToArray();
        if (files.Length == 0) return;
        await Guarded(async token => ShowUnmatched(await _service.AddToInbox(files, token)), cancellationToken);
    }

    // Everything the page starts from a click ends up here, so a failure is shown on the page instead of being swallowed by the command.
    private Task Guarded(Func<CancellationToken, Task> action) => Guarded(action, CancellationToken.None);

    private async Task Guarded(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        try
        {
            await action(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger?.LogWarning(e, "The modlist page failed");
            ErrorText = e.Message;
        }
    }
}
