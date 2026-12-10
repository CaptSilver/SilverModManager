using SilverModManager.Sdk.Hashes;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Downloads;
using NexusMods.Hashing.xxHash3;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Paths;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk;
using SilverModManager.Wabbajack.Acquire;
using SilverModManager.Wabbajack.Format;
using NSubstitute;

namespace SilverModManager.Wabbajack.Tests.Acquire;

/// <summary>An <see cref="IOSInterop"/> that records the addresses it is asked to open instead of opening them.</summary>
internal sealed class OpenedUris
{
    private readonly List<Uri> _opened = [];

    public OpenedUris()
    {
        Interop = Substitute.For<IOSInterop>();
        Interop.When(i => i.OpenUri(Arg.Any<Uri>())).Do(call => { lock (_opened) _opened.Add(call.Arg<Uri>()); });
    }

    public IOSInterop Interop { get; }

    public IReadOnlyList<Uri> Opened
    {
        get { lock (_opened) return _opened.ToArray(); }
    }
}

/// <summary>A download that writes its bytes after a short pause and counts how many run at once.</summary>
internal sealed record FakeDownloadJob : IJobDefinitionWithStart<FakeDownloadJob, AbsolutePath>, IDownloadJob
{
    public required AbsolutePath Destination { get; init; }
    public required byte[] Bytes { get; init; }
    public required ConcurrencyGauge Gauge { get; init; }
    public Exception? Failure { get; init; }
    public Task? Gate { get; init; }

    /// <summary>Written to the destination before a failure, like a transfer that dies half way.</summary>
    public byte[]? PartialBytes { get; init; }

    public async ValueTask<AbsolutePath> StartAsync(IJobContext<FakeDownloadJob> context)
    {
        Gauge.Enter();
        try
        {
            await Task.Delay(40, context.CancellationToken);
            if (Gate is not null) await Gate.WaitAsync(context.CancellationToken);
            if (Failure is not null)
            {
                if (PartialBytes is not null) await Destination.WriteAllBytesAsync(PartialBytes);
                throw Failure;
            }
            await Destination.WriteAllBytesAsync(Bytes);
            return Destination;
        }
        finally
        {
            Gauge.Exit();
        }
    }

    public ValueTask AddMetadata(ITransaction transaction, LibraryFile.New libraryFile) => ValueTask.CompletedTask;
}

internal sealed class ConcurrencyGauge
{
    private int _current;
    private int _peak;

    public int Peak => _peak;

    public int Current => Volatile.Read(ref _current);

    public void Enter()
    {
        var now = Interlocked.Increment(ref _current);
        int seen;
        while (now > (seen = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, now, seen) != seen) { }
    }

    public void Exit() => Interlocked.Decrement(ref _current);
}

/// <summary>Hands out <see cref="FakeDownloadJob"/>s whose content (or failure) the test chooses per archive hash.</summary>
internal sealed class FakeDownloadJobs(IServiceProvider provider) : IArchiveDownloadJobs
{
    public ConcurrencyGauge Gauge { get; } = new();
    public Dictionary<FileIdentity, byte[]> Content { get; } = new();
    public Dictionary<FileIdentity, Exception> Failures { get; } = new();
    public Dictionary<FileIdentity, byte[]> Partials { get; } = new();
    public List<ArchiveState> Requested { get; } = [];
    public List<AbsolutePath> Destinations { get; } = [];
    public List<string?> GroupNames { get; } = [];

    /// <summary>When set, every download waits for this task to complete before writing its bytes.</summary>
    public Task? Gate { get; set; }

    public Task<IJobTask<IDownloadJob, AbsolutePath>> Create(ArchivePlanRow row, AbsolutePath destination, CancellationToken cancellationToken, string? groupName = null)
    {
        lock (Requested) Requested.Add(row.State);
        lock (Destinations) Destinations.Add(destination);
        lock (GroupNames) GroupNames.Add(groupName);
        var job = new FakeDownloadJob
        {
            Destination = destination,
            Bytes = Content.GetValueOrDefault(row.Archive.XxHash64, [1, 2, 3]),
            Gauge = Gauge,
            Failure = Failures.GetValueOrDefault(row.Archive.XxHash64),
            PartialBytes = Partials.GetValueOrDefault(row.Archive.XxHash64),
            Gate = Gate,
        };
        IJobTask<IDownloadJob, AbsolutePath> task = provider.GetRequiredService<IJobMonitor>().Begin<FakeDownloadJob, AbsolutePath>(job);
        return Task.FromResult(task);
    }
}
