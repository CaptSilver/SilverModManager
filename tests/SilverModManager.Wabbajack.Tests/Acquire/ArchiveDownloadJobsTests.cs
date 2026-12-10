using System.Net;
using DynamicData;
using NSubstitute;
using NSubstitute.Extensions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Wabbajack.Gallery;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.Abstractions.Downloads;
using SilverModManager.Abstractions.Library;
using SilverModManager.Networking.Forums;
using SilverModManager.Networking.Forums.Auth;
using SilverModManager.Networking.Forums.Downloads;
using SilverModManager.Wabbajack.Acquire.Hosts;
using SilverModManager.Networking.HttpDownloader;
using NexusMods.Paths;
using SilverModManager.Sdk.Library;
using SilverModManager.Wabbajack.Acquire;
using SilverModManager.Wabbajack.Format;

namespace SilverModManager.Wabbajack.Tests.Acquire;

/// <summary>The real job factory, with an HTTP client that serves a plain file host and the Wabbajack CDN.</summary>
public class ArchiveDownloadJobsTests(ITestOutputHelper helper) : AcquireTestBase<ArchiveDownloadJobsTests>(helper)
{
    private static readonly byte[] PlainBytes = "served by a plain file host"u8.ToArray();
    private static readonly Uri PlainUrl = new("https://files.test/mods/plain.7z");
    private static readonly Uri SlowUrl = new("https://slow.test/mods/slow.7z");
    private static readonly Uri CdnUrl = new("https://authored-files.wabbajack.org/Some%20Mod-123-1-0.7z_abc");

    private static readonly byte[] ForumBytes = "served by a forum's file host"u8.ToArray();
    private static readonly Uri ForumPage = new("https://www.loverslab.com/files/file/1234-some-mod/?do=download&r=77&csrfKey=secret");

