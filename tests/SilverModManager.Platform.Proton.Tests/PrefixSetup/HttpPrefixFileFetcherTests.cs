using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NexusMods.Paths;
using SilverModManager.Platform.Proton.PrefixSetup;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.IO;

namespace SilverModManager.Platform.Proton.Tests.PrefixSetup;

public class HttpPrefixFileFetcherTests
{
    private readonly InMemoryFileSystem _fs = new(OSInformation.FakeUnix);

    private AbsolutePath Destination => _fs.GetKnownPath(KnownPath.TempDirectory).Combine("cache/file.part");

    [Fact]
    public async Task Fetch_SavesTheResponseBody()
    {
        var fetcher = new HttpPrefixFileFetcher(new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }))));

        await fetcher.Fetch("https://example.invalid/file", Destination, CancellationToken.None);

        (await Destination.ReadAllBytesAsync()).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Fetch_AnHttpErrorIsAnIOException()
    {
        var fetcher = new HttpPrefixFileFetcher(new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));

        var act = () => fetcher.Fetch("https://example.invalid/file", Destination, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage("*https://example.invalid/file*");
    }

    [Fact]
    public async Task Fetch_ATimeoutIsAnIOExceptionNotACancellation()
    {
        // HttpClient reports its own timeout as a TaskCanceledException; passed on, the runner would read it
        // as the user cancelling the setup instead of a failed download.
        var fetcher = new HttpPrefixFileFetcher(new HttpClient(new Handler((_, _) => throw new TaskCanceledException("timed out", new TimeoutException()))));

        var act = () => fetcher.Fetch("https://example.invalid/file", Destination, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage("*timed out*");
    }

    [Fact]
    public async Task Fetch_TheCallersCancellationStaysACancellation()
    {
        using var cts = new CancellationTokenSource();
        var fetcher = new HttpPrefixFileFetcher(new HttpClient(new Handler((_, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("unreachable");
        })));

        var act = () => fetcher.Fetch("https://example.invalid/file", Destination, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Fetch_AStalledResponseBodyThrowsIOException()
    {
        var clock = new FakeTimeProvider();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetcher = new HttpPrefixFileFetcher(
            new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream([], stalled)),
            }))),
            clock);

        var fetchTask = fetcher.Fetch("https://example.invalid/file", Destination, TestContext.Current.CancellationToken);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        clock.Advance(IdleReads.DefaultTimeout - TimeSpan.FromSeconds(1));
        fetchTask.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));

        var act = () => fetchTask;
        var thrown = await act.Should().ThrowAsync<IOException>();
        thrown.Which.InnerException.Should().BeOfType<DownloadStalledException>();
        thrown.Which.Message.Should().Contain("https://example.invalid/file").And.Contain("example.invalid");
    }

    [Fact]
    public async Task Fetch_AStreamThatStallsAfterPartialDataThrowsIOException()
    {
        var clock = new FakeTimeProvider();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetcher = new HttpPrefixFileFetcher(
            new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream([1, 2, 3], stalled)),
            }))),
            clock);

        var fetchTask = fetcher.Fetch("https://example.invalid/file", Destination, TestContext.Current.CancellationToken);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        clock.Advance(IdleReads.DefaultTimeout - TimeSpan.FromSeconds(1));
        fetchTask.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));

        var act = () => fetchTask;
        var thrown = await act.Should().ThrowAsync<IOException>();
        thrown.Which.InnerException.Should().BeOfType<DownloadStalledException>();
    }

    [Fact]
    public async Task Fetch_CallersCancellationDuringStallStaysACancellation()
    {
        var clock = new FakeTimeProvider();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var fetcher = new HttpPrefixFileFetcher(
            new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream([], stalled)),
            }))),
            clock);

        var fetchTask = fetcher.Fetch("https://example.invalid/file", Destination, cts.Token);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        cts.Cancel();

        var act = () => fetchTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class StallingStream(byte[] prefix, TaskCompletionSource stalled) : Stream
    {
        private bool _sentPrefix;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentPrefix && prefix.Length > 0)
            {
                _sentPrefix = true;
                var count = Math.Min(buffer.Length, prefix.Length);
                prefix.AsMemory(0, count).CopyTo(buffer);
                return count;
            }

            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
