using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexusMods.Paths;
using SilverModManager.Abstractions.Collections.Json;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.TestFramework;
using SilverModManager.Games.TestFramework.Helpers;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.NexusModsApi;

using ModSource = SilverModManager.Abstractions.Collections.Json.ModSource;

namespace SilverModManager.Collections.Tests;

/// <summary>
/// External HEAD probes should only mark an item manual-only when the server actually answers that direct download
/// is unavailable — not when the user cancels or when a transport/timeout error prevents any response.
/// </summary>
public class ExternalDownloadProbeTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<ExternalDownloadProbeTests>(helper)
{
    private const string ExternalUrl = "https://files.test/external.zip";

    private readonly ScriptedHandler _handler = new();

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Handler { get; set; } =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Handler(request, cancellationToken);
    }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        base.AddServices(services);
        services.Replace(ServiceDescriptor.Singleton(new HttpClient(_handler)));
        return services;
    }

    private async Task<CollectionDownloadExternal.ReadOnly> CreateExternalDownload()
    {
        var offline = new OfflineCollections(ServiceProvider, Connection, LibraryService, TemporaryFileManager);
        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = "ExternalProbe", DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = "External mod",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource
                    {
                        Type = ModSourceType.Direct,
                        Md5 = Md5Value.From(12345),
                        Url = new Uri(ExternalUrl),
                        LogicalFilename = "external.zip",
                        FileSize = Size.From(128),
                    },
                },
            ],
        };
        var (_, revision, _) = await offline.Create(manifest);
        revision.Downloads.Single().TryGetAsCollectionDownloadExternal(out var download).Should().BeTrue();
        return download;
    }

    [Fact]
    public async Task Download_WhenCancelledDuringHeadProbe_ThrowsAndDoesNotMarkManualOnly()
    {
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Handler = async (_, ct) =>
        {
            probeStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var download = await CreateExternalDownload();
        var loadout = await CreateLoadout();
        var downloader = new CollectionDownloader(ServiceProvider);

        using var cts = new CancellationTokenSource();
        var downloadTask = downloader.Download(download, loadout.LoadoutId, cts.Token).AsTask();
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();

        var act = async () => await downloadTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
        download.Rebase(Connection.Db).IsManualOnly.Should().BeFalse();
    }

    [Fact]
    public async Task Download_WhenHeadProbeFailsWithTransportError_ThrowsAndDoesNotMarkManualOnly()
    {
        _handler.Handler = (_, _) => throw new HttpRequestException("Connection refused");

        var download = await CreateExternalDownload();
        var loadout = await CreateLoadout();
        var downloader = new CollectionDownloader(ServiceProvider);

        var act = async () => await downloader.Download(download, loadout.LoadoutId, CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
        download.Rebase(Connection.Db).IsManualOnly.Should().BeFalse();
    }

    [Fact]
    public async Task Download_WhenHeadProbeTimesOut_ThrowsAndDoesNotMarkManualOnly()
    {
        _handler.Handler = (_, _) => throw new TaskCanceledException("The request timed out", new TimeoutException());

        var download = await CreateExternalDownload();
        var loadout = await CreateLoadout();
        var downloader = new CollectionDownloader(ServiceProvider);

        var act = async () => await downloader.Download(download, loadout.LoadoutId, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        download.Rebase(Connection.Db).IsManualOnly.Should().BeFalse();
    }

    [Fact]
    public async Task Download_WhenServerAnswersWithForbidden_MarksManualOnly()
    {
        _handler.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));

        var download = await CreateExternalDownload();
        var loadout = await CreateLoadout();
        var downloader = new CollectionDownloader(ServiceProvider);

        await downloader.Download(download, loadout.LoadoutId, CancellationToken.None);

        download.Rebase(Connection.Db).IsManualOnly.Should().BeTrue();
    }
}
