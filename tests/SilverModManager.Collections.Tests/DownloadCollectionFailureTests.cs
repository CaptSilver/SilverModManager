using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Collections.Json;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.DTOs;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.TestFramework;
using SilverModManager.Games.TestFramework.Helpers;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk.ProxyConsole;

using ModSource = SilverModManager.Abstractions.Collections.Json.ModSource;

namespace SilverModManager.Collections.Tests;

/// <summary>
/// Premium CLI collection installs must report per-item download failures and manual-only external links instead of
/// falling through to an install crash, and InstallCollectionJob itself must refuse with missing item names.
/// </summary>
public class DownloadCollectionFailureTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<DownloadCollectionFailureTests>(helper)
{
    private const string GoodNexusUrl = "https://files.test/good.zip";
    private const string CollectionZipUrl = "https://files.test/collection.zip";
    private const string ManualExternalUrl = "https://files.test/manual-only.zip";

    private readonly FakeHttpHandler _http = new();
    private readonly INexusApiClient _api = Substitute.For<INexusApiClient>();

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = [];
        private readonly HashSet<string> _forbidden = [];

        public void Serve(string url, byte[] content) => _files[url] = content;
        public void Forbid(string url) => _forbidden.Add(url);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (_forbidden.Contains(url)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (!_files.TryGetValue(url, out var body)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.Method == HttpMethod.Head ? new ByteArrayContent([]) : new ByteArrayContent(body),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            response.Content.Headers.ContentLength = body.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class CyberpunkDomains : IGameDomainToGameIdMappingCache
    {
        public GameDomain GetDomain(NexusModsGameId id) => GameDomain.From("cyberpunk2077");
        public NexusModsGameId GetId(GameDomain domain) => OfflineCollections.Game;
    }

    private sealed class RecordingRenderer : IRenderer
    {
        private readonly StringBuilder _output = new();
        public string Output => _output.ToString();

        public ValueTask RenderAsync(IRenderable renderable)
        {
            AppendRenderable(renderable);
            return ValueTask.CompletedTask;
        }

        private void AppendRenderable(IRenderable renderable)
        {
            switch (renderable)
            {
                case Text text:
                    _output.AppendLine(string.Format(text.Template, text.Arguments));
                    break;
                case Table table:
                    foreach (var row in table.Rows)
                    {
                        foreach (var cell in row) AppendRenderable(cell);
                    }
                    break;
            }
        }

        public ValueTask ClearAsync() => ValueTask.CompletedTask;
    }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new UserInfo
        {
            UserId = SilverModManager.Abstractions.NexusWebApi.Types.UserId.From(1),
            Name = "premium",
            UserRole = UserRole.Premium,
            AvatarUrl = null,
        });
        login.IsPremium.Returns(true);

        _api.CollectionDownloadLinksAsync(default, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(new Response<CollectionDownloadLinks>
            {
                Data = new CollectionDownloadLinks { DownloadLinks = [new CollectionLink { Name = "col", ShortName = "col", Uri = new Uri(CollectionZipUrl) }] },
                Metadata = new ResponseMetadata(),
                StatusCode = HttpStatusCode.OK,
            }));

        base.AddServices(services);
        services.Replace(ServiceDescriptor.Singleton(login));
        services.Replace(ServiceDescriptor.Singleton(_api));
        services.Replace(ServiceDescriptor.Singleton<IGameDomainToGameIdMappingCache>(new CyberpunkDomains()));
        services.Replace(ServiceDescriptor.Singleton(new HttpClient(_http)));
        return services;
    }

