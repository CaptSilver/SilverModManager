using SilverModManager.Abstractions.Downloads;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Games.FileHashes;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.Forums;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Wabbajack.Acquire.Hosts;
using SilverModManager.Wabbajack.Format;
using SilverModManager.Wabbajack.Library;
using SilverModManager.Wabbajack.Mapping;
using SilverModManager.Abstractions.Games.Modlists;

namespace SilverModManager.Wabbajack.Acquire;

/// <summary>
/// Matches each archive of a modlist to the library and says what is left to do about the ones it does not hold.
/// </summary>
public sealed class ArchiveInventory(
    ILibraryArchiveLocator locator,
    ILoginManager loginManager,
    IGameDomainToGameIdMappingCache mappingCache,
    IConnection connection,
    IFileStore fileStore,
    IFileIdentityResolver identityResolver,
    IFileHashesService fileHashes,
    IForumLoginState forums,
    UrlDownloaders urlDownloaders)
{
    /// <summary>The reader of the loadout's game files that <see cref="Build"/> checked the list against.</summary>
    public GameFileSourceLookup GameFilesFor(Loadout.ReadOnly loadout) => new(loadout, connection, fileStore, identityResolver, fileHashes);

    /// <summary>
    /// The reader of an installation's game files when there is no loadout to go through, such as one the user picked
    /// but has not created yet. Backups are pinned to the installation, so they still count.
    /// </summary>
    public GameFileSourceLookup GameFilesFor(GameInstallation installation)
    {
        // An installation the app has never managed has no metadata row, and so no backups: the game folder is all there is.
        var registry = connection.ServiceProvider.GetRequiredService<IGameRegistry>();
        EntityId? installationId = registry.TryGetMetadata(installation, out var metadata) ? metadata.Id : null;
        return new GameFileSourceLookup(installation, installationId, connection, fileStore, identityResolver, fileHashes);
    }

    public Task<ArchivePlan> Build(ModList list, IDb db, Loadout.ReadOnly loadout, CancellationToken cancellationToken = default)
        => Build(list, db, GameFilesFor(loadout), cancellationToken);

    /// <summary>
    /// Matches every archive of <paramref name="list"/>. The archives that only need a lookup go first, then the game
    /// files, which are read from disk and take the time; <paramref name="progress"/> follows both.
    /// </summary>
    public async Task<ArchivePlan> Build(ModList list, IDb db, GameFileSourceLookup gameFiles, CancellationToken cancellationToken = default, IProgress<PlanProgress>? progress = null, Mo2ProgramArchives? program = null)
    {
        program ??= FindModOrganizer(list, gameFiles.Installation);
        var rows = new ArchivePlanRow[list.Archives.Count];
        // Read from the directives once, not for each archive.
        var check = HeldArchiveCheck.For(list, fileStore);
        var gate = new PlanProgressGate(progress);
        // Asked of Nexus Mods once per plan and only if a Nexus archive needs it: the login manager's cached flag can
        // still be empty minutes after start-up, which planned a Premium account's downloads as browser links.
        var account = new PlanAccount(loginManager);

        var lookups = Enumerable.Range(0, rows.Length).Where(i => list.Archives[i].State is not GameFileSourceState).ToArray();
        var done = 0;
        gate.Report(new PlanProgress(PlanPhase.CheckingLibrary, 0, lookups.Length));
        foreach (var index in lookups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows[index] = await ClassifyWithModOrganizer(list.Archives[index], program, db, gameFiles, check, account, cancellationToken);
            gate.Report(new PlanProgress(PlanPhase.CheckingLibrary, ++done, lookups.Length));
        }

        var reads = Enumerable.Range(0, rows.Length).Where(i => list.Archives[i].State is GameFileSourceState).ToArray();
        var totalBytes = reads.Sum(i => list.Archives[i].Size);
        long bytesDone = 0;
        if (reads.Length > 0) gate.Report(new PlanProgress(PlanPhase.HashingGameFiles, 0, totalBytes));

        // Files are hashed together, but only as many as the disk can serve without starving the rest of the app.
        using var readers = new SemaphoreSlim(HashingLimits.FileReaders);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hashing = reads.Select(index => Task.Run(async () =>
        {
            await readers.WaitAsync(stop.Token);
            try
            {
                var archive = list.Archives[index];
                var name = ((GameFileSourceState)archive.State).GameFile.ToString();
                long credited = 0;
                // A read is credited up to the archive's size, so a file longer than the list says never pushes the bar past its share.
                void Credit(long bytes)
                {
                    var step = Math.Min(bytes, archive.Size - credited);
                    if (step <= 0) return;
                    credited += step;
                    gate.Report(new PlanProgress(PlanPhase.HashingGameFiles, Interlocked.Add(ref bytesDone, step), totalBytes, name));
                }

                rows[index] = await ClassifyGameFile(archive, (GameFileSourceState)archive.State, gameFiles, read => Credit(read), stop.Token);
                // A file that needed no read still counts as done.
                Credit(archive.Size - credited);
            }
            catch
            {
                await stop.CancelAsync();
                throw;
            }
            finally
            {
                readers.Release();
            }
        }, stop.Token)).ToArray();
        await AwaitAll(hashing, cancellationToken);
        return new ArchivePlan(rows, Check: check);
    }

    /// <summary>
    /// Waits for every task. The first failure cancels the others, so the error to report is the real one, not the
    /// cancellation it caused in a task that happened to come earlier in the list.
    /// </summary>
    private static async Task AwaitAll(Task[] tasks, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAll(tasks);
        }
        catch when (!cancellationToken.IsCancellationRequested && tasks.Select(t => t.Exception?.InnerException).FirstOrDefault(e => e is not null and not OperationCanceledException) is { } real)
        {
            ExceptionDispatchInfo.Capture(real).Throw();
        }
    }

    /// <summary>
    /// The Mod Organizer 2 release among the archives is not fetched, whether or not the library holds it: nothing
    /// of it is installed. One the list still takes a mod's or the game's file from is looked up like any other.
    /// </summary>
    private async Task<ArchivePlanRow> ClassifyWithModOrganizer(ArchiveEntry archive, Mo2ProgramArchives program, IDb db, GameFileSourceLookup gameFiles, HeldArchiveCheck check, PlanAccount account, CancellationToken cancellationToken)
    {
        if (program.NotNeeded.Contains(archive.XxHash64))
            return new ArchivePlanRow(archive, ArchiveState.NotNeeded, null, null, null);

        var row = await Classify(archive, db, gameFiles, check, account, cancellationToken);
        if (!program.Kept.TryGetValue(archive.XxHash64, out var why)) return row;

        // The reason it is still wanted does not replace why it is fetched again.
        return row with { Note = row.Note is { } fetchedAgain ? $"{why}. {fetchedAgain}" : why };
    }

    private static Mo2ProgramArchives FindModOrganizer(ModList list, GameInstallation installation)
    {
        var roots = installation.Game is IMo2InstanceTarget target
            ? Mo2Layout.GameRootFolders(installation, target, list.Directives.Select(d => d.To).ToArray())
            : new HashSet<string>();
        return Mo2Program.Find(list, roots);
    }

    private async Task<ArchivePlanRow> Classify(ArchiveEntry archive, IDb db, GameFileSourceLookup gameFiles, HeldArchiveCheck check, PlanAccount account, CancellationToken cancellationToken)
    {
        // A game file is never in the library, whatever its hash says.
        if (archive.State is GameFileSourceState gameFile)
            return await ClassifyGameFile(archive, gameFile, gameFiles, null, cancellationToken);

        var candidates = HeldCopies(db, archive);
        foreach (var candidate in candidates)
        {
            if (check.IsComplete(db, archive.XxHash64, candidate))
                return new ArchivePlanRow(archive, ArchiveState.Have, null, null, candidate);
        }

        // What the library holds cannot serve the list, so the archive is fetched as if it were missing.
        // The incomplete copy stays on the row: it still serves every file the list reads from it except the nested
        // archives it lacks, so an install that skips the unfetchable archive can use it.
        var row = await ClassifyBySource(archive, account, cancellationToken);
        return candidates.Count == 0 ? row : row with { Library = candidates[0], Note = IncompleteCopyNote };
    }

    /// <summary>
    /// The account kind for one plan, asked on first use. A failed lookup is not remembered, so it fails the plan
    /// instead of leaving some rows planned without an answer.
    /// </summary>
    private sealed class PlanAccount(ILoginManager loginManager)
    {
        private NexusAccountKind? _kind;

        public async ValueTask<NexusAccountKind> Get(CancellationToken cancellationToken)
        {
            if (_kind is { } known) return known;
            var kind = await NexusAccountLookup.Current(loginManager, cancellationToken);
            _kind = kind;
            return kind;
        }
    }

    private const string IncompleteCopyNote = "The library holds this archive without the archives inside it that the list copies whole; fetching it again adds them";

    /// <summary>Every library file that stands for the archive: the one with its hash, and for a Nexus Mods file the downloads of that very file.</summary>
    private List<LibraryFile.ReadOnly> HeldCopies(IDb db, ArchiveEntry archive)
    {
        var copies = new List<LibraryFile.ReadOnly>();
        if (locator.FindByXxHash64(db, archive.XxHash64) is { } held) copies.Add(held);

        if (archive.State is NexusState nexus && NexusDomain(nexus) is { } domain)
            copies.AddRange(FindByIdentity(db, domain, nexus, archive));
        return copies;
    }

    private async Task<ArchivePlanRow> ClassifyBySource(ArchiveEntry archive, PlanAccount account, CancellationToken cancellationToken)
    {
        if (archive.State is NexusState nexus)
        {
            var domain = NexusDomain(nexus);
            if (domain is null)
                return Row(archive, ArchiveState.Unsupported, $"the list's game '{nexus.GameName}' has no Nexus Mods domain here");

            var page = NexusModsUrlBuilder.GetFileDownloadUri(domain.Value, ModId.From((uint)nexus.ModId), FileId.From((uint)nexus.FileId), useNxmLink: true);
            return await account.Get(cancellationToken) == NexusAccountKind.Premium
                ? new ArchivePlanRow(archive, ArchiveState.Automatic, null, page, null)
                : new ArchivePlanRow(archive, ArchiveState.Browser, null, page, null);
        }

        return archive.State switch
        {
            HttpState { Headers.Length: > 0 } http when HeaderPolicy.Refused(http.Headers).FirstOrDefault() is { } refused
                => Row(archive, ArchiveState.Manual, $"the list asks for the request header {refused}, which this app does not send", http.Url),
            HttpState => Row(archive, ArchiveState.Automatic),
            WabbajackCdnState => Row(archive, ArchiveState.Automatic),
            // The prompt stays on the archive's state for when the host's job fails and the user has to follow it.
            ManualState manual when urlDownloaders.For(manual.Url) is not null => Row(archive, ArchiveState.Automatic, page: manual.Url),
            ManualState manual => Row(archive, ArchiveState.Manual, manual.Prompt, manual.Url),
            MegaState mega when !MegaLink.TryParse(mega.Url, out _) => Row(archive, ArchiveState.Manual, "the MEGA link is not a file link this app can read; download it in your browser", mega.Url),
            MegaState or GoogleDriveState or MediaFireState or ModDbState => Row(archive, ArchiveState.Automatic),
            LoversLabState loversLab => ClassifyForum(archive, ForumSite.LoversLab, loversLab.Url, loversLab.FileId, loversLab.FileName, loversLab.IsAttachment),
            VectorPlexusState vectorPlexus => ClassifyForum(archive, ForumSite.VectorPlexus, vectorPlexus.Url, vectorPlexus.FileId, vectorPlexus.FileName, vectorPlexus.IsAttachment),
            UnsupportedState unsupported => Row(archive, ArchiveState.Unsupported, $"the list uses a source this app cannot download from ({unsupported.TypeName})", Uri.TryCreate(unsupported.Url, UriKind.Absolute, out var url) ? url : null),
            _ => Row(archive, ArchiveState.Unsupported, $"the list uses a source this app does not know ({archive.State.GetType().Name})"),
        };
    }

    /// <summary>
    /// A forum row is fetched through the site's files API, which needs the file's id and name from the list and a
    /// sign-in. Each missing piece says what is missing; a site the app has no client id for sends the user to the page.
    /// </summary>
    private ArchivePlanRow ClassifyForum(ArchiveEntry archive, ForumSite site, Uri? url, long? fileId, string? fileName, bool isAttachment)
    {
        var siteName = site.DisplayName();
        if (isAttachment) return Row(archive, ArchiveState.Manual, "A forum attachment; download it from the page", url);
        if (fileId is null) return Row(archive, ArchiveState.Manual, "The list doesn't record the file id", url);
        if (string.IsNullOrEmpty(fileName)) return Row(archive, ArchiveState.Manual, "The list doesn't record the file name", url);
        if (!forums.CanSignIn(site)) return Row(archive, ArchiveState.Manual, $"Download '{fileName}' from the {siteName} page", url);

        // The address can carry a csrf key and the page is logged and stored, so the row keeps only the path.
        var page = url is null ? null : new Uri(url.GetLeftPart(UriPartial.Path));
        return forums.IsSignedIn(site)
            ? Row(archive, ArchiveState.Automatic, page: page)
            : Row(archive, ArchiveState.SignIn, $"Sign in to {siteName} to download this", page);
    }

    private static ArchivePlanRow Row(ArchiveEntry archive, ArchiveState state, string? reason = null, Uri? page = null)
        => new(archive, state, reason, page, null);

    /// <summary>The domain the state's files are listed under, never the loadout's own: SSE lists pull from the Skyrim (LE) domain.</summary>
    private static GameDomain? NexusDomain(NexusState state) => WabbajackGames.NexusDomainFor(state.GameName);

    /// <summary>
    /// The library files that came from this very Nexus Mods file. File ids are immutable, so identity is as good as a
    /// hash for something the app downloaded itself, provided the size agrees. A recorded xxHash64 that differs rules it out.
    /// </summary>
    private IEnumerable<LibraryFile.ReadOnly> FindByIdentity(IDb db, GameDomain domain, NexusState state, ArchiveEntry archive)
    {
        var gameId = mappingCache.GetId(domain);
        var uid = new FileUid(FileId.From((uint)state.FileId), gameId);

        foreach (var datom in db.Datoms(NexusModsFileMetadata.Uid, uid))
        {
            var metadata = NexusModsFileMetadata.Load(db, datom.E);
            if (!metadata.IsValid()) continue;

            foreach (var item in NexusModsLibraryItem.FindByFileMetadata(db, metadata))
            {
                var file = LibraryFile.Load(db, item.Id);
                if (!file.IsValid()) continue;

                if (file.XxHash64Identity() is { } known)
                {
                    if (known.Equals(archive.XxHash64)) yield return file;
                    continue;
                }

                if (NexusModsFileMetadata.Size.TryGetValue(metadata, out var recorded) && recorded.Value == (ulong)archive.Size)
                    yield return file;
            }
        }
    }

    private static async Task<ArchivePlanRow> ClassifyGameFile(ArchiveEntry archive, GameFileSourceState state, GameFileSourceLookup gameFiles, Action<int>? onRead, CancellationToken cancellationToken)
    {
        var described = await gameFiles.Describe(state.GameFile, cancellationToken, onRead);
        if (described is null)
            return Row(archive, ArchiveState.GameFileVersion, $"'{state.GameFile}' is not in your game folder; the list was made for game version {state.GameVersion}") with { GameFileAbsent = true };

        if (described.Value.XxHash64.Equals(state.XxHash64)) return Row(archive, ArchiveState.GameFile);

        var installed = gameFiles.InstalledVersion;
        if (installed is not null && SameVersion(installed, state.GameVersion))
        {
            var store = gameFiles.Installation.LocatorResult.Store;
            return Row(archive, ArchiveState.GameFileVersion,
                $"'{state.GameFile}' is not the game's original: something replaced it, {GameFileReplacement.Cause}, and the app has no copy of the original to use. Verify the game's files {GameFileReplacement.VerifyWhere(store)} to put it back.")
                with { GameFileReplaced = true, InstalledFrom = store };
        }

        var detail = installed is null ? "your game's version could not be read" : $"yours is {installed}";
        return Row(archive, ArchiveState.GameFileVersion,
            $"'{state.GameFile}' differs from the list's copy: the list was made for game version {state.GameVersion}, {detail}");
    }

    /// <summary>Whether the list's version text names <paramref name="installed"/>; "1.5.97" and "1.5.97.0" are the same version.</summary>
    private static bool SameVersion(Version installed, string listVersion)
        => Version.TryParse(listVersion, out var listed) && Normalise(listed) == Normalise(installed);

    private static Version Normalise(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));
}
