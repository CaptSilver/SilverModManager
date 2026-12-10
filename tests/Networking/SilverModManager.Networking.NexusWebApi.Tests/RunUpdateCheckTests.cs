using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Net;
using NSubstitute;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.DTOs;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.ModUpdates;
using SilverModManager.Networking.ModUpdates.Mixins;
using SilverModManager.Networking.NexusWebApi.Errors;
using SilverModManager.Networking.NexusWebApi.UpdateFilters;
using SilverModManager.Sdk.NexusModsApi;

namespace SilverModManager.Networking.NexusWebApi.Tests;

/// <summary>
/// Refreshing the pages the update feed flagged: a cancelled refresh must not be committed as a finished one, and a
/// page Nexus no longer serves must not take the other pages down with it.
/// </summary>
public class RunUpdateCheckTests(IServiceProvider serviceProvider)
{
    private static readonly NexusModsGameId Game = NexusModsGameId.From(1704);

    private sealed class OverridingServiceProvider(IServiceProvider inner, IGraphQlClient client) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IGraphQlClient) ? client : inner.GetService(serviceType);
    }

    private static IMod ModFor(ModUid uid)
    {
        // The code generator names the type of IMod.Game after whichever operation it meets first, so take it from the property.
        var gameProperty = typeof(IMod).GetProperty(nameof(IMod.Game))!;
        var domain = Substitute.For([gameProperty.PropertyType], []);
        gameProperty.PropertyType.GetProperty("DomainName")!.GetValue(domain).Returns("skyrimspecialedition");
        var mod = Substitute.For<IMod>();
        mod.Uid.Returns(uid.ToV2Api());
        mod.Name.Returns("A mod");
        gameProperty.GetValue(mod).Returns(domain);
        mod.UpdatedAt.Returns(DateTimeOffset.UnixEpoch);
        return mod;
    }

    private static GraphQlResult<IMod, NotFound> ModFound(ModUid uid) => new(ModFor(uid));
    private static GraphQlResult<IModFile[], NotFound> NoFiles() => new(Array.Empty<IModFile>());
    private static GraphQlResult<T, NotFound> Gone<T>() where T : notnull
        => new(new NotFound { Message = "removed" });

    private async Task<PageMetadataMixin> AddPage(ModUid uid)
    {
        var client = Substitute.For<IGraphQlClient>();
        client.QueryMod(uid.ModId, uid.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(ModFound(uid)));
        client.QueryModFiles(uid.ModId, uid.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(NoFiles()));
        var library = new NexusModsLibrary(new OverridingServiceProvider(serviceProvider, client));
        await library.GetOrAddModPage(uid.ModId, uid.GameId);

        var db = serviceProvider.GetRequiredService<IConnection>().Db;
        return PageMetadataMixin.EnumerateDatabaseEntries(db).Single(p => p.GetModPageId() == uid);
    }

    private static PerFeedCacheUpdaterResult<PageMetadataMixin> OutOfDate(params PageMetadataMixin[] pages)
        => new() { OutOfDateItems = [.. pages] };

    // Adding a page stamps it once already, so a refresh shows as a later stamp.
    private DateTimeOffset StampOf(ModUid uid)
    {
        var db = serviceProvider.GetRequiredService<IConnection>().Db;
        var page = NexusModsModPageMetadata.FindByUid(db, uid).Single();
        return NexusModsModPageMetadata.DataUpdatedAt.Get(page);
    }

    [Fact]
    public async Task CancelledRefresh_Throws_SoTheCallerDoesNotCommitIt()
    {
        var uid = new ModUid(ModId.From(515151), Game);
        var page = await AddPage(uid);
        using var cts = new CancellationTokenSource();

        var client = Substitute.For<IGraphQlClient>();
        client.QueryMod(uid.ModId, uid.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(ModFound(uid)));
        // The cancel lands between the mod query and the file query.
        client.QueryModFiles(uid.ModId, uid.GameId, Arg.Any<CancellationToken>()).Returns<ValueTask<GraphQlResult<IModFile[], NotFound>>>(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        var connection = serviceProvider.GetRequiredService<IConnection>();
        using var tx = connection.BeginTransaction();
        var act = async () => await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, client, OutOfDate(page), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task OutOfDatePageNexusNoLongerServes_IsSkipped_AndTheOtherPagesAreStillRefreshed()
    {
        var gone = new ModUid(ModId.From(515152), Game);
        var kept = new ModUid(ModId.From(515153), Game);
        var gonePage = await AddPage(gone);
        var keptPage = await AddPage(kept);
        var keptBefore = StampOf(kept);
        var goneBefore = StampOf(gone);

        var client = Substitute.For<IGraphQlClient>();
        client.QueryMod(gone.ModId, gone.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(Gone<IMod>()));
        client.QueryModFiles(gone.ModId, gone.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(Gone<IModFile[]>()));
        client.QueryMod(kept.ModId, kept.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(ModFound(kept)));
        client.QueryModFiles(kept.ModId, kept.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(NoFiles()));

        var connection = serviceProvider.GetRequiredService<IConnection>();
        using (var tx = connection.BeginTransaction())
        {
            await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, client, OutOfDate(gonePage, keptPage), CancellationToken.None);
            await tx.Commit();
        }

        StampOf(kept).Should().BeAfter(keptBefore);
        StampOf(gone).Should().Be(goneBefore,"a page that could not be fetched must not be stamped as refreshed");
    }

    [Fact]
    public async Task PageWhoseFilesCannotBeFetched_IsNotStampedAsRefreshed()
    {
        var uid = new ModUid(ModId.From(515154), Game);
        var page = await AddPage(uid);
        var before = StampOf(uid);

        var client = Substitute.For<IGraphQlClient>();
        client.QueryMod(uid.ModId, uid.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(ModFound(uid)));
        client.QueryModFiles(uid.ModId, uid.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(Gone<IModFile[]>()));

        var connection = serviceProvider.GetRequiredService<IConnection>();
        using (var tx = connection.BeginTransaction())
        {
            await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, client, OutOfDate(page), CancellationToken.None);
            await tx.Commit();
        }

        StampOf(uid).Should().Be(before, "the file list was never refreshed, so the page is still due");
    }

    private static HttpResponseMessage Budget(int remaining, DateTimeOffset reset)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("x-rl-hourly-remaining", remaining.ToString());
        response.Headers.TryAddWithoutValidation("x-rl-hourly-reset", reset.ToString("O"));
        return response;
    }

    private static async Task Observe(NexusRateLimiter limiter, FakeTimeProvider time, int remaining)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.nexusmods.com/v1/x");
        using var _ = await limiter.SendAsync(request, (_, _) => Task.FromResult(Budget(remaining, time.GetUtcNow().AddMinutes(30))), CancellationToken.None);
    }

    private static async ValueTask<GraphQlResult<IModFile[], NotFound>> ObserveThenNoFiles(NexusRateLimiter limiter, FakeTimeProvider time)
    {
        await Observe(limiter, time, 1);
        return NoFiles();
    }

    [Fact]
    public async Task LimitedBeforeTheFirstPage_StartsNoPage_AndReportsItStopped()
    {
        var time = new FakeTimeProvider();
        var limiter = new NexusRateLimiter(time, NullLogger<NexusRateLimiter>.Instance);
        await Observe(limiter, time, 3);
        var uid = new ModUid(ModId.From(515161), Game);
        var page = await AddPage(uid);
        var before = StampOf(uid);

        var client = Substitute.For<IGraphQlClient>();
        var connection = serviceProvider.GetRequiredService<IConnection>();
        bool stopped;
        using (var tx = connection.BeginTransaction())
        {
            stopped = await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, client, OutOfDate(page), CancellationToken.None, limiter);
            await tx.Commit();
        }

        stopped.Should().BeTrue();
        await client.DidNotReceiveWithAnyArgs().QueryMod(default, default, default);
        StampOf(uid).Should().Be(before, "an unfetched page stays due for the next check");
    }

    [Fact]
    public async Task LimitHitMidRun_KeepsTheFinishedPages_AndLeavesTheRestDue()
    {
        // Every substitute here completes synchronously, so the first page's whole refresh runs before the second
        // page's task is created, and the second sees the exhausted budget. An asynchronous fake would let both
        // pages pass the check at once and this test would no longer be deterministic.
        var time = new FakeTimeProvider();
        var limiter = new NexusRateLimiter(time, NullLogger<NexusRateLimiter>.Instance);
        var first = new ModUid(ModId.From(515162), Game);
        var second = new ModUid(ModId.From(515163), Game);
        var firstPage = await AddPage(first);
        var secondPage = await AddPage(second);
        var firstBefore = StampOf(first);
        var secondBefore = StampOf(second);

        var client = Substitute.For<IGraphQlClient>();
        client.QueryMod(Arg.Any<ModId>(), Arg.Any<NexusModsGameId>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(ModFound(new ModUid(call.Arg<ModId>(), call.Arg<NexusModsGameId>()))));
        // The answer to the first page's file query is the one that shows the budget is gone.
        client.QueryModFiles(first.ModId, first.GameId, Arg.Any<CancellationToken>()).Returns(_ => ObserveThenNoFiles(limiter, time));
        client.QueryModFiles(second.ModId, second.GameId, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(NoFiles()));

        var connection = serviceProvider.GetRequiredService<IConnection>();
        bool stopped;
        using (var tx = connection.BeginTransaction())
        {
            stopped = await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, client, OutOfDate(firstPage, secondPage), CancellationToken.None, limiter);
            await tx.Commit();
        }

        stopped.Should().BeTrue();
        StampOf(first).Should().BeAfter(firstBefore);
        StampOf(second).Should().Be(secondBefore);
    }

    [Fact]
    public async Task RateLimitExceptionFromAPage_StopsTheRun_InsteadOfFailingTheTransaction()
    {
        var limiter = new NexusRateLimiter(new FakeTimeProvider(), NullLogger<NexusRateLimiter>.Instance);
        var uid = new ModUid(ModId.From(515164), Game);
        var page = await AddPage(uid);

        var client = Substitute.For<IGraphQlClient>();
        client.QueryMod(uid.ModId, uid.GameId, Arg.Any<CancellationToken>())
            .Returns<ValueTask<GraphQlResult<IMod, NotFound>>>(_ => throw new NexusRateLimitedException(TimeSpan.FromSeconds(5)));

        var connection = serviceProvider.GetRequiredService<IConnection>();
        using var tx = connection.BeginTransaction();
        var stopped = await RunUpdateCheck.UpdateModFilesForOutdatedPages(connection.Db, tx, NullLogger.Instance, client, OutOfDate(page), CancellationToken.None, limiter);

        stopped.Should().BeTrue();
    }

    [Fact]
    public async Task RateLimitedFeedRequest_ReturnsARateLimitedResult_InsteadOfThrowing()
    {
        var uid = new ModUid(ModId.From(515165), Game);
        await AddPage(uid);
        var api = Substitute.For<INexusApiClient>();
        api.ModUpdatesAsync(Arg.Any<string>(), Arg.Any<PastTime>(), Arg.Any<CancellationToken>())
            .Returns<Task<Response<ModUpdate[]>>>(_ => throw new NexusRateLimitedException(TimeSpan.FromSeconds(5)));
        var mapping = Substitute.For<IGameDomainToGameIdMappingCache>();
        mapping.GetDomain(Game).Returns(GameDomain.From("skyrimspecialedition"));
        var connection = serviceProvider.GetRequiredService<IConnection>();

        var result = await RunUpdateCheck.CheckForModPagesWhichNeedUpdating(connection.Db, api, mapping, CancellationToken.None);

        result.ResultStatus.Should().Be(CacheUpdaterResultStatus.RateLimited);
    }

    [Fact]
    public void WithResultStatus_KeepsTheItems_AndReplacesTheStatus()
    {
        var original = new PerFeedCacheUpdaterResult<PageMetadataMixin>();

        var copy = original.WithResultStatus(CacheUpdaterResultStatus.RateLimited);

        copy.ResultStatus.Should().Be(CacheUpdaterResultStatus.RateLimited);
        copy.OutOfDateItems.Should().BeSameAs(original.OutOfDateItems);
        original.ResultStatus.Should().Be(CacheUpdaterResultStatus.Ok);
    }

    private ModUpdateService ServiceWith(
        INexusApiClient api, IGraphQlClient graph, NexusRateLimiter limiter, FakeTimeProvider time)
    {
        var mapping = Substitute.For<IGameDomainToGameIdMappingCache>();
        mapping.GetDomain(Game).Returns(GameDomain.From("skyrimspecialedition"));
        var login = Substitute.For<ILoginManager>();
        login.GetIsUserLoggedInAsync(Arg.Any<CancellationToken>()).Returns(true);
        var connection = serviceProvider.GetRequiredService<IConnection>();
        return new ModUpdateService(connection, api, mapping, NullLogger<ModUpdateService>.Instance, graph, time,
            new ModUpdateFilterService(connection), login, limiter);
    }

    // A feed that reports each page as changed far in the future, so every page is flagged out of date.
    private static INexusApiClient FeedFlagging(params ModUid[] uids)
    {
        var api = Substitute.For<INexusApiClient>();
        var updates = uids.Select(uid => new ModUpdate { _ModId = uid.ModId.Value, LatestModActivity = 4102444800 }).ToArray();
        api.ModUpdatesAsync(Arg.Any<string>(), Arg.Any<PastTime>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new Response<ModUpdate[]> { Data = updates, Metadata = new ResponseMetadata(), StatusCode = HttpStatusCode.OK }));
        return api;
    }

    [Fact]
    public async Task Service_CountsItsOwnRequestsAsBackground_SoTheFeedIsRefusedAtTheReserve()
    {
        var time = new FakeTimeProvider();
        var limiter = new NexusRateLimiter(time, NullLogger<NexusRateLimiter>.Instance);
        await Observe(limiter, time, 3);
        var graph = Substitute.For<IGraphQlClient>();
        var api = Substitute.For<INexusApiClient>();
        var sent = 0;
        api.ModUpdatesAsync(Arg.Any<string>(), Arg.Any<PastTime>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                // The real client sends through the limiter; the scope the service opened decides whether it is let through.
                using var _ = await limiter.SendAsync(
                    new HttpRequestMessage(HttpMethod.Get, "https://api.nexusmods.com/v1/feed"),
                    (_, _) => { sent++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); },
                    call.Arg<CancellationToken>());
                return new Response<ModUpdate[]> { Data = [], Metadata = new ResponseMetadata(), StatusCode = HttpStatusCode.OK };
            });
        await AddPage(new ModUid(ModId.From(515170), Game));

        var result = await ServiceWith(api, graph, limiter, time).CheckAndUpdateModPages(CancellationToken.None, notify: false, throttle: false);

        result.ResultStatus.Should().Be(CacheUpdaterResultStatus.RateLimited);
        sent.Should().Be(0, "a foreground request would have been sent");
        await graph.DidNotReceiveWithAnyArgs().QueryMod(default, default, default);
    }

    [Fact]
    public async Task Service_WhenLimitedBeforeTheFanOut_StartsNoPage_AndReportsRateLimited()
    {
        var time = new FakeTimeProvider();
        var limiter = new NexusRateLimiter(time, NullLogger<NexusRateLimiter>.Instance);
        await Observe(limiter, time, 3);
        var uid = new ModUid(ModId.From(515171), Game);
        await AddPage(uid);
        var before = StampOf(uid);
        var graph = Substitute.For<IGraphQlClient>();

        var result = await ServiceWith(FeedFlagging(uid), graph, limiter, time).CheckAndUpdateModPages(CancellationToken.None, notify: false, throttle: false);

        result.ResultStatus.Should().Be(CacheUpdaterResultStatus.RateLimited);
        await graph.DidNotReceiveWithAnyArgs().QueryMod(default, default, default);
        StampOf(uid).Should().Be(before);
    }

    [Fact]
    public async Task Service_WhenTheLimitIsHitMidFanOut_KeepsTheFinishedPage_LeavesTheRestDue_AndReportsRateLimited()
    {
        var time = new FakeTimeProvider();
        var limiter = new NexusRateLimiter(time, NullLogger<NexusRateLimiter>.Instance);
        var first = new ModUid(ModId.From(515172), Game);
        var second = new ModUid(ModId.From(515173), Game);
        await AddPage(first);
        await AddPage(second);
        var firstBefore = StampOf(first);
        var secondBefore = StampOf(second);

        // Synchronous fakes keep the pages in order: the first finishes, and its file answer is what shows the budget is gone.
        var graph = Substitute.For<IGraphQlClient>();
        graph.QueryMod(Arg.Any<ModId>(), Arg.Any<NexusModsGameId>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(ModFound(new ModUid(call.Arg<ModId>(), call.Arg<NexusModsGameId>()))));
        // Pages other tests left in the shared database are refreshed too; only this test's pages report the budget.
        graph.QueryModFiles(Arg.Any<ModId>(), Arg.Any<NexusModsGameId>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(NoFiles()));
        graph.QueryModFiles(first.ModId, first.GameId, Arg.Any<CancellationToken>()).Returns(_ => ObserveThenNoFiles(limiter, time));
        graph.QueryModFiles(second.ModId, second.GameId, Arg.Any<CancellationToken>()).Returns(_ => ObserveThenNoFiles(limiter, time));

        var result = await ServiceWith(FeedFlagging(first, second), graph, limiter, time).CheckAndUpdateModPages(CancellationToken.None, notify: false, throttle: false);

        result.ResultStatus.Should().Be(CacheUpdaterResultStatus.RateLimited);
        var refreshed = new[] { (first, firstBefore), (second, secondBefore) }.Count(p => StampOf(p.Item1) > p.Item2);
        refreshed.Should().Be(1, "the page that finished keeps its stamp and the other stays due");
    }
}
