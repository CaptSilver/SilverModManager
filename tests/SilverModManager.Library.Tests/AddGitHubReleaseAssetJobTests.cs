using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Backend;
using SilverModManager.Library.Tests.DownloadsService;
using SilverModManager.Library.Tests.DownloadsService.Helpers;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.GitHub;
using SilverModManager.Networking.GitHub.DTOs;
using NexusMods.Paths;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;
using System.Net.Http.Headers;
using Xunit;

namespace SilverModManager.Library.Tests;

public partial class AddGitHubReleaseAssetJobTests(IServiceProvider serviceProvider, IConnection connection, TemporaryFileManager temporaryFileManager, Library.DownloadsService downloads)
{
    private const string AssetName = "tool-linux-amd64.tar.gz";
    // Each test gets its own bytes: the library keeps one file per set of bytes, and the tests share a database, so a
    // payload common to them would carry one test's release record into the next.
    private readonly byte[] Payload = Guid.NewGuid().ToByteArray().Concat(Enumerable.Range(0, 4000).Select(i => (byte)(i * 13 + 5))).ToArray();
    private Sha256Value PayloadDigest => Sha256Value.From(SHA256.HashData(Payload));
    private static readonly Sha256Value OtherDigest = Sha256Value.From(SHA256.HashData("other"u8));

