using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Cli;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Library;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.FOMOD;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.NexusWebApi;
using NexusMods.Paths;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Library;

namespace SilverModManager.Collections;

internal static class Verbs
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record CreatedCollectionRow(string Id, string Name, bool IsReadOnly);
    private sealed record DownloadFailureReport(string[] Installed, object[] Pending, MissingLinkRow[] MissingLinks, FailedDownloadRow[] Failed);
    private sealed record MissingLinkRow(string Name, string Uri);
    private sealed record FailedDownloadRow(string Name, string Reason);

    internal static IServiceCollection AddCollectionVerbs(this IServiceCollection collection) =>
        collection
            .AddModule("collection", "Commands for collections in a loadout")
            .AddVerb(() => InstallCollection)
            .AddVerb(() => CreateCollection)
            .AddVerb(() => InstallIntoCollection)
            .AddVerb(() => RepairCollections)
            .AddVerb(() => ReapplyOrder);

    [Verb("install-collection", "Installs a collection into the given loadout")]
    private static async Task<int> InstallCollection([Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout to install the collection into")] Loadout.ReadOnly loadout,
        [Option("s", "slug", "Collection slug")] string slug,
        [Option("r", "revision", "Collection revision")] int revision,
        [Option("j", "json", "Print what was installed, what needs review and what is left to download as JSON", true)] bool json,
        [Injected] TemporaryFileManager temporaryFileManager,
        [Injected] ILibraryService libraryService,
        [Injected] NexusModsLibrary nexusModsLibrary,
        [Injected] IServiceProvider serviceProvider,
        [Injected] ILoginManager loginManager,
        [Injected] IConnection connection,
        [Injected] CollectionDownloader collectionDownloader,
        [Injected] CancellationToken token)
    {
        await using var destination = temporaryFileManager.CreateFile();
        var downloadJob = nexusModsLibrary.CreateCollectionDownloadJob(destination, CollectionSlug.From(slug), RevisionNumber.From((ulong)revision), token);
        
        var libraryFile = await libraryService.AddDownload(downloadJob, new CollectionAcquisition(loadout.LoadoutId));

        if (!libraryFile.TryGetAsNexusModsCollectionLibraryFile(out var collectionFile))
            throw new InvalidOperationException("The library file is not a NexusModsCollectionLibraryFile");

        var revisionMetadata = await nexusModsLibrary.GetOrAddCollectionRevision(collectionFile, CollectionSlug.From(slug), RevisionNumber.From((ulong)revision), token);

        if (await CollectionInstallReport.IsPremium(loginManager, token))
        {
            var downloadResult = await collectionDownloader.DownloadItems(revisionMetadata, itemType: CollectionDownloader.ItemType.Required, db: connection.Db, target: loadout.LoadoutId,
                cancellationToken: token
            );

            if (downloadResult.HasMissingItems)
            {
                return await ReportDownloadFailures(renderer, serviceProvider.GetRequiredService<IFileSystem>(), downloadResult, json);
            }
        }
        else
        {
            var tuples = collectionDownloader.GetMissingDownloadLinks(revisionMetadata, db: connection.Db, itemType: CollectionDownloader.ItemType.Required);
            if (tuples.Count > 0) return await CollectionInstallReport.ReportMissingLinks(renderer, tuples, json);
        }

        return await CollectionInstallReport.Run(renderer, serviceProvider, loadout, collectionFile, revisionMetadata, json, token);
    }

    private static async Task<int> ReportDownloadFailures(
        IRenderer renderer,
        IFileSystem fileSystem,
        DownloadCollectionResult result,
        bool json)
    {
        if (!result.HasFailures && result.HasManualOnly)
            return await CollectionInstallReport.ReportMissingLinks(renderer, result.ManualOnlyItems, json);

        if (json)
        {
            var missing = result.ManualOnlyItems.Select(static item => new MissingLinkRow(item.Download.Name, item.Uri.ToString())).ToArray();
            var failed = result.FailedItems.Select(item => new FailedDownloadRow(item.Name, CliErrors.Describe(item.Exception, fileSystem))).ToArray();
            await renderer.TextLine(JsonSerializer.Serialize(new DownloadFailureReport([], [], missing, failed), CliJson.Options));
            return CliErrors.RefusalExitCode;
        }

        if (result.HasManualOnly)
            await CollectionInstallReport.ReportMissingLinks(renderer, result.ManualOnlyItems, json: false);

        await renderer.TextLine($"Failed to download ({result.FailedItems.Count}):");
        await renderer.Table(
            ["Name", "Reason"],
            result.FailedItems.Select(item => new object[] { item.Name, CliErrors.Describe(item.Exception, fileSystem) }));
        return CliErrors.RefusalExitCode;
    }

    [Verb("collection repair", "Makes each Nexus collection in the loadout hold exactly the mods of the revision it is on: removes old versions an update left behind and moves mods the revision doesn't list to My Mods")]
    private static async Task<int> RepairCollections([Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout whose collections to repair")] Loadout.ReadOnly loadout,
        [Option("c", "collection", "Only the collection with this slug", true)] string? slug,
        [Option("n", "dry-run", "Print what would change without changing anything", true)] bool dryRun,
        [Injected] IServiceProvider serviceProvider,
        [Injected] IConnection connection,
        [Injected] CancellationToken token)
    {
        var groups = NexusCollectionLoadoutGroup.All(connection.Db)
            .Where(group => group.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId)
            .Where(group => string.IsNullOrEmpty(slug) || group.Collection.Slug.Value == slug)
            .ToArray();
        if (groups.Length == 0)
        {
            await renderer.TextLine(string.IsNullOrEmpty(slug) ? "The loadout has no Nexus collections." : $"The loadout has no collection `{slug}`.");
            return string.IsNullOrEmpty(slug) ? 0 : 1;
        }

        foreach (var group in groups)
        {
            var name = $"{group.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().Name} (`{group.Collection.Slug}`, revision {group.Revision.RevisionNumber})";
            var result = await CollectionUpdater.Repair(serviceProvider, group, dryRun, token);
            foreach (var line in result.Describe(name)) await renderer.TextLine(line);
        }

        return 0;
    }

    [Verb("collection reapply-order", "Imports the load order of a Nexus collection in the loadout again with the current matching, replacing the order of its mods and the entries listed as left out")]
    private static async Task<int> ReapplyOrder([Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout the collection is installed in")] Loadout.ReadOnly loadout,
        [Option("c", "collection", "Slug of the collection")] string slug,
        [Injected] IServiceProvider serviceProvider,
        [Injected] IConnection connection,
        [Injected] CancellationToken token)
    {
        var group = NexusCollectionLoadoutGroup.All(connection.Db)
            .Where(group => group.AsCollectionGroup().AsLoadoutItemGroup().AsLoadoutItem().LoadoutId == loadout.LoadoutId)
            .FirstOrDefault(group => group.Collection.Slug.Value == slug);
        if (!group.IsValid())
        {
            await renderer.TextLine($"The loadout has no collection `{slug}`.");
            return 1;
        }

        var result = await CollectionOrderReapply.Reapply(serviceProvider, group, token);
        await renderer.TextLine(result.Dropped == 0
            ? $"{result.CollectionName}: the load order was applied again."
            : $"{result.CollectionName}: the load order was applied again; {result.Dropped} entries match no mod and are listed in the Health Check.");
        return 0;
    }

    [Verb("collection create", "Creates a new editable local collection in the given loadout")]
    private static async Task<int> CreateCollection([Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout to create the collection in")] Loadout.ReadOnly loadout,
        [Option("n", "name", "Name of the new collection")] string name,
        [Option("j", "json", "Print the created collection as JSON", true)] bool json,
        [Injected] IConnection connection)
    {
        try
        {
            var created = await LocalCollectionInstaller.CreateLocalCollectionAsync(connection, loadout.LoadoutId, name);
            var createdName = created.AsLoadoutItemGroup().AsLoadoutItem().Name;
            if (json)
            {
                var row = new CreatedCollectionRow(created.Id.ToString(), createdName, created.IsReadOnly);
                await renderer.TextLine(JsonSerializer.Serialize(row, CliJson.Options));
                return 0;
            }

            await renderer.TextLine($"Created collection '{createdName}' ({created.Id}) in loadout '{loadout.Name}'.");
            return 0;
        }
        catch (LoadoutVerbRefusedException refusal)
        {
            await renderer.TextLine(MarkdownText.ToPlain(refusal.Message));
            return CliErrors.RefusalExitCode;
        }
    }

    [Verb("collection install", "Installs one library/local archive or a JSON manifest batch into a local editable collection")]
    private static async Task<int> InstallIntoCollection([Injected] IRenderer renderer,
        [Option("l", "loadout", "Loadout containing the collection")] Loadout.ReadOnly loadout,
        [Option("c", "collection", "Target collection name or id")] string collection,
        [Option("i", "library-id", "Library item id (EId:...) to install", true)] string? libraryId,
        [Option("f", "file", "Local archive file path to add and install", true)] AbsolutePath? file,
        [Option("n", "name", "Override name for the installed mod group", true)] string? name,
        [Option("fomod-choices", "fomod-choices", "Path to a JSON file containing FomodOption[] choices", true)] AbsolutePath? fomodChoices,
        [Option("m", "manifest", "Path to a JSON file containing LocalCollectionInstallEntry[] items", true)] AbsolutePath? manifest,
        [Option("unattended", "unattended", "Never open interactive installers; throw/report when choices are needed", true)] bool unattended,
        [Option("continue-on-error", "continue-on-error", "Keep installing remaining manifest items after a failure", true)] bool continueOnError,
        [Option("j", "json", "Print outcomes as JSON", true)] bool json,
        [Injected] IConnection connection,
        [Injected] ILibraryService libraryService,
        [Injected] ILoadoutManager loadoutManager,
        [Injected] IFileSystem fileSystem,
        [Injected] CancellationToken token)
    {
        try
        {
            var hasManifest = manifest.HasValue;
            var hasSingle = !string.IsNullOrWhiteSpace(libraryId) || file.HasValue;
            if (hasManifest == hasSingle)
                throw new LoadoutVerbRefusedException("Specify either --manifest or one of --library-id / --file, not both.");

            if (hasManifest && (name is not null || fomodChoices.HasValue))
                throw new LoadoutVerbRefusedException("Cannot combine --name or --fomod-choices with --manifest; specify them on each manifest entry instead.");

            var targetCollection = LocalCollectionInstaller.FindLocalCollection(connection.Db, loadout.LoadoutId, collection);
            var installer = new LocalCollectionInstaller(connection, libraryService, loadoutManager, fileSystem);

            List<LocalCollectionInstallEntry> entries;
            if (manifest is { } manifestPath)
            {
                entries = await ReadJsonFileAsync<List<LocalCollectionInstallEntry>>(manifestPath, "Manifest", token);
            }
            else
            {
                var choices = fomodChoices is { } choicesPath
                    ? await ReadJsonFileAsync<FomodOption[]>(choicesPath, "FOMOD choices file", token)
                    : null;

                entries = [new LocalCollectionInstallEntry(libraryId, file?.ToString(), name, choices)];
            }

            var outcomes = await installer.InstallBatchAsync(
                entries,
                loadout,
                targetCollection.CollectionGroupId,
                unattended,
                continueOnError,
                onProgress: hasManifest && !json
                    ? async (index, total, outcome) =>
                    {
                        var line = outcome.Error is null
                            ? $"[{index}/{total}] OK {outcome.GroupName} ({outcome.GroupId}, {outcome.FileCount} items)"
                            : $"[{index}/{total}] FAIL {outcome.Target}: {outcome.Error}";
                        await renderer.TextLine(line);
                    }
                    : null,
                token);

            var failed = outcomes.Count(o => o.Error is not null);
            if (json)
            {
                await renderer.TextLine(JsonSerializer.Serialize(outcomes, CliJson.Options));
            }
            else if (!hasManifest)
            {
                var outcome = outcomes[0];
                await renderer.TextLine(outcome.Error is null
                    ? $"Installed '{outcome.GroupName}' ({outcome.GroupId}, {outcome.FileCount} items)."
                    : $"Failed to install '{outcome.Target}': {outcome.Error}");
            }
            else
            {
                await renderer.TextLine($"Completed {outcomes.Count} item(s): {outcomes.Count - failed} succeeded, {failed} failed.");
            }

            return failed > 0 ? 1 : 0;
        }
        catch (LoadoutVerbRefusedException refusal)
        {
            await renderer.TextLine(MarkdownText.ToPlain(refusal.Message));
            return CliErrors.RefusalExitCode;
        }
    }

    private static async Task<T> ReadJsonFileAsync<T>(AbsolutePath path, string label, CancellationToken token)
    {
        try
        {
            await using var stream = path.Read();
            var parsed = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, token);
            return parsed ?? throw new LoadoutVerbRefusedException($"{label} '{path}' parsed as null.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LoadoutVerbRefusedException($"Could not read {label.ToLowerInvariant()} '{path}': {ex.Message}");
        }
        catch (JsonException ex)
        {
            throw new LoadoutVerbRefusedException($"Could not parse {label.ToLowerInvariant()} '{path}': {ex.Message}");
        }
    }
}
