using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Networking.HttpDownloader.Tests;

public class HttpDownloadJobStatusAndHeadTests(IServiceProvider serviceProvider)
{
    private static readonly Uri FileUri = new("http://files.test/archive.7z");

    private readonly TemporaryFileManager _temporaryFileManager = serviceProvider.GetRequiredService<TemporaryFileManager>();
    private readonly IJobMonitor _monitor = serviceProvider.GetRequiredService<IJobMonitor>();

    private static HttpDownloadJob MakeJob(HttpClient client, AbsolutePath destination) => new()
    {
        Client = client,
        Logger = NullLogger.Instance,
        Uri = FileUri,
        DownloadPageUri = FileUri,
        Destination = destination,
    };

    [Fact(Timeout = 60000)]
    public async Task Head200ThenGet404_DoesNotRetryAndMakesTwoRequests()
    {
        var handler = new ScriptedHandler(request =>
            request.Method == HttpMethod.Head
                ? new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent([]) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        using var client = new HttpClient(handler);
        await using var destination = _temporaryFileManager.CreateFile();

        var task = _monitor.Begin<HttpDownloadJob, AbsolutePath>(MakeJob(client, destination.Path));
        var thrown = await FluentActions.Awaiting(async () => await task).Should().ThrowAsync<HttpRequestException>();

        thrown.Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
        handler.Methods.Should().Equal(HttpMethod.Head, HttpMethod.Get);
    }

    [Fact(Timeout = 60000)]
    public async Task Head404_DoesNotRetryAndMakesOneRequest()
    {
        var handler = new ScriptedHandler(request => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        using var client = new HttpClient(handler);
        await using var destination = _temporaryFileManager.CreateFile();

        var task = _monitor.Begin<HttpDownloadJob, AbsolutePath>(MakeJob(client, destination.Path));
        var thrown = await FluentActions.Awaiting(async () => await task).Should().ThrowAsync<HttpRequestException>();

        thrown.Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
        handler.Methods.Should().Equal(HttpMethod.Head);
    }

    [Fact(Timeout = 60000)]
    public async Task Head403_DoesNotRetryAndMakesOneRequest()
    {
        var handler = new ScriptedHandler(request => new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request });
        using var client = new HttpClient(handler);
        await using var destination = _temporaryFileManager.CreateFile();

        var task = _monitor.Begin<HttpDownloadJob, AbsolutePath>(MakeJob(client, destination.Path));
        var thrown = await FluentActions.Awaiting(async () => await task).Should().ThrowAsync<HttpRequestException>();

        thrown.Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        handler.Methods.Should().Equal(HttpMethod.Head);
    }

    [Fact(Timeout = 60000)]
    public async Task Get503ThroughSharedClient_DoesNotStackJobRetriesOnTopOfClientRetries()
    {
        var handler = new ScriptedHandler(request =>
            request.Method == HttpMethod.Head
                ? new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent([]) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
        using var client = Services.BuildClient(handler, TimeSpan.FromMilliseconds(1));
        await using var destination = _temporaryFileManager.CreateFile();

        var task = _monitor.Begin<HttpDownloadJob, AbsolutePath>(MakeJob(client, destination.Path));
        var thrown = await FluentActions.Awaiting(async () => await task).Should().ThrowAsync<HttpRequestException>();

        thrown.Which.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        handler.Methods.Count(m => m == HttpMethod.Head).Should().Be(1);
        handler.Methods.Count(m => m == HttpMethod.Get).Should().Be(4, "shared client retries 503 three times and the job must not multiply those retries");
    }

    [Theory(Timeout = 60000)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task HeadUnsupported_FallsBackToGetAndDownloadsTheFile(HttpStatusCode headStatus)
    {
        var payload = "hello downloaded bytes"u8.ToArray();
        var handler = new ScriptedHandler(request =>
        {
            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(headStatus) { RequestMessage = request };

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(payload),
            };
            response.Content.Headers.ContentLength = payload.Length;
            return response;
        });
        using var client = new HttpClient(handler);
        await using var destination = _temporaryFileManager.CreateFile();

        await _monitor.Begin<HttpDownloadJob, AbsolutePath>(MakeJob(client, destination.Path));

        File.ReadAllBytes(destination.Path.ToString()).Should().Equal(payload);
        handler.Methods.Should().Equal(HttpMethod.Head, HttpMethod.Get);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        private readonly List<HttpMethod> _methods = [];

        public IReadOnlyList<HttpMethod> Methods
        {
            get { lock (_methods) return _methods.ToArray(); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_methods) _methods.Add(request.Method);
            return Task.FromResult(reply(request));
        }
    }
}
