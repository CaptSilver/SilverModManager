using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Cli;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk.ProxyConsole;

namespace SilverModManager.Networking.NexusWebApi;

internal static class NexusApiVerbs
{
    internal static IServiceCollection AddNexusApiVerbs(this IServiceCollection collection) =>
        collection
            .AddOptionParser<ModId>(s => uint.TryParse(s, out var id) ? (ModId.From(id), null) : (default, $"Invalid ModId `{s}`"))
            .AddOptionParser<FileId>(s => uint.TryParse(s, out var id) ? (FileId.From(id), null) : (default, $"Invalid FileId `{s}`"))
            .AddModule("nexus", "Commands for interacting with the Nexus Mods API")
            .AddVerb(() => NexusApiVerify)
            .AddVerb(() => NexusDownloadLinks);


    [Verb("nexus verify", "Verifies the logged in account via the Nexus API")]
    private static async Task<int> NexusApiVerify([Injected] IRenderer renderer,
        [Injected] NexusApiClient nexusApiClient,
        [Injected] IAuthenticatingMessageFactory messageFactory,
        [Injected] CancellationToken token)
        => await VerifyAsync(renderer, nexusApiClient, messageFactory, token);

    /// <returns>0 with the account in a table (or "&lt;Not logged in&gt;" when no credential is stored); 1 when Nexus Mods could not be asked or rejected the credential.</returns>
    internal static async Task<int> VerifyAsync(IRenderer renderer, INexusApiClient nexusApiClient, IAuthenticatingMessageFactory messageFactory, CancellationToken token)
    {
        UserInfo? userInfo;
        try
        {
            userInfo = await messageFactory.Verify(nexusApiClient, token);
        }
        catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            await renderer.TextLine("Not signed in");
            await renderer.TextLine("Nexus Mods rejected the credential");
            return 1;
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !token.IsCancellationRequested))
        {
            // Not "Not logged in": the credential may be fine and the network not. A client timeout arrives as a cancellation nobody asked for.
            await renderer.TextLine("Could not verify the credential: {0}", e.Message);
            return 1;
        }

        await renderer.Table(["Name", "Premium"],
        [
            [
                userInfo?.Name ?? "<Not logged in>",
                    userInfo?.UserRole == UserRole.Premium,
            ],
        ]);

        return 0;
    }

    [Verb("nexus download-links", "Generates download links for a given file")]
    private static async Task<int> NexusDownloadLinks([Injected] IRenderer renderer,
        [Option("g", "gameDomain", "Game domain")] string gameDomain,
        [Option("m", "modId", "Mod ID")] ModId modId,
        [Option("f", "fileId", "File ID")] FileId fileId,
        [Injected] NexusApiClient nexusApiClient,
        [Injected] CancellationToken token)
    {
        var links = await nexusApiClient.DownloadLinksAsync(gameDomain, modId, fileId, token);

        await renderer.Table(["Source", "Link"],
            links.Data.Select(x => new object[] { x.ShortName, x.Uri }));
        return 0;
    }
}
