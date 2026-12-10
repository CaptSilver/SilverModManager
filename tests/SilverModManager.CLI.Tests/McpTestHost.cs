using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Cli;
using SilverModManager.App.Mcp;
using SilverModManager.ProxyConsole;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Settings;
using SilverModManager.SingleProcess;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// A real <see cref="CliServer"/> over a temp sync file, running stand-ins for the verbs the MCP tools call, so a tool
/// call goes through the same socket and renderer path as in the app but touches nothing of the user's.
/// </summary>
public sealed class McpTestHost : IAsyncDisposable
{
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("mcp-tests").FullName;

    private CliServer? _server;
    private readonly ServiceProvider _services;

    /// <param name="withVersionVerb">False stands in for a main built before the <c>version</c> verb existed.</param>
    public McpTestHost(bool withVersionVerb = true)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<NexusMods.Paths.IFileSystem>(NexusMods.Paths.FileSystem.Shared)
            .AddDefaultRenderers()
            .AddOptionParser<string>(s => (s, null))
            .AddOptionParser<int>(s => (int.Parse(s), null))
            .AddModule("loadout", "Loadout verbs")
            .AddModule("loadouts", "Loadouts verbs")
            .AddModule("loadout group", "Group verbs")
            .AddModule("loadout group priority", "Group priority verbs")
            .AddModule("loadout priority", "Priority verbs")
            .AddModule("loadout plugins", "Plugin verbs")
            .AddModule("loadout ini", "INI verbs")
            .AddModule("games", "Games verbs")
            .AddModule("settings", "Settings verbs")
            .AddModule("wabbajack", "Wabbajack verbs")
            .AddModule("database", "Database verbs")
            .AddModule("nexus", "Nexus verbs")
            .AddModule("fromsoft", "FromSoft verbs")
            .AddModule("fromsoft merge", "Merge verbs")
            .AddModule("fromsoft merge choices", "Merge choice verbs")
            .AddModule("fromsoft vanilla", "Vanilla verbs")
            .AddVerb(() => Verbs.Synchronize)
            .AddVerb(() => Verbs.ListLoadouts)
            .AddVerb(() => Verbs.MergeList)
            .AddVerb(() => Verbs.MergeChoicesList)
            .AddVerb(() => Verbs.MergeChoiceSet)
            .AddVerb(() => Verbs.MergeChoiceClear)
            .AddVerb(() => Verbs.VanillaList)
            .AddVerb(() => Verbs.Heal)
            .AddVerb(() => Verbs.NexusSearch)
            .AddVerb(() => Verbs.NexusFiles)
            .AddVerb(() => Verbs.NexusInstall)
            .AddVerb(() => Verbs.Doctor)
            .AddVerb(() => Verbs.ListGames)
            .AddVerb(() => Verbs.SettingsList)
            .AddVerb(() => Verbs.SettingsGet)
            .AddVerb(() => Verbs.SettingsSet)
            .AddVerb(() => Verbs.Diagnostics)
            .AddVerb(() => Verbs.WabbajackList)
            .AddVerb(() => Verbs.WabbajackDownload)
            .AddVerb(() => Verbs.WabbajackStatus)
            .AddVerb(() => Verbs.WabbajackCancel)
            .AddVerb(() => Verbs.DatabaseBackup)
            .AddVerb(() => Verbs.DatabaseBackups)
            .AddVerb(() => Verbs.Launch)
            .AddVerb(() => Verbs.Revisions)
            .AddVerb(() => Verbs.Revert)
            .AddVerb(() => Verbs.GroupEnable)
            .AddVerb(() => Verbs.GroupDisable)
            .AddVerb(() => Verbs.GroupPrioritySet)
            .AddVerb(() => Verbs.PriorityList)
            .AddVerb(() => Verbs.PluginsList)
            .AddVerb(() => Verbs.PluginsSet)
            .AddVerb(() => Verbs.PluginsSort)
            .AddVerb(() => Verbs.IniList)
            .AddVerb(() => Verbs.IniShow)
            .AddVerb(() => Verbs.IniSet)
            .AddVerb(() => Verbs.IniUnset)
            .AddVerb(() => Verbs.IniReplace)
            .AddVerb(() => Verbs.Heartbeat)
            .AddSingleton<CommandLineConfigurator>();
        if (withVersionVerb) services.AddVerb(() => Verbs.Version);
        _services = services.BuildServiceProvider();
    }

    private SyncFile SyncFile() => new(NullLogger<SyncFile>.Instance, FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(Directory, "test.sync")));

    /// <summary>A client whose sync file has no main process in it.</summary>
    public CliClient ClientWithoutMain() => new(NullLogger<CliClient>.Instance, SyncFile(), _services);

    public async Task<CliClient> StartMainAsync()
    {
        _server = new CliServer(NullLogger<CliServer>.Instance, _services.GetRequiredService<CommandLineConfigurator>(), Substitute.For<ISettingsManager>(), SyncFile(), _services);
        await _server.StartCliServerAsync();
        return ClientWithoutMain();
    }

    public McpToolContext Context(CliClient client, McpLimits? limits = null, string? logPath = null)
    {
        var runtimeDir = System.IO.Directory.CreateDirectory(Path.Combine(Directory, "runtime")).FullName;
        return new(new VerbRunner(client), limits ?? McpLimits.Default, logPath, runtimeDir);
    }

    /// <summary>Records a live main of the given kind in the sync file, as a headless process would.</summary>
    public void ClaimMain(MainKind kind) => SyncFile().TrySetMain(kind, 1).Should().BeTrue();

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync(CancellationToken.None);
            _server.Dispose();
        }
        await _services.DisposeAsync();
        System.IO.Directory.Delete(Directory, recursive: true);
    }

    /// <summary>Runs a tool the way the server does and returns its result.</summary>
    public static async Task<ToolResult> CallAsync(IEnumerable<McpTool> tools, string name, JsonObject? arguments = null)
    {
        var tool = tools.Single(t => t.Name == name);
        var element = System.Text.Json.JsonSerializer.SerializeToElement(arguments ?? new JsonObject());
        return await tool.Run(new ToolArgs(element), CancellationToken.None);
    }

    private sealed class Refusal(string message) : UserFacingException(message)
    {
        public override string Title => "Test refusal";
    }

    public static class Verbs
    {
        [Verb("loadout synchronize", "Stand-in for the apply verb")]
        public static Task<int> Synchronize([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout)
        {
            if (loadout == "refuse") throw new Refusal("The game is still running. Close it and try again.");
            return Task.FromResult(0);
        }

        [Verb("loadouts list", "Stand-in for the loadouts list")]
        public static async Task<int> ListLoadouts([Injected] IRenderer renderer, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine("Id Name");
            await renderer.TextLine("1a2b Elden Ring");
            await renderer.TextLine($"json={json}");
            return 0;
        }

        [Verb("fromsoft merge list", "Stand-in for the merge report")]
        public static async Task<int> MergeList([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"{{\"loadout\":\"{loadout}\",\"json\":{(json ? "true" : "false")}}}");
            return loadout == "refused-merge" ? 1 : 0;
        }

        [Verb("fromsoft vanilla list", "Stand-in for the vanilla list")]
        public static async Task<int> VanillaList([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Injected] CancellationToken token)
        {
            if (loadout == "slow") await Task.Delay(TimeSpan.FromSeconds(30), token);
            if (loadout == "failing")
            {
                await renderer.TextLine("That loadout is not a FromSoft game.");
                return 1;
            }
            if (loadout == "big") await renderer.TextLine(new string('x', 5_000));
            return 0;
        }

        [Verb("fromsoft heal", "Stand-in for the heal plan")]
        public static async Task<int> Heal([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("d", "dry-run", "Dry run", true)] bool dryRun)
        {
            await renderer.TextLine($"dry-run={dryRun} loadout={loadout}");
            return loadout == "refuse-step" ? 1 : 0;
        }

        [Verb("doctor", "Stand-in for doctor")]
        public static Task<int> Doctor([Injected] IRenderer renderer, [Option("j", "json", "Json", true)] bool json) =>
            throw new InvalidOperationException("sequence contains no elements");

        [Verb("games list", "Stand-in for the games list")]
        public static async Task<int> ListGames([Injected] IRenderer renderer, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine(json ? "[{\"store\":\"Steam\",\"name\":\"Elden Ring\"}]" : "Steam Elden Ring");
            return 0;
        }

        [Verb("settings list", "Stand-in for the settings list")]
        public static async Task<int> SettingsList([Injected] IRenderer renderer, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"settings list json={json}");
            return 0;
        }

        [Verb("fromsoft merge choices list", "Stand-in for the merge choices list")]
        public static async Task<int> MergeChoicesList(
            [Injected] IRenderer renderer,
            [Option("l", "loadout", "Loadout")] string loadout,
            [Option("p", "path", "Path", true)] string? path,
            [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"choices list loadout={loadout} path={path} json={json}");
            return 0;
        }

        [Verb("fromsoft merge choices set", "Stand-in for the merge choice set")]
        public static async Task<int> MergeChoiceSet(
            [Injected] IRenderer renderer,
            [Option("l", "loadout", "Loadout")] string loadout,
            [Option("p", "path", "Path")] string path,
            [Option("e", "entry", "Entry")] string entry,
            [Option("w", "winner", "Winner")] string winner)
        {
            await renderer.TextLine($"choices set loadout={loadout} path={path} entry={entry} winner={winner}");
            return 0;
        }

        [Verb("fromsoft merge choices clear", "Stand-in for the merge choice clear")]
        public static async Task<int> MergeChoiceClear(
            [Injected] IRenderer renderer,
            [Option("l", "loadout", "Loadout")] string loadout,
            [Option("p", "path", "Path", true)] string? path,
            [Option("e", "entry", "Entry", true)] string? entry,
            [Option("a", "all", "All", true)] bool all)
        {
            await renderer.TextLine($"choices clear loadout={loadout} path={path} entry={entry} all={all}");
            return 0;
        }

        [Verb("nexus search", "Stand-in for the Nexus catalog search")]
        public static async Task<int> NexusSearch(
            [Injected] IRenderer renderer,
            [Option("l", "loadout", "Loadout")] string loadout,
            [Option("q", "query", "Query", true)] string? query,
            [Option("s", "sort", "Sort", true)] string? sort,
            [Option("p", "page", "Page", true)] int? page,
            [Option("a", "adult", "Adult", true)] bool adult,
            [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"nexus search loadout={loadout} query={query} sort={sort} page={page} adult={adult} json={json}");
            return 0;
        }

        [Verb("nexus files", "Stand-in for the Nexus file list")]
        public static async Task<int> NexusFiles(
            [Injected] IRenderer renderer,
            [Option("l", "loadout", "Loadout")] string loadout,
            [Option("m", "modId", "Mod")] int modId,
            [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"nexus files loadout={loadout} modId={modId} json={json}");
            return 0;
        }

        // The loadout "free" stands in for a free account, whose install ends with exit 2.
        [Verb("nexus install", "Stand-in for the Nexus install")]
        public static async Task<int> NexusInstall(
            [Injected] IRenderer renderer,
            [Option("l", "loadout", "Loadout")] string loadout,
            [Option("m", "modId", "Mod", true)] int? modId,
            [Option("f", "fileId", "File", true)] int? fileId,
            [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"nexus install loadout={loadout} modId={modId} fileId={fileId} json={json}");
            return loadout == "free" ? 2 : 0;
        }

        [Verb("settings get", "Stand-in for the settings get")]
        public static async Task<int> SettingsGet([Injected] IRenderer renderer, [Option("k", "key", "Key")] string key)
        {
            await renderer.TextLine($"get key={key}");
            return 0;
        }

        [Verb("settings set", "Stand-in for the settings set")]
        public static async Task<int> SettingsSet([Injected] IRenderer renderer, [Option("k", "key", "Key")] string key, [Option("v", "value", "Value")] string value)
        {
            await renderer.TextLine($"set key={key} value=[{value}]");
            return 0;
        }

        [Verb("wabbajack list", "Stand-in for the modlist list")]
        public static async Task<int> WabbajackList([Injected] IRenderer renderer, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"wabbajack list json={json}");
            return 0;
        }

        [Verb("wabbajack download", "Stand-in for the modlist download")]
        public static async Task<int> WabbajackDownload([Injected] IRenderer renderer, [Option("m", "modlist", "Modlist")] string modlist)
        {
            await renderer.TextLine($"download modlist=[{modlist}]");
            return 0;
        }

        [Verb("wabbajack status", "Stand-in for the modlist status")]
        public static async Task<int> WabbajackStatus([Injected] IRenderer renderer, [Option("m", "modlist", "Modlist", true)] string? modlist, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"status modlist=[{modlist}] json={json}");
            return 0;
        }

        [Verb("wabbajack cancel", "Stand-in for the modlist cancel")]
        public static async Task<int> WabbajackCancel([Injected] IRenderer renderer)
        {
            await renderer.TextLine("cancel");
            return 0;
        }

        [Verb("database backup", "Stand-in for the database backup")]
        public static async Task<int> DatabaseBackup([Injected] IRenderer renderer, [Option("f", "force", "Force", true)] bool force)
        {
            await renderer.TextLine($"database backup force={force}");
            return 0;
        }

        [Verb("database backups", "Stand-in for the backup listing")]
        public static async Task<int> DatabaseBackups([Injected] IRenderer renderer, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"database backups json={json}");
            return 0;
        }

        [Verb("loadout diagnostics", "Stand-in for the Health Check")]
        public static async Task<int> Diagnostics([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout,
            [Option("r", "refresh", "Refresh", true)] bool refresh, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"{{\"loadout\":\"{loadout}\",\"refresh\":{(refresh ? "true" : "false")},\"json\":{(json ? "true" : "false")}}}");
            return 0;
        }

        [Verb("loadout revisions", "Stand-in for the revision list")]
        public static async Task<int> Revisions([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"revisions loadout={loadout} json={json}");
            return 0;
        }

        [Verb("loadout revert", "Stand-in for the revert verb")]
        public static async Task<int> Revert([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("r", "revisionNumber", "Revision")] int revisionNumber)
        {
            await renderer.TextLine($"revert loadout={loadout} revisionNumber={revisionNumber}");
            return 0;
        }

        [Verb("loadout ini list", "Stand-in for the INI list")]
        public static async Task<int> IniList([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"ini list loadout={loadout} json={json}");
            return 0;
        }

        [Verb("loadout ini show", "Stand-in for the INI show")]
        public static async Task<int> IniShow([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("f", "file", "File")] string file,
            [Option("part", "part", "Part", true)] string? part, [Option("layer", "layer", "Layer", true)] string? layer)
        {
            if (loadout == "no-tweak") return 0;
            await renderer.TextLine($"ini show loadout={loadout} file=[{file}] part=[{part}] layer=[{layer}]");
            return 0;
        }

        [Verb("loadout ini set", "Stand-in for the INI set")]
        public static async Task<int> IniSet([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("f", "file", "File")] string file,
            [Option("s", "section", "Section")] string section, [Option("k", "key", "Key")] string key, [Option("v", "value", "Value")] string value)
        {
            await renderer.TextLine($"ini set loadout={loadout} file=[{file}] section=[{section}] key=[{key}] value=[{value}]");
            return 0;
        }

        [Verb("loadout ini unset", "Stand-in for the INI unset")]
        public static async Task<int> IniUnset([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("f", "file", "File")] string file,
            [Option("s", "section", "Section")] string section, [Option("k", "key", "Key")] string key)
        {
            await renderer.TextLine($"ini unset loadout={loadout} file=[{file}] section=[{section}] key=[{key}]");
            return 0;
        }

        [Verb("loadout ini replace", "Stand-in for the INI replace")]
        public static async Task<int> IniReplace([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("f", "file", "File")] string file,
            [Option("text", "text", "Text")] string text)
        {
            await renderer.TextLine($"ini replace loadout={loadout} file=[{file}] text=[{text}]");
            return 0;
        }

        [Verb("loadout group enable", "Stand-in for the group switch")]
        public static async Task<int> GroupEnable([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("g", "group", "Group")] string group)
        {
            await renderer.TextLine($"enable loadout={loadout} group=[{group}]");
            return 0;
        }

        [Verb("loadout group disable", "Stand-in for the group switch")]
        public static async Task<int> GroupDisable([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("g", "group", "Group")] string group)
        {
            await renderer.TextLine($"disable loadout={loadout} group=[{group}]");
            return 0;
        }

        [Verb("loadout group priority set", "Stand-in for the priority move")]
        public static async Task<int> GroupPrioritySet([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("g", "group", "Group")] string group, [Option("i", "index", "Index")] int index)
        {
            await renderer.TextLine($"priority set loadout={loadout} group=[{group}] index={index}");
            return 0;
        }

        [Verb("loadout priority list", "Stand-in for the priority list")]
        public static async Task<int> PriorityList([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("j", "json", "Json", true)] bool json)
        {
            await renderer.TextLine($"priority list loadout={loadout} json={json}");
            return 0;
        }

        [Verb("loadout plugins list", "Stand-in for the plugin list")]
        public static async Task<int> PluginsList([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("j", "json", "Json", true)] bool json)
        {
            if (loadout == "no-plugins")
            {
                await renderer.TextLine("This game has no plugin order.");
                return 1;
            }

            await renderer.TextLine($"plugins list loadout={loadout} json={json}");
            return 0;
        }

        [Verb("loadout plugins set", "Stand-in for the plugin move")]
        public static async Task<int> PluginsSet([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout, [Option("o", "order", "Order")] string order)
        {
            await renderer.TextLine($"plugins set loadout={loadout} order=[{order}]");
            return 0;
        }

        [Verb("loadout plugins sort", "Stand-in for the LOOT sort")]
        public static async Task<int> PluginsSort([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout)
        {
            await renderer.TextLine($"plugins sort loadout={loadout}");
            return 0;
        }

        [Verb("loadout launch", "Stand-in for the launch verb")]
        public static async Task<int> Launch([Injected] IRenderer renderer, [Option("l", "loadout", "Loadout")] string loadout)
        {
            if (loadout == "no-window")
            {
                await renderer.TextLine("Launching needs the SilverModManager window to be open.");
                return 1;
            }
            await renderer.TextLine($"launch in progress for {loadout}");
            return 0;
        }

        [Verb("version", "Stand-in for version")]
        public static async Task<int> Version([Injected] IRenderer renderer)
        {
            await renderer.TextLine("SilverModManager 9.9.9 (abc1234)");
            return 0;
        }

        [Verb("heartbeat", "Stand-in for heartbeat")]
        public static async Task<int> Heartbeat([Injected] IRenderer renderer)
        {
            await renderer.TextLine("ProcessId: 4242 Uptime: 3 minutes");
            return 0;
        }
    }
}