    private readonly CdnFixture _cdn = new();
    private readonly ForumHandler _forum = new(ForumBytes);

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        var client = new HttpClient(new RoutingHandler(PlainBytes, new ForumHandler.Chain(_forum, new CdnHandler(_cdn))));
        return base.AddServices(services)
            .AddSingleton(client)
            // The forum lookup goes through the same fake network instead of the client AddForums builds.
            .AddSingleton(sp => new ForumFilesClient(client, sp.GetRequiredService<ForumOAuth>(), sp.GetRequiredService<IForumCredentials>(),
                TimeProvider.System, NullLogger<ForumFilesClient>.Instance));
    }

    private async Task SignedIn(ForumSite site = ForumSite.LoversLab)
    {
        var cache = ServiceProvider.GetRequiredService<IForumCredentials>().For(site);
        await cache.SetTokenAsync(new OAuthToken("the-token", null, DateTimeOffset.UtcNow + TimeSpan.FromHours(1)), CancellationToken.None);
    }

    private ArchivePlanRow ForumRow(DownloadState state, byte[]? bytes = null)
        => new(Entry(state, Hash64(bytes ?? ForumBytes), (bytes ?? ForumBytes).Length, "mod.7z"), ArchiveState.Automatic, null, null, null);

    private IArchiveDownloadJobs Jobs => ServiceProvider.GetRequiredService<IArchiveDownloadJobs>();

    private static ArchivePlanRow AutomaticRow(DownloadState state) => new(Entry(state), ArchiveState.Automatic, null, null, null);

    [Fact]
    public async Task AnHttpRowIsFetchedFromItsUrlWhichIsAlsoTheDownloadPage()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new HttpState(PlainUrl, [])), destination.Path, CancellationToken.None);
        var file = await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        file.XxHash64Identity().Should().Be(Hash64(PlainBytes));
        var http = job.JobDefinition.Should().BeOfType<TrackedHttpDownloadJob>().Subject;
        http.Uri.Should().Be(PlainUrl);
        http.DownloadPageUri.Should().Be(PlainUrl);
    }

    [Fact]
    public async Task AnHttpRowIsListedUnderTheArchivesNameItsHostAndItsModlist()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new HttpState(new Uri(PlainUrl + "?key=secret"), [])), destination.Path, CancellationToken.None, "Some Modlist");
        await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        var listed = job.JobDefinition.Should().BeAssignableTo<ITrackedDownloadJob>().Subject;
        listed.DisplayName.Should().Be("archive.7z");
        listed.SourceName.Should().Be("files.test");
        listed.PageUri.Should().Be(PlainUrl);
        listed.GroupName.Should().Be("Some Modlist");
        listed.SupportsPausing.Should().BeTrue("the transfer is the base HTTP job, which pauses");
        listed.Transfer.Should().BeNull();
    }

    [Fact]
    public async Task ACdnRowCarriesItsModlistAsTheGroup()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new WabbajackCdnState(CdnUrl)), destination.Path, CancellationToken.None, "Some Modlist");
        await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        job.JobDefinition.Should().BeAssignableTo<ITrackedDownloadJob>().Which.GroupName.Should().Be("Some Modlist");
    }

    [Fact]
    public async Task AHostRowCarriesItsModlistAsTheGroup()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var started = await Jobs.Create(AutomaticRow(new MediaFireState(new Uri("https://www.mediafire.com/file/abc123xyz/Some_Mod.7z/file"))), destination.Path, CancellationToken.None, "Some Modlist");

        started.JobDefinition.Should().BeAssignableTo<ITrackedDownloadJob>().Which.GroupName.Should().Be("Some Modlist");
        var act = async () => await LibraryService.AddDownload(started, UnassignedAcquisition.Instance);
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task AForumRowCarriesItsModlistAsTheGroup()
    {
        await SignedIn();
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(ForumRow(new LoversLabState(null, "mod.7z", 42, false)), destination.Path, CancellationToken.None, "Some Modlist");
        await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        job.JobDefinition.Should().BeAssignableTo<ITrackedDownloadJob>().Which.GroupName.Should().Be("Some Modlist");
    }

    [Fact]
    public async Task ANexusRowCarriesItsModlistAsTheGroup()
    {
        string? seen = "not asked";
        var library = Substitute.ForPartsOf<NexusModsLibrary>(ServiceProvider);
        library.Configure().CreateDownloadJob(default, default, default, default, default, default, Arg.Any<string?>())
            .ReturnsForAnyArgs(call =>
            {
                seen = call.ArgAt<string?>(6);
                return Substitute.For<IJobTask<NexusModsDownloadJob, AbsolutePath>>();
            });
        var jobs = new ArchiveDownloadJobs(ServiceProvider, library, ServiceProvider.GetRequiredService<IGameDomainToGameIdMappingCache>(),
            ServiceProvider.GetRequiredService<ForumFilesClient>(), ServiceProvider.GetRequiredService<UrlDownloaders>());
        await using var destination = TemporaryFileManager.CreateFile();

        await jobs.Create(AutomaticRow(new NexusState("SkyrimSpecialEdition", 1, 2, null, null, null, false)), destination.Path, CancellationToken.None, "Some Modlist");

        seen.Should().Be("Some Modlist");
    }

    [Fact]
    public async Task AGalleryDownloadFromAPlainHostIsListedUnderTheEntrysTitle()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = new ModlistDownloadJobs(ServiceProvider).Create(PlainUrl, "Some Gallery List", destination.Path);
        await job;

        var listed = job.JobDefinition.Should().BeOfType<TrackedHttpDownloadJob>().Subject;
        listed.DisplayName.Should().Be("Some Gallery List");
        listed.Uri.Should().Be(PlainUrl);
    }

    [Fact]
    public async Task AGalleryDownloadFromTheWabbajackCdnIsAJobOfTheCdn()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = new ModlistDownloadJobs(ServiceProvider).Create(CdnUrl, "Some Gallery List", destination.Path);
        await job;

        job.JobDefinition.Should().BeOfType<WabbajackCdnDownloadJob>();
    }

    private static async Task<T> Eventually<T>(Func<T?> probe) where T : class
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < until)
        {
            if (probe() is { } found) return found;
            await Task.Delay(10);
        }
        throw new TimeoutException("The condition did not hold in time");
    }

    private static async Task<DownloadInfo> RowFor(IDownloadsService downloads, IJobTask task)
    {
        using var all = downloads.AllDownloads.AsObservableCache();
        return await Eventually(() => all.Items.SingleOrDefault(d => d.Id == task.Job.Id));
    }

    [Fact]
    public async Task APlainHttpArchiveIsListedAsOneRowThatRunsToCompleted()
    {
        // The page only lists what it saw start, so it has to exist before the job does.
        var downloads = ServiceProvider.GetRequiredService<IDownloadsService>();
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new HttpState(PlainUrl, [])), destination.Path, CancellationToken.None, "Some Modlist");
        var row = await RowFor(downloads, job);
        await job;

        row.Name.Value.Should().Be("archive.7z");
        row.SourceName.Value.Should().Be("files.test");
        row.GroupName.Value.Should().Be("Some Modlist");
        row.DownloadPageUri.Value.Value.Should().Be(PlainUrl);
        row.SupportsPausing.Value.Should().BeTrue();
        await Eventually(() => row.Status.Value == JobStatus.Completed ? row : null);
    }

    [Fact]
    public async Task CancellingAPlainHttpArchiveFromTheDownloadsServiceCancelsItsTransfer()
    {
        var downloads = ServiceProvider.GetRequiredService<IDownloadsService>();
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new HttpState(SlowUrl, [])), destination.Path, CancellationToken.None, "Some Modlist");
        var row = await RowFor(downloads, job);
        await Eventually(() => row.Status.Value == JobStatus.Running ? row : null);

        downloads.CancelDownload(row);

        var act = async () => await job;
        await act.Should().ThrowAsync<OperationCanceledException>();
        job.Job.Status.Should().Be(JobStatus.Cancelled);
        await Eventually(() => row.Status.Value == JobStatus.Cancelled ? row : null);
    }

    [Fact]
    public async Task AnArchiveWithoutAModlistHasNoGroup()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new HttpState(PlainUrl, [])), destination.Path, CancellationToken.None);
        await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        job.JobDefinition.Should().BeAssignableTo<ITrackedDownloadJob>().Which.GroupName.Should().BeNull();
    }

    [Fact]
    public async Task ACdnRowIsFetchedPartByPart()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(AutomaticRow(new WabbajackCdnState(CdnUrl)), destination.Path, CancellationToken.None);
        var file = await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        file.XxHash64Identity().Should().Be(_cdn.FileHash);
        file.FileName.Should().Be(RelativePath.FromUnsanitizedInput(_cdn.OriginalFileName));
    }

    [Fact]
    public async Task ANexusRowForAGameWithoutADomainIsRefusedNamingTheGame()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var act = () => Jobs.Create(AutomaticRow(new NexusState("NotAGame", 1, 2, null, null, null, false)), destination.Path, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NotAGame*");
    }

    [Fact]
    public async Task ASourceThatIsNotDownloadedAutomaticallyIsRefused()
    {
        await using var destination = TemporaryFileManager.CreateFile();

        var act = () => Jobs.Create(AutomaticRow(new ManualState(new Uri("https://example.test/m"), "get it")), destination.Path, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ManualState*");
    }

    [Theory]
    [InlineData("https://www.mediafire.com/file/abc123xyz/Some_Mod.7z/file", typeof(MediaFireDownloadJob))]
    [InlineData("https://www.moddb.com/mods/cool-mod/addons/cool-patch", typeof(ModDbDownloadJob))]
    [InlineData("https://www.moddb.com/downloads/start/123456", typeof(ModDbDownloadJob))]
    [InlineData("https://mega.nz/file/AbCdEf12#AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", typeof(MegaDownloadJob))]
    [InlineData("https://drive.google.com/file/d/1AbCdEfGhIjKlMnOp/view", typeof(GoogleDriveDownloadJob))]
    public async Task AManualRowWhoseAddressAHostCanFetchGetsThatHostsJob(string address, Type job)
    {
        await using var destination = TemporaryFileManager.CreateFile();
        var url = new Uri(address);

        var started = await Jobs.Create(AutomaticRow(new ManualState(url, "get it")), destination.Path, CancellationToken.None);

        started.JobDefinition.Should().BeOfType(job);
        ((HostedDownloadJob)started.JobDefinition).Url.Should().Be(job == typeof(GoogleDriveDownloadJob) ? GoogleDriveDownloadJob.PageFor("1AbCdEfGhIjKlMnOp") : url);
        // The fake network answers none of these hosts, so the job ends in a refusal; wait for it so no job outlives the test.
        var act = async () => await LibraryService.AddDownload(started, UnassignedAcquisition.Instance);
        await act.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoversLabRowIsFetchedFromTheAddressTheFilesApiListsAndKeepsTheQueryOutOfThePage(bool listHasPage)
    {
        await SignedIn();
        await using var destination = TemporaryFileManager.CreateFile();
        var state = new LoversLabState(listHasPage ? ForumPage : null, "mod.7z", 42, false);

        var job = await Jobs.Create(ForumRow(state), destination.Path, CancellationToken.None);
        var file = await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        file.XxHash64Identity().Should().Be(Hash64(ForumBytes));
        file.FileName.Should().Be(RelativePath.FromUnsanitizedInput("mod.7z"));
        job.JobDefinition.Should().BeOfType<ForumDownloadJob>();
        file.AsLibraryItem().TryGetAsDownloadedFile(out var downloaded).Should().BeTrue();
        downloaded.DownloadPageUri.Query.Should().BeEmpty();
        downloaded.DownloadPageUri.Should().Be(listHasPage
            ? new Uri("https://www.loverslab.com/files/file/1234-some-mod/")
            : new Uri("https://files.loverslab.test/get/mod"));
        _forum.ListingRequests.Should().ContainSingle().Which.Authorization.Should().Be("Bearer the-token");
    }

    [Fact]
    public async Task AVectorPlexusRowUsesItsOwnSite()
    {
        await SignedIn(ForumSite.VectorPlexus);
        await using var destination = TemporaryFileManager.CreateFile();

        var job = await Jobs.Create(ForumRow(new VectorPlexusState(null, "mod.7z", 42, false)), destination.Path, CancellationToken.None);
        var file = await LibraryService.AddDownload(job, UnassignedAcquisition.Instance);

        file.XxHash64Identity().Should().Be(Hash64(ForumBytes));
        _forum.ListingRequests.Single().Host.Should().Be("vectorplexus.com");
    }

    [Fact]
    public async Task TheFileRequestCarriesNoAuthorization()
    {
        await SignedIn();
        await using var destination = TemporaryFileManager.CreateFile();

        await LibraryService.AddDownload(await Jobs.Create(ForumRow(new LoversLabState(null, "mod.7z", 42, false)), destination.Path, CancellationToken.None), UnassignedAcquisition.Instance);

        _forum.FileRequests.Should().ContainSingle().Which.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task AFileOfAnotherSizeIsRefusedBeforeAnyByteIsRequested()
    {
        await SignedIn();
        await using var destination = TemporaryFileManager.CreateFile();
        var row = ForumRow(new LoversLabState(null, "mod.7z", 42, false), new byte[ForumBytes.Length + 1]);

        var act = () => Jobs.Create(row, destination.Path, CancellationToken.None);

        await act.Should().ThrowAsync<ForumFileSizeMismatchException>().WithMessage("*different size*");
        _forum.FileRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task AFileTheListingDoesNotNameIsRefusedNamingIt()
    {
        await SignedIn();
        await using var destination = TemporaryFileManager.CreateFile();
        var row = new ArchivePlanRow(Entry(new LoversLabState(null, "gone.7z", 42, false), Hash64(ForumBytes), ForumBytes.Length, "gone.7z"), ArchiveState.Automatic, null, null, null);

        var act = () => Jobs.Create(row, destination.Path, CancellationToken.None);

        await act.Should().ThrowAsync<ForumFileNotListedException>().WithMessage("*`gone.7z`*");
        _forum.FileRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task AFileListedTwiceIsRefusedWithTheReadableMessage()
    {
        await SignedIn();
        _forum.Listing = """{"files":[{"name":"mod.7z","url":"https://files.loverslab.test/get/1","size":29},{"name":"mod.7z","url":"https://files.loverslab.test/get/2","size":29}]}""";
        await using var destination = TemporaryFileManager.CreateFile();

        var act = () => Jobs.Create(ForumRow(new LoversLabState(null, "mod.7z", 42, false)), destination.Path, CancellationToken.None);

        await act.Should().ThrowAsync<ForumFileAmbiguousException>().WithMessage("LoversLab lists `mod.7z` more than once under this file; download it from the page");
    }

    [Fact]
    public async Task AForumAttachmentIsNotDownloadedAutomatically()
    {
        await SignedIn();
        await using var destination = TemporaryFileManager.CreateFile();

        var act = () => Jobs.Create(ForumRow(new LoversLabState(ForumPage, "mod.7z", 42, true)), destination.Path, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*LoversLabState*not downloaded automatically*");
        _forum.ListingRequests.Should().BeEmpty();
    }

    /// <summary>Answers HEAD and GET for files.test with fixed bytes; everything else goes to the CDN handler.</summary>
    private sealed class RoutingHandler(byte[] plain, HttpMessageHandler cdn) : DelegatingHandler(cdn)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Sends a few bytes and then nothing until the request is cancelled.
            if (request.RequestUri!.Host == SlowUrl.Host)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = StallingContent.After(plain.Take(4).ToArray()) });

            if (request.RequestUri!.Host != PlainUrl.Host) return base.SendAsync(request, cancellationToken);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.Method == HttpMethod.Head ? [] : plain),
            };
            response.Content.Headers.ContentLength = plain.Length;
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// The forums' files API and the file host behind it: <c>/api/downloads/files/{id}</c> lists one file at a signed
    /// address, and that address serves the bytes.
    /// </summary>
    private sealed class ForumHandler(byte[] bytes) : HttpMessageHandler
    {
        private readonly object _lock = new();
        private readonly List<Seen> _seen = [];

        public record Seen(Uri Uri, string Host, string? Authorization);

        public string? Listing { get; set; }

        public IReadOnlyList<Seen> ListingRequests => Snapshot().Where(r => r.Uri.AbsolutePath.StartsWith("/api/downloads/files/", StringComparison.Ordinal)).ToArray();

        public IReadOnlyList<Seen> FileRequests => Snapshot().Where(r => r.Host == "files.loverslab.test").ToArray();

        private Seen[] Snapshot()
        {
            lock (_lock) return _seen.ToArray();
        }

        public static bool Owns(Uri uri) => uri.Host is "api.loverslab.com" or "vectorplexus.com" or "files.loverslab.test";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (_lock) _seen.Add(new Seen(uri, uri.Host, request.Headers.Authorization?.ToString()));

            if (uri.AbsolutePath.StartsWith("/api/downloads/files/", StringComparison.Ordinal))
            {
                var listing = Listing ?? $$"""{"files":[{"name":"mod.7z","url":"https://files.loverslab.test/get/mod?key=signed","size":{{bytes.Length}}}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing) });
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(response);
        }

        /// <summary>Sends the forum's hosts to the forum fake and everything else on.</summary>
        public sealed class Chain(ForumHandler forum, HttpMessageHandler next) : DelegatingHandler(next)
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Owns(request.RequestUri!)
                    ? forum.SendForChain(request, cancellationToken)
                    : base.SendAsync(request, cancellationToken);
        }

        private Task<HttpResponseMessage> SendForChain(HttpRequestMessage request, CancellationToken cancellationToken) => SendAsync(request, cancellationToken);
    }
}
