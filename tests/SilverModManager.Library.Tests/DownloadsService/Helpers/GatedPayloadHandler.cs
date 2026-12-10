using System.Net;
using System.Net.Http.Headers;

namespace SilverModManager.Library.Tests.DownloadsService.Helpers;

/// <summary>
/// Serves a body in two parts and holds each back until the test lets it through, so a job can be looked at before
/// its first byte and part-way through. The page only sees progress events that arrive after its row subscribed, so a
/// test sends the first part once it has found the row. <see cref="WasCancelled"/> says whether a read was abandoned by a cancel.
/// </summary>
internal sealed class GatedPayloadHandler(byte[] body, int firstBytes, string mediaType = "application/octet-stream") : HttpMessageHandler
{
    private readonly byte[] _payload = body;
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _cancelled;

    public int FirstPart { get; } = firstBytes;

    /// <summary>Set when the body is waiting for <see cref="Release"/> with the first part already read.</summary>
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool WasCancelled => Volatile.Read(ref _cancelled) != 0;

    /// <summary>Lets the first part through.</summary>
    public void SendFirstPart() => _first.TrySetResult();

    /// <summary>Lets the rest through.</summary>
    public void Release() => _release.TrySetResult();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = new StreamContent(new GatedStream(this));
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        content.Headers.ContentLength = _payload.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
    }

    private sealed class GatedStream(GatedPayloadHandler owner) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == 0 || _position == owner.FirstPart)
            {
                var gate = _position == 0 ? owner._first : owner._release;
                if (_position != 0) owner.Waiting.TrySetResult();
                try
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref owner._cancelled, 1);
                    throw;
                }
            }

            var limit = _position < owner.FirstPart ? owner.FirstPart : owner._payload.Length;
            var count = Math.Min(buffer.Length, limit - _position);
            if (count <= 0) return 0;
            owner._payload.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
