using System.Collections.Concurrent;
using System.Net;
using SilverModManager.Games.Bethesda.Loot.Masterlists;

namespace SilverModManager.Games.Bethesda.Loot.Tests.Masterlists;

public class MasterlistStoreTests : IDisposable
{
    private const string ValidMasterlist = "plugins:\n  - name: cached.esp\n";
    private const string ValidPrelude = "globals:\n  - type: note\n    content: Prelude.\n";
    private const LootGame Game = LootGame.Skyrim;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "loot-store-" + Guid.NewGuid().ToString("N"));
    private readonly BundledMasterlistStore _bundled = new();

    public MasterlistStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private CachingMasterlistStore Store() => new(NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(_dir), _bundled);

    private string MasterlistCache => Path.Combine(_dir, "loot", "skyrim", "masterlist.yaml");
    private string PreludeCache => Path.Combine(_dir, "loot", "prelude.yaml");

    private void WriteCache(string path, string text, DateTime lastWriteUtc, string? etag = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text);
        System.IO.File.SetLastWriteTimeUtc(path, lastWriteUtc);
        if (etag is not null) System.IO.File.WriteAllText(path + ".etag", etag);
    }

    private DateTime AfterLock => _bundled.RetrievedOn("skyrim").UtcDateTime.AddDays(3);

    [Fact]
    public void BundledStoreServesTheEmbeddedFiles()
    {
        var content = _bundled.Current(Game);

        content.Masterlist.Should().Contain("plugins:");
        content.Prelude.Should().Be(_bundled.PreludeText());
    }

    [Fact]
    public void LockDatesAreMidnightUtc()
    {
        var retrieved = _bundled.RetrievedOn("skyrim");

        retrieved.Offset.Should().Be(TimeSpan.Zero);
        retrieved.TimeOfDay.Should().Be(TimeSpan.Zero);
        _bundled.RetrievedOn("prelude").Should().Be(retrieved);
    }

    [Fact]
    public void TheBundledRevisionNamesTheCommitFromTheLock()
    {
        var lockText = new StreamReader(typeof(BundledMasterlistStore).Assembly.GetManifestResourceStream("loot/masterlists.lock.json")!).ReadToEnd();
        using var lockFile = System.Text.Json.JsonDocument.Parse(lockText);
        var commit = lockFile.RootElement.GetProperty("files").EnumerateArray()
            .Single(file => file.GetProperty("repo").GetString() == "skyrim").GetProperty("commit").GetString()!;

        var revision = _bundled.Current(Game).Revision;

        revision.Should().StartWith("skyrim ").And.Contain(commit[..10]).And.Contain("bundled");
    }

    [Fact]
    public void ARevisionFromTheCacheSaysItWasDownloadedAndWhen()
    {
        WriteCache(MasterlistCache, ValidMasterlist, new DateTime(2099, 3, 4, 0, 0, 0, DateTimeKind.Utc));

        Store().Current(Game).Revision.Should().Be("skyrim (downloaded 2099-03-04)");
    }

    [Fact]
    public void WithoutACacheTheRevisionIsTheBundledOne()
    {
        Store().Current(Game).Revision.Should().Be(_bundled.Current(Game).Revision);
    }

    [Fact]
    public void WithoutACacheTheBundledCopyIsUsed()
    {
        Store().Current(Game).Masterlist.Should().Be(_bundled.Current(Game).Masterlist);
    }

    [Fact]
    public void ACacheNewerThanTheLockDateWins()
    {
        WriteCache(MasterlistCache, ValidMasterlist, AfterLock);

        Store().Current(Game).Masterlist.Should().Be(ValidMasterlist);
    }

    [Fact]
    public void ACacheOlderThanTheLockDateLoses()
    {
        WriteCache(MasterlistCache, ValidMasterlist, _bundled.RetrievedOn("skyrim").UtcDateTime.AddDays(-30));

        Store().Current(Game).Masterlist.Should().Be(_bundled.Current(Game).Masterlist);
    }

    [Fact]
    public void ACachedPreludeIsUsedWhenNewer()
    {
        WriteCache(PreludeCache, ValidPrelude, AfterLock);

        Store().Current(Game).Prelude.Should().Be(ValidPrelude);
    }

    [Fact]
    public void ACachedPreludeOlderThanItsLockDateLoses()
    {
        WriteCache(PreludeCache, ValidPrelude, _bundled.RetrievedOn("prelude").UtcDateTime.AddDays(-30));

        Store().Current(Game).Prelude.Should().Be(_bundled.PreludeText());
    }

    [Fact]
    public void ACacheWrittenOnTheLockDayWins()
    {
        // The lock only records a day, so a copy saved at the start of that day may be newer than the bundle.
        WriteCache(MasterlistCache, ValidMasterlist, _bundled.RetrievedOn("skyrim").UtcDateTime);

        Store().Current(Game).Masterlist.Should().Be(ValidMasterlist);
    }

    [Fact]
    public async Task NotModifiedKeepsTheCacheAndSendsTheStoredETag()
    {
        WriteCache(MasterlistCache, ValidMasterlist, AfterLock, "\"abc\"");
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified));

        var result = await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        result.Should().Be(MasterlistRefreshResult.NotModified);
        System.IO.File.ReadAllText(MasterlistCache).Should().Be(ValidMasterlist);
        handler.Requests.Should().Contain(r => r.RequestUri!.AbsolutePath.EndsWith("/loot/skyrim/v0.29/masterlist.yaml") && r.Headers.IfNoneMatch.Single().Tag == "\"abc\"");
    }

    [Fact]
    public async Task OkReplacesTheCacheAndStoresTheETag()
    {
        var handler = new FakeHandler(r => Ok(r.RequestUri!.AbsolutePath.Contains("prelude") ? ValidPrelude : ValidMasterlist, "\"new\""));

        var result = await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        result.Should().Be(MasterlistRefreshResult.Updated);
        System.IO.File.ReadAllText(MasterlistCache).Should().Be(ValidMasterlist);
        System.IO.File.ReadAllText(MasterlistCache + ".etag").Should().Be("\"new\"");
        System.IO.File.ReadAllText(PreludeCache).Should().Be(ValidPrelude);
        Store().Current(Game).Masterlist.Should().Be(ValidMasterlist);
    }

    [Fact]
    public async Task ServerErrorKeepsThePreviousCopy()
    {
        WriteCache(MasterlistCache, ValidMasterlist, AfterLock, "\"old\"");
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        result.Should().Be(MasterlistRefreshResult.Failed);
        System.IO.File.ReadAllText(MasterlistCache).Should().Be(ValidMasterlist);
        System.IO.File.ReadAllText(MasterlistCache + ".etag").Should().Be("\"old\"");
    }

    [Fact]
    public async Task UnparsableBodyKeepsThePreviousCopy()
    {
        WriteCache(MasterlistCache, ValidMasterlist, AfterLock, "\"old\"");
        var handler = new FakeHandler(r => Ok(r.RequestUri!.AbsolutePath.Contains("prelude") ? ValidPrelude : "plugins: [unterminated\n  - : :", "\"bad\""));

        var result = await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        result.Should().Be(MasterlistRefreshResult.Failed);
        System.IO.File.ReadAllText(MasterlistCache).Should().Be(ValidMasterlist);
        System.IO.File.ReadAllText(MasterlistCache + ".etag").Should().Be("\"old\"");
    }

    [Fact]
    public async Task UnparsableBodyWithNoCacheLeavesNothingBehind()
    {
        var handler = new FakeHandler(r => Ok(r.RequestUri!.AbsolutePath.Contains("prelude") ? ValidPrelude : "plugins: [unterminated", "\"bad\""));

        var result = await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        result.Should().Be(MasterlistRefreshResult.Failed);
        System.IO.File.Exists(MasterlistCache).Should().BeFalse();
        System.IO.File.Exists(PreludeCache).Should().BeFalse();
    }

    [Fact]
    public async Task NetworkExceptionKeepsThePreviousCopy()
    {
        WriteCache(MasterlistCache, ValidMasterlist, AfterLock);
        var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));

        var result = await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        result.Should().Be(MasterlistRefreshResult.Failed);
        System.IO.File.ReadAllText(MasterlistCache).Should().Be(ValidMasterlist);
    }

    [Fact]
    public async Task AStaleETagIsNotSentWhenTheCacheFileIsGone()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MasterlistCache)!);
        System.IO.File.WriteAllText(MasterlistCache + ".etag", "\"orphan\"");
        var handler = new FakeHandler(r => Ok(ValidMasterlist, "\"n\""));

        await Store().RefreshAsync(Game, new HttpClient(handler), CancellationToken.None);

        handler.Requests.Should().OnlyContain(r => r.Headers.IfNoneMatch.Count == 0);
    }

    private const string OldMasterlist = "plugins:\n  - name: old.esp\n";
    private const string OldPrelude = "globals:\n  - type: note\n    content: Old prelude.\n";

    private void WriteOldPair()
    {
        WriteCache(MasterlistCache, OldMasterlist, AfterLock, "\"old-m\"");
        WriteCache(PreludeCache, OldPrelude, AfterLock, "\"old-p\"");
    }

    private async Task<MasterlistRefreshResult> RefreshWithNewPair(CachingMasterlistStore? store = null) =>
        await (store ?? Store()).RefreshAsync(Game, new HttpClient(new FakeHandler(r =>
            Ok(r.RequestUri!.AbsolutePath.Contains("prelude") ? ValidPrelude : ValidMasterlist, "\"new\""))), CancellationToken.None);

    [Fact]
    public async Task AFailureWritingTheMasterlistLeavesTheOldPair()
    {
        WriteOldPair();
        var store = new CachingMasterlistStore(NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(_dir), _bundled)
        {
            WriteFile = (path, content) =>
            {
                if (path.StartsWith(MasterlistCache, StringComparison.Ordinal))
                    throw new IOException("masterlist write failed");
                System.IO.File.WriteAllText(path, content);
            },
        };

        (await RefreshWithNewPair(store)).Should().Be(MasterlistRefreshResult.Failed);

        var current = Store().Current(Game);
        current.Masterlist.Should().Be(OldMasterlist);
        current.Prelude.Should().Be(OldPrelude);
        System.IO.File.ReadAllText(PreludeCache + ".etag").Should().Be("\"old-p\"");
        Directory.GetFiles(Path.GetDirectoryName(PreludeCache)!, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task AStaleTmpEntryDoesNotBlockARefresh()
    {
        WriteOldPair();
        Directory.CreateDirectory(MasterlistCache + ".tmp");

        (await RefreshWithNewPair()).Should().Be(MasterlistRefreshResult.Updated);

        var current = Store().Current(Game);
        current.Masterlist.Should().Be(ValidMasterlist);
        current.Prelude.Should().Be(ValidPrelude);
    }

    [Fact]
    public async Task AFailureAfterThePreludeIsReplacedRestoresThePreviousPair()
    {
        WriteOldPair();
        // The masterlist's ETag cannot be replaced, so the failure comes after the prelude has moved.
        System.IO.File.Delete(MasterlistCache + ".etag");
        Directory.CreateDirectory(Path.Combine(MasterlistCache + ".etag", "blocker"));

        (await RefreshWithNewPair()).Should().Be(MasterlistRefreshResult.Failed);

        var current = Store().Current(Game);
        current.Masterlist.Should().Be(OldMasterlist);
        current.Prelude.Should().Be(OldPrelude);
        System.IO.File.ReadAllText(PreludeCache + ".etag").Should().Be("\"old-p\"");
        Directory.GetFiles(Path.GetDirectoryName(PreludeCache)!, "*", SearchOption.AllDirectories)
            .Should().NotContain(f => f.EndsWith(".tmp") || f.EndsWith(".bak"));
    }

    [Fact]
    public async Task AFailedRestoreDoesNotStopTheOtherFilesFromBeingRestored()
    {
        WriteOldPair();
        var store = new CachingMasterlistStore(NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(_dir), _bundled)
        {
            // The masterlist's ETag move fails (the original error) and so does putting the
            // masterlist's backup back; the prelude, replaced earlier, must still be restored.
            MoveFile = (from, to) =>
            {
                if (to == MasterlistCache + ".etag" && from.EndsWith(".tmp")) throw new IOException("etag move failed");
                if (from == MasterlistCache + ".bak") throw new IOException("restore failed");
                System.IO.File.Move(from, to, overwrite: true);
            },
        };

        (await RefreshWithNewPair(store)).Should().Be(MasterlistRefreshResult.Failed);

        System.IO.File.ReadAllText(PreludeCache).Should().Be(OldPrelude);
        System.IO.File.ReadAllText(PreludeCache + ".etag").Should().Be("\"old-p\"");
        Directory.GetFiles(Path.GetDirectoryName(PreludeCache)!, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task AFailedRestoreDoesNotReplaceTheErrorThatStartedTheRollback()
    {
        WriteOldPair();
        var store = new CachingMasterlistStore(NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(_dir), _bundled)
        {
            // RefreshAsync turns an IOException into Failed but lets this type through, so the
            // exception that escapes shows which error the rollback rethrew.
            MoveFile = (from, to) =>
            {
                if (to == MasterlistCache + ".etag" && from.EndsWith(".tmp")) throw new InvalidOperationException("etag move failed");
                if (from == MasterlistCache + ".bak") throw new IOException("restore failed");
                System.IO.File.Move(from, to, overwrite: true);
            },
        };

        var refresh = () => RefreshWithNewPair(store);

        await refresh.Should().ThrowAsync<InvalidOperationException>().WithMessage("etag move failed");
    }

    [Fact]
    public async Task ABackupLeftByAnEarlierRefreshIsNotRestoredWhereNoFileWas()
    {
        WriteCache(PreludeCache, OldPrelude, AfterLock, "\"old-p\"");
        WriteCache(MasterlistCache + ".bak", OldMasterlist, AfterLock);
        Directory.CreateDirectory(Path.Combine(MasterlistCache + ".etag", "blocker"));

        (await RefreshWithNewPair()).Should().Be(MasterlistRefreshResult.Failed);

        System.IO.File.Exists(MasterlistCache).Should().BeFalse();
        var current = Store().Current(Game);
        current.Masterlist.Should().Be(_bundled.MasterlistText("skyrim"));
        current.Prelude.Should().Be(OldPrelude);
    }

    [Fact]
    public async Task ConcurrentRefreshesDoNotCollideOnSharedPreludeFiles()
    {
        const string skyrimSeMasterlist = "plugins:\n  - name: skyrimse.esp\n";
        const string fallout4Masterlist = "plugins:\n  - name: fallout4.esp\n";
        var skyrimSeCache = Path.Combine(_dir, "loot", "skyrimse", "masterlist.yaml");
        var fallout4Cache = Path.Combine(_dir, "loot", "fallout4", "masterlist.yaml");

        WriteCache(PreludeCache, OldPrelude, AfterLock, "\"old-p\"");
        WriteCache(skyrimSeCache, OldMasterlist, AfterLock, "\"old-se\"");
        WriteCache(fallout4Cache, OldMasterlist, AfterLock, "\"old-fo4\"");

        using var firstBackedUpPrelude = new ManualResetEventSlim(false);
        using var secondEnteredMove = new ManualResetEventSlim(false);
        using var readerStarted = new ManualResetEventSlim(false);
        using var readerFinished = new ManualResetEventSlim(false);
        var moveExceptions = new ConcurrentBag<Exception>();
        var firstMoverThread = 0;

        var store = new CachingMasterlistStore(NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(_dir), _bundled)
        {
            MoveFile = (from, to) =>
            {
                try
                {
                    System.IO.File.Move(from, to, overwrite: true);
                }
                catch (Exception e)
                {
                    moveExceptions.Add(e);
                    throw;
                }

                if (from == PreludeCache && to.EndsWith(".bak", StringComparison.Ordinal)
                    && Interlocked.CompareExchange(ref firstMoverThread, Environment.CurrentManagedThreadId, 0) == 0)
                {
                    firstBackedUpPrelude.Set();
                    readerStarted.Wait(TimeSpan.FromSeconds(5));
                    readerFinished.Wait(TimeSpan.FromMilliseconds(100));
                    secondEnteredMove.Wait(TimeSpan.FromMilliseconds(150));
                }
                else if (Volatile.Read(ref firstMoverThread) is var owner && owner != 0
                         && Environment.CurrentManagedThreadId != owner)
                {
                    secondEnteredMove.Set();
                }
            },
        };

        using var handler = new AsyncFakeHandler(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("prelude")) return Ok(ValidPrelude, "\"new-p\"");
            if (path.Contains("skyrimse")) return Ok(skyrimSeMasterlist, "\"new-se\"");
            if (path.Contains("fallout4")) return Ok(fallout4Masterlist, "\"new-fo4\"");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var skyrimClient = new HttpClient(handler, disposeHandler: false);
        using var falloutClient = new HttpClient(handler, disposeHandler: false);

        var skyrimRefresh = Task.Run(() => store.RefreshAsync(LootGame.SkyrimSE, skyrimClient, CancellationToken.None));
        var falloutRefresh = Task.Run(() => store.RefreshAsync(LootGame.Fallout4, falloutClient, CancellationToken.None));
        var reader = Task.Run(() =>
        {
            firstBackedUpPrelude.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            readerStarted.Set();
            var content = store.Current(LootGame.SkyrimSE);
            readerFinished.Set();
            return content;
        });

        var results = await Task.WhenAll(skyrimRefresh, falloutRefresh);
        var observedDuringSwap = await reader;

        moveExceptions.Should().BeEmpty();
        results.Should().NotContain(MasterlistRefreshResult.Failed);
        observedDuringSwap.Prelude.Should().BeOneOf(OldPrelude, ValidPrelude);

        var skyrimCurrent = store.Current(LootGame.SkyrimSE);
        skyrimCurrent.Masterlist.Should().Be(skyrimSeMasterlist);
        skyrimCurrent.Prelude.Should().Be(ValidPrelude);

        var falloutCurrent = store.Current(LootGame.Fallout4);
        falloutCurrent.Masterlist.Should().Be(fallout4Masterlist);
        falloutCurrent.Prelude.Should().Be(ValidPrelude);

        Directory.GetFiles(Path.GetDirectoryName(PreludeCache)!, "*", SearchOption.AllDirectories)
            .Should().NotContain(f => f.EndsWith(".tmp") || f.EndsWith(".bak"));
    }

    [Fact]
    public async Task CurrentDoesNotObserveMissingPreludeOrTornPairDuringSwap()
    {
        WriteOldPair();

        using var preludeBackedUp = new ManualResetEventSlim(false);
        using var readerStarted = new ManualResetEventSlim(false);
        using var readerFinished = new ManualResetEventSlim(false);

        var store = new CachingMasterlistStore(NexusMods.Paths.FileSystem.Shared.FromUnsanitizedFullPath(_dir), _bundled)
        {
            MoveFile = (from, to) =>
            {
                System.IO.File.Move(from, to, overwrite: true);
                if (from == PreludeCache && to.EndsWith(".bak", StringComparison.Ordinal))
                {
                    preludeBackedUp.Set();
                    readerStarted.Wait(TimeSpan.FromSeconds(5));
                    readerFinished.Wait(TimeSpan.FromMilliseconds(150));
                }
            },
        };

        var refreshTask = Task.Run(() => RefreshWithNewPair(store));
        var readerTask = Task.Run(() =>
        {
            preludeBackedUp.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            readerStarted.Set();
            var content = store.Current(Game);
            readerFinished.Set();
            return content;
        });

        var refreshResult = await refreshTask;
        var observed = await readerTask;

        refreshResult.Should().Be(MasterlistRefreshResult.Updated);
        var validPairs = new[] { (OldMasterlist, OldPrelude), (ValidMasterlist, ValidPrelude) };
        validPairs.Should().Contain((observed.Masterlist, observed.Prelude));
    }

    private static HttpResponseMessage Ok(string body, string etag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        return response;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class AsyncFakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return respond(request);
        }
    }
}