    private async Task<int> InvokeInstallCollectionVerb(IRenderer renderer, Loadout.ReadOnly loadout, string slug, int revision, bool json = false)
    {
        var method = typeof(Verbs).GetMethod("InstallCollection", BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();
        var task = (Task<int>?)method!.Invoke(null, [
            renderer,
            loadout,
            slug,
            revision,
            json,
            TemporaryFileManager,
            LibraryService,
            ServiceProvider.GetRequiredService<NexusModsLibrary>(),
            ServiceProvider,
            ServiceProvider.GetRequiredService<ILoginManager>(),
            Connection,
            new CollectionDownloader(ServiceProvider),
            CancellationToken.None,
        ]);
        task.Should().NotBeNull();
        return await task!;
    }

    [Fact]
    public async Task InstallCollection_WhenRequiredItemDownloadFails_ReportsItemAndReasonAndDoesNotInstall()
    {
        var offline = new OfflineCollections(ServiceProvider, Connection, LibraryService, TemporaryFileManager);
        var folder = TemporaryFileManager.CreateFolder();
        var goodMod = await offline.CreateMod(folder.Path, 0, ModShape.Plain);
        var badMod = await offline.CreateMod(folder.Path, 1, ModShape.Plain);
        _http.Serve(GoodNexusUrl, await goodMod.Path.ReadAllBytesAsync());

        _api.DownloadLinksAsync("cyberpunk2077", ModId.From(10), FileId.From(100), Arg.Any<CancellationToken>())
            .Returns(new Response<DownloadLink[]>
            {
                Data = [new DownloadLink { Name = "good", _ShortName = "good", Uri = new Uri(GoodNexusUrl) }],
                Metadata = new ResponseMetadata(),
                StatusCode = HttpStatusCode.OK,
            });
        _api.DownloadLinksAsync("cyberpunk2077", ModId.From(20), FileId.From(200), Arg.Any<CancellationToken>())
            .Returns<Task<Response<DownloadLink[]>>>(_ => throw new LoadoutVerbRefusedException("Nexus Mods rate limit reached for this file."));

        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = "PartialFail", DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = "Good Mod",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource { Type = ModSourceType.NexusMods, ModId = ModId.From(10), FileId = FileId.From(100), Md5 = goodMod.Md5 },
                },
                new Mod
                {
                    Name = "Rate Limited Mod",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource { Type = ModSourceType.NexusMods, ModId = ModId.From(20), FileId = FileId.From(200), Md5 = badMod.Md5 },
                },
            ],
        };

        var (_, revision, _) = await offline.Create(manifest);
        var collectionZip = TemporaryFileManager.CreateFile();
        await offline.WriteCollectionArchive(collectionZip.Path, manifest);
        _http.Serve(CollectionZipUrl, await collectionZip.Path.ReadAllBytesAsync());

        var loadout = await CreateLoadout();
        var renderer = new RecordingRenderer();

        var exitCode = await InvokeInstallCollectionVerb(renderer, loadout, revision.Collection.Slug.Value, (int)revision.RevisionNumber.Value);

        exitCode.Should().NotBe(0);
        renderer.Output.Should().Contain("Rate Limited Mod").And.Contain("Nexus Mods rate limit reached for this file.");
        NexusCollectionLoadoutGroup.All(Connection.Db).Should().BeEmpty("install must not start when required downloads failed");
    }

    [Fact]
    public async Task InstallCollection_WhenRequiredExternalItemIsManualOnly_ReportsMissingLinkAndDoesNotInstall()
    {
        var offline = new OfflineCollections(ServiceProvider, Connection, LibraryService, TemporaryFileManager);
        _http.Forbid(ManualExternalUrl);

        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = "ManualExternal", DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = "Browser Only Mod",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource
                    {
                        Type = ModSourceType.Direct,
                        Md5 = Md5Value.From(777),
                        Url = new Uri(ManualExternalUrl),
                        LogicalFilename = "manual-only.zip",
                        FileSize = Size.From(256),
                    },
                },
            ],
        };

        var (_, revision, _) = await offline.Create(manifest);
        var collectionZip = TemporaryFileManager.CreateFile();
        await offline.WriteCollectionArchive(collectionZip.Path, manifest);
        _http.Serve(CollectionZipUrl, await collectionZip.Path.ReadAllBytesAsync());

        var loadout = await CreateLoadout();
        var renderer = new RecordingRenderer();

        var exitCode = await InvokeInstallCollectionVerb(renderer, loadout, revision.Collection.Slug.Value, (int)revision.RevisionNumber.Value);

        exitCode.Should().Be(2);
        renderer.Output.Should().Contain("Browser Only Mod").And.Contain(ManualExternalUrl);
        NexusCollectionLoadoutGroup.All(Connection.Db).Should().BeEmpty("install must not start when manual-only downloads are missing");
    }

    [Fact]
    public async Task InstallCollectionJob_WhenItemsAreNotDownloaded_ThrowsUserFacingRefusalNamingMissingItems()
    {
        var offline = new OfflineCollections(ServiceProvider, Connection, LibraryService, TemporaryFileManager);
        var manifest = new CollectionRoot
        {
            Info = new CollectionInfo { Name = "MissingDirect", DomainName = GameDomain.From("cyberpunk2077") },
            Mods =
            [
                new Mod
                {
                    Name = "Missing Alpha",
                    DomainName = GameDomain.From("cyberpunk2077"),
                    Source = new ModSource
                    {
                        Type = ModSourceType.Direct,
                        Md5 = Md5Value.From(9991),
                        Url = new Uri("https://files.test/missing-alpha.zip"),
                        LogicalFilename = "missing-alpha.zip",
                        FileSize = Size.From(100),
                    },
                },
            ],
        };

        var (file, revision, items) = await offline.Create(manifest);
        var loadout = await CreateLoadout();

        var job = InstallCollectionJob.Create(ServiceProvider, loadout, file, revision, items);
        var act = async () => await job;

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("Missing Alpha");
    }
}
