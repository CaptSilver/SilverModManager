using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using SilverModManager.SingleProcess;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// Construction error handling and concurrent creation for <see cref="SyncFile"/> and <see cref="MultiProcessSharedArray"/>.
/// </summary>
public sealed class SyncFileErrorTests : IDisposable
{
    private readonly string _directory = TestScratch.CreateSocketDirectory();

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact(Timeout = 15_000)]
    public async Task ConstructingSyncFileInMissingDirectory_ThrowsIOExceptionPromptly()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingPath = FileSystem.Shared.FromUnsanitizedFullPath(
            Path.Combine(_directory, "nonexistent-parent", "test.sync"));

        var act = () => Task.Run(() => new SyncFile(NullLogger<SyncFile>.Instance, missingPath), ct)
            .WaitAsync(TimeSpan.FromSeconds(2), ct);

        await act.Should().ThrowAsync<IOException>();
    }

    [Fact(Timeout = 15_000)]
    public async Task ConcurrentSharedArrayCreation_HandlesCreateRace()
    {
        var ct = TestContext.Current.CancellationToken;
        var syncPath = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "race.sync"));
        using var start = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait(ct);
            using var array = new MultiProcessSharedArray(syncPath, itemCount: 8);
            array.Get(0);
        }, ct)).ToArray();

        start.Set();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), ct);
    }
}