    internal sealed class PayloadHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(response);
        }
    }

    internal sealed class StubApi(Release? release) : IGitHubApi
    {
        public AuthenticationHeaderValue? AuthenticationHeader { get; set; }
        public string? Requested { get; private set; }

        public ValueTask<Release[]?> FetchReleases(string organization, string repository, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> ValidateToken(string token, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<ulong?> FetchRepositoryId(string organization, string repository, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<Release?> FetchLatestRelease(string organization, string repository, IComparer<Release>? comparer = null, CancellationToken cancellationToken = default)
        {
            Requested = $"highest tag {organization}/{repository}";
            return ValueTask.FromResult(release);
        }

        public ValueTask<Release?> FetchMarkedLatestRelease(string organization, string repository, CancellationToken cancellationToken = default)
        {
            Requested = $"latest {organization}/{repository}";
            return ValueTask.FromResult(release);
        }

        public ValueTask<Release?> FetchReleaseByTag(string organization, string repository, string tag, CancellationToken cancellationToken = default)
        {
            Requested = $"tag {organization}/{repository} {tag}";
            return ValueTask.FromResult(release);
        }

        public ValueTask<Release?> FetchLatestReleaseById(long repositoryId, CancellationToken cancellationToken = default)
        {
            Requested = $"latest #{repositoryId}";
            return ValueTask.FromResult(release);
        }

        public ValueTask<Release?> FetchReleaseByTagById(long repositoryId, string tag, CancellationToken cancellationToken = default)
        {
            Requested = $"tag #{repositoryId} {tag}";
            return ValueTask.FromResult(release);
        }
    }

    private Release ReleaseWith(string tag, string? assetDigest)
    {
        var asset = new Asset(
            Url: "u", Id: 1, Name: AssetName, ContentType: "application/gzip", State: "uploaded", Size: Payload.Length,
            DownloadCount: 0, CreatedAt: default, UpdatedAt: default,
            BrowserDownloadUrl: "https://example.invalid/" + AssetName, Digest: assetDigest
        );
        var debug = asset with { Name = "tool-debug.zip", BrowserDownloadUrl = "https://example.invalid/tool-debug.zip" };
        return new Release("u", "u", "https://github.com/o/r/releases/tag/" + tag, 1, tag, "main", tag, false, false, default, default, [debug, asset], "u", "u", "");
    }

    private IJobTask<AddGitHubReleaseAssetJob, GitHubReleaseLibraryFile.ReadOnly> Run(
        StubApi api,
        GitHubRepositoryRef repository,
        string? tag,
        Sha256Value? expected)
    {
        return AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            repository, tag, suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux", expected
        );
    }

    private static string Digest(Sha256Value value) => "sha256:" + value;

    private async Task<int> TemporaryEntryCount()
    {
        // Entries that sit next to a fresh temporary folder, i.e. everything the manager currently holds.
        var probe = temporaryFileManager.CreateFolder();
        var root = probe.Path.Parent.ToString();
        await probe.DisposeAsync();
        return Directory.GetFileSystemEntries(root).Length;
    }

    // Other tests in this class add the same asset to the shared database, so compare counts, not presence.
    private int LibraryCopiesOfThePayload() => LibraryFile.All(connection.Db).Count(file => file.FileName == AssetName);

    [Fact]
    public async Task AMatchingPinnedDigestAddsTheFileAndRecordsTheRelease()
    {
        var api = new StubApi(ReleaseWith("v1.2.3", Digest(PayloadDigest)));

        var result = await Run(api, GitHubRepositoryRef.FromId(540883721), "v1.2.3", PayloadDigest);

        api.Requested.Should().Be("tag #540883721 v1.2.3");
        result.Tag.Should().Be("v1.2.3");
        result.AssetName.Should().Be(AssetName);
        result.PinnedSha256.Should().Be(PayloadDigest);
        result.RepositoryId.Value.Should().Be(540883721UL);
        result.Organization.HasValue.Should().BeFalse();
        result.AsLibraryFile().FileName.Should().Be(AssetName);
        result.AsLibraryFile().Sha256.Value.Should().Be(PayloadDigest);
    }

    [Fact]
    public async Task AMismatchingPinnedDigestFailsAndLeavesNothingBehind()
    {
        var api = new StubApi(ReleaseWith("v1", assetDigest: null));
        var before = await TemporaryEntryCount();
        var copiesBefore = LibraryCopiesOfThePayload();

        var act = async () => await Run(api, GitHubRepositoryRef.FromName("o", "r"), "v1", OtherDigest);

        var failure = await act.Should().ThrowAsync<ReleaseAssetIntegrityException>();
        failure.Which.Message.Should().Contain(OtherDigest.ToString()).And.Contain(PayloadDigest.ToString()).And.Contain(AssetName);
        LibraryCopiesOfThePayload().Should().Be(copiesBefore);
        (await TemporaryEntryCount()).Should().Be(before);
    }

    [Fact]
    public async Task WithoutAPinTheComputedDigestBecomesThePin()
    {
        var api = new StubApi(ReleaseWith("v2", Digest(PayloadDigest)));

        var result = await Run(api, GitHubRepositoryRef.FromName("o", "r"), tag: null, expected: null);

        api.Requested.Should().Be("latest o/r", "by name, latest means the release GitHub marks as latest, as it does by id");
        result.Tag.Should().Be("v2", "the resolved tag is recorded, not the request for the latest one");
        result.PinnedSha256.Should().Be(PayloadDigest);
        result.Organization.Value.Should().Be("o");
        result.Repository.Value.Should().Be("r");
        result.RepositoryId.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task AnAssetDigestThatDisagreesWithTheBytesFailsEvenWithoutAPin()
    {
        var api = new StubApi(ReleaseWith("v3", Digest(OtherDigest)));
        var copiesBefore = LibraryCopiesOfThePayload();

        var act = async () => await Run(api, GitHubRepositoryRef.FromId(1), tag: null, expected: null);

        await act.Should().ThrowAsync<ReleaseAssetIntegrityException>();
        api.Requested.Should().Be("latest #1");
        LibraryCopiesOfThePayload().Should().Be(copiesBefore);
    }

    [Fact]
    public async Task AnAssetWithoutADigestIsPinnedOnFirstUseAndSaysSo()
    {
        var api = new StubApi(ReleaseWith("v6", assetDigest: null));

        var result = await Run(api, GitHubRepositoryRef.FromName("o", "r"), tag: null, expected: null);

        result.PinnedSha256.Should().Be(PayloadDigest, "the first download decides what later ones are checked against");
        result.DigestAdvertised.Value.Should().BeFalse("GitHub vouched for nothing, so the row must not claim it did");
    }

    [Fact]
    public async Task AnAssetWithAnAdvertisedDigestSaysGitHubVouchedForIt()
    {
        var api = new StubApi(ReleaseWith("v7", Digest(PayloadDigest)));

        var result = await Run(api, GitHubRepositoryRef.FromName("o", "r"), tag: null, expected: null);

        result.DigestAdvertised.Value.Should().BeTrue();
    }

    private IJobTask<AddGitHubReleaseAssetJob, GitHubReleaseLibraryFile.ReadOnly> RunWithSidecar(StubApi api, Sha256Value? listed)
    {
        IReadOnlyDictionary<string, Sha256Value> sums = listed is { } value
            ? new Dictionary<string, Sha256Value> { [AssetName] = value }
            : new Dictionary<string, Sha256Value>();
        return AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromName("o", "r"), tag: null, suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux",
            expectedSha256: null, sidecar: sums
        );
    }

    [Fact]
    public async Task ASidecarMismatchAddsNothing()
    {
        var api = new StubApi(ReleaseWith("v8", assetDigest: null));
        var copiesBefore = LibraryCopiesOfThePayload();

        var act = async () => await RunWithSidecar(api, OtherDigest);

        var failure = await act.Should().ThrowAsync<ReleaseAssetIntegrityException>();
        failure.Which.Message.Should().Contain(OtherDigest.ToString()).And.Contain(PayloadDigest.ToString());
        LibraryCopiesOfThePayload().Should().Be(copiesBefore);
    }

    [Fact]
    public async Task AMatchingSidecarStillLeavesTheRowAsPinnedOnFirstUse()
    {
        // The checksum file comes from the same uploader as the asset, so it catches a corrupt transfer and nothing more.
        var api = new StubApi(ReleaseWith("v9", assetDigest: null));

        var result = await RunWithSidecar(api, PayloadDigest);

        result.PinnedSha256.Should().Be(PayloadDigest);
        result.DigestAdvertised.Value.Should().BeFalse();
    }

    [Fact]
    public async Task ASidecarThatDoesNotListTheAssetChangesNothing()
    {
        var api = new StubApi(ReleaseWith("v10", assetDigest: null));

        var result = await RunWithSidecar(api, listed: null);

        result.PinnedSha256.Should().Be(PayloadDigest);
    }

    [Fact]
    public async Task AKnownRepositoryIdIsRecordedBesideTheName()
    {
        var api = new StubApi(ReleaseWith("v11", Digest(PayloadDigest)));

        var result = await AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromName("o", "r"), tag: null, suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux",
            expectedSha256: null, knownRepositoryId: 42UL
        );

        result.Organization.Value.Should().Be("o");
        result.Repository.Value.Should().Be("r");
        result.RepositoryId.Value.Should().Be(42UL, "an update check addresses the repository by id, which survives a rename");
    }

    [Fact]
    public async Task AKnownRepositoryIdFetchesTheReleaseByIdNotByName()
    {
        // The name can change hands after a rename or a delete; the id the update check used cannot.
        var api = new StubApi(ReleaseWith("v11", Digest(PayloadDigest)));

        await AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromName("o", "r"), tag: "v11", suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux",
            expectedSha256: null, knownRepositoryId: 42UL
        );

        api.Requested.Should().Be("tag #42 v11");
    }

    [Fact]
    public async Task AReleaseWithoutAMatchingAssetFails()
    {
        var api = new StubApi(ReleaseWith("v4", null));

        var act = async () => await AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromId(1), "v4", suffix: ".7z", acquisition: UnassignedAcquisition.Instance, nameHint: null, expectedSha256: null
        );

        await act.Should().ThrowAsync<ReleaseAssetIntegrityException>().WithMessage("*.7z*");
    }

    [Fact]
    public async Task AMissingReleaseFails()
    {
        var api = new StubApi(release: null);
        var act = async () => await Run(api, GitHubRepositoryRef.FromId(1), "gone", expected: null);
        await act.Should().ThrowAsync<ReleaseAssetIntegrityException>().WithMessage("*gone*");
    }

    [Fact]
    public async Task CancellingWhileFetchingTheReleaseEndsCancelled()
    {
        var handler = new BlockingHandler();
        var api = new GitHubApi(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitHubApi>.Instance, new HttpClient(handler), new SilverModManager.Abstractions.Secrets.InMemorySecretStore());

        var task = AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromName("o", "r"), "v1", suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux", expectedSha256: null
        );
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        serviceProvider.GetRequiredService<IJobMonitor>().Cancel(task);

        async Task Finished() => await task;
        await FluentActions.Awaiting(() => Finished().WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().ThrowAsync<OperationCanceledException>();
        task.Job.Status.Should().Be(JobStatus.Cancelled);
    }

    [Fact]
    public async Task ServerErrorWhileFetchingTheReleaseReportsGitHubUnreachableInsteadOfNoReleaseFound()
    {
        var handler = new StatusHandler(HttpStatusCode.ServiceUnavailable);
        var api = new GitHubApi(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitHubApi>.Instance, new HttpClient(handler), new SilverModManager.Abstractions.Secrets.InMemorySecretStore());

        var task = AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromName("o", "r"), "v1", suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux", expectedSha256: null
        );

        var thrown = await FluentActions.Awaiting(async () => await task)
            .Should().ThrowAsync<SilverModManager.Sdk.Errors.UserFacingException>();
        thrown.Which.Should().NotBeOfType<ReleaseAssetIntegrityException>();
        thrown.Which.Message.Should().NotContain("No release");
        thrown.Which.Message.Should().Contain("GitHub").And.Contain("503");
        task.Job.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public async Task HttpTimeoutWhileFetchingTheReleaseFailsInsteadOfCancellingOrSayingNoReleaseFound()
    {
        var handler = new TimeoutHandler();
        var api = new GitHubApi(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitHubApi>.Instance, new HttpClient(handler), new SilverModManager.Abstractions.Secrets.InMemorySecretStore());

        var task = AddGitHubReleaseAssetJob.Create(
            serviceProvider, api, new HttpClient(new PayloadHandler(Payload)),
            GitHubRepositoryRef.FromName("o", "r"), "v1", suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux", expectedSha256: null
        );

        var thrown = await FluentActions.Awaiting(async () => await task)
            .Should().ThrowAsync<GitHubUnavailableException>();
        thrown.Which.Message.Should().Contain("GitHub").And.Contain("timed out");
        task.Job.Status.Should().Be(JobStatus.Failed);
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request });
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()));
    }

    [Fact]
    public async Task CancellingTheJobStopsTheDownloadAndAddsNothing()
    {
        var handler = new BlockingHandler();
        var copiesBefore = LibraryCopiesOfThePayload();

        var task = AddGitHubReleaseAssetJob.Create(
            serviceProvider, new StubApi(ReleaseWith("v5", null)), new HttpClient(handler),
            GitHubRepositoryRef.FromId(1), "v5", suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux", expectedSha256: null
        );
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        serviceProvider.GetRequiredService<IJobMonitor>().Cancel(task);

        async Task Finished() => await task;
        var act = () => Finished().WaitAsync(TimeSpan.FromSeconds(30));
        await act.Should().ThrowAsync<OperationCanceledException>();
        LibraryCopiesOfThePayload().Should().Be(copiesBefore);
    }

    private IJobTask<AddGitHubReleaseAssetJob, GitHubReleaseLibraryFile.ReadOnly> RunWith(HttpMessageHandler handler, Sha256Value? expected)
        => AddGitHubReleaseAssetJob.Create(
            serviceProvider, new StubApi(ReleaseWith("v1", assetDigest: null)), new HttpClient(handler),
            GitHubRepositoryRef.FromName("o", "r"), "v1", suffix: ".tar.gz", acquisition: UnassignedAcquisition.Instance, nameHint: "linux", expected);

    [Fact]
    public async Task ADownloadIsListedOnceWithItsNameSourceAndPageAndShowsProgressUntilItCompletes()
    {
        var handler = new GatedPayloadHandler(Payload, 1000);
        var task = RunWith(handler, null);

        var row = await DownloadRows.RowFor(downloads, task);
        row.ShouldDescribe("o/r linux", "GitHub", new Uri("https://github.com/o/r"));
        await row.ShouldShowTheFirstPart(handler, Payload.Length);

        handler.Release();
        await task;

        await DownloadRows.Eventually(() => row.Status.Value == JobStatus.Completed);
        DownloadRows.RowsFor(downloads, task).Should().Be(1);
    }

    [Fact]
    public async Task AHashMismatchAfterTheTransferShowsAFailedRowWithTheReason()
    {
        var handler = new GatedPayloadHandler(Payload, 1000);
        var task = RunWith(handler, OtherDigest);
        var row = await DownloadRows.RowFor(downloads, task);
        await row.ShouldShowTheFirstPart(handler, Payload.Length);

        handler.Release();
        var act = async () => await task;
        await act.Should().ThrowAsync<ReleaseAssetIntegrityException>();

        await DownloadRows.Eventually(() => row.Status.Value == JobStatus.Failed);
        await DownloadRows.Eventually(() => row.FailureReason.Value is not null);
        row.FailureReason.Value.Should().Contain("SHA-256 mismatch");
        DownloadRows.RowsFor(downloads, task).Should().Be(1);
    }

    [Fact]
    public async Task CancellingFromTheDownloadsServiceCancelsTheJobAndItsTransfer()
    {
        var handler = new GatedPayloadHandler(Payload, 1000);
        var task = RunWith(handler, null);
        var row = await DownloadRows.RowFor(downloads, task);
        await row.ShouldShowTheFirstPart(handler, Payload.Length);

        downloads.CancelDownload(row);

        var act = async () => await task;
        await act.Should().ThrowAsync<OperationCanceledException>();
        task.Job.Status.Should().Be(JobStatus.Cancelled);
        await DownloadRows.Eventually(() => handler.WasCancelled);
    }

    public class Startup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            DIHelpers.ConfigureServices(services);
            services
                .AddLibraryModels()
                .AddOSInterop()
                .AddFileExtractors();
        }
    }
}
