using DynamicData;
using FluentAssertions;
using SilverModManager.Abstractions.Downloads;
using NexusMods.Paths;
using SilverModManager.Sdk.Jobs;

namespace SilverModManager.Library.Tests.DownloadsService.Helpers;

/// <summary>What the tests of a source's download jobs check about the row the Downloads page shows for one.</summary>
internal static class DownloadRows
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static async Task<T> Eventually<T>(Func<T?> probe) where T : class
    {
        var until = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < until)
        {
            if (probe() is { } found) return found;
            await Task.Delay(10);
        }
        throw new TimeoutException("The condition did not hold in time");
    }

    public static async Task Eventually(Func<bool> probe)
    {
        var until = DateTime.UtcNow + Timeout;
        while (!probe())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition did not hold in time");
            await Task.Delay(10);
        }
    }

    /// <summary>The one row listed for the job; a second row for the same job fails the lookup.</summary>
    public static async Task<DownloadInfo> RowFor(Library.DownloadsService service, IJobTask task)
    {
        using var all = service.AllDownloads.AsObservableCache();
        return await Eventually(() => all.Items.SingleOrDefault(d => d.Id == task.Job.Id));
    }

    public static int RowsFor(Library.DownloadsService service, IJobTask task)
    {
        using var all = service.AllDownloads.AsObservableCache();
        return all.Items.Count(d => d.Id == task.Job.Id);
    }

    /// <summary>The name, source and page a source lists its download under, and that the row offers no pause.</summary>
    public static void ShouldDescribe(this DownloadInfo row, string name, string source, Uri? page)
    {
        row.Name.Value.Should().Be(name);
        row.SourceName.Value.Should().Be(source);
        if (page is null) row.DownloadPageUri.Value.HasValue.Should().BeFalse();
        else row.DownloadPageUri.Value.Value.Should().Be(page);
        row.GroupName.Value.Should().BeNull();
        row.SupportsPausing.Value.Should().BeFalse();
    }

    /// <summary>Sends the transfer's first part and waits until the row shows it.</summary>
    public static async Task ShouldShowTheFirstPart(this DownloadInfo row, GatedPayloadHandler handler, int total)
    {
        handler.SendFirstPart();
        await handler.Waiting.Task.WaitAsync(Timeout);
        try
        {
            await Eventually(() => row.DownloadedBytes.Value == Size.FromLong(handler.FirstPart) && row.FileSize.Value == Size.FromLong(total) && row.Progress.Value.Value > 0 && row.Status.Value == JobStatus.Running);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The row shows {row.DownloadedBytes.Value} of {row.FileSize.Value}, progress {row.Progress.Value.Value}, {row.Status.Value}; expected {handler.FirstPart} of {total}");
        }
    }
}
