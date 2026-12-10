using System.Text;
using Microsoft.Extensions.Logging;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Platform.Proton.Verbs;
using SilverModManager.Sdk;

namespace SilverModManager.App.Mcp;

/// <summary>The tools that only read. A read-only server offers just these.</summary>
public static class ReadOnlyTools
{
    internal static readonly ToolParam SettingKeyParam = new(
        "key", "The setting's key, as settings_list shows it, e.g. HttpProxySettings.HttpProxy. Not case sensitive.", Required: true);

    private const int DefaultLogLimit = 50;
    private const int MaxLogLimit = 500;

    public static IReadOnlyList<McpTool> Create(McpToolContext context) =>
    [
        AppStatus(context),
        AppLogErrors(context),
        VerbTool.Create(context, "loadouts_list",
            "Lists, as JSON, the loadouts with their id, name, game, version, store and item count.",
            readOnly: true, ["loadouts", "list"], takesLoadout: false, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "loadout_revisions",
            "Lists, as JSON, a loadout's restore points: the number loadout_revert takes, when it was written and how many mods it held. " +
            "Find the loadout with loadouts_list.",
            readOnly: true, ["loadout", "revisions"], takesLoadout: true, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "loadout_priority_list",
            "Lists, as JSON, a loadout's mods in priority order with each one's index, group id, name and whether it is switched on. " +
            "Index 0 loses and the last index wins when two mods ship the same file. Find the loadout with loadouts_list.",
            readOnly: true, ["loadout", "priority", "list"], takesLoadout: true, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "loadout_plugins_list",
            "Lists, as JSON, a Creation Engine loadout's plugins in load order with each one's switch, flags, masters, lock and mod. " +
            "The last plugin wins. A game with no plugin order answers that it has none (exit code 1). Find the loadout with loadouts_list.",
            readOnly: true, ["loadout", "plugins", "list"], takesLoadout: true, context.Limits.ReadTimeout, flags: ["--json"], reportedExitCodes: VerbTool.ExitOneIsAResult),
        VerbTool.Create(context, "loadout_merge_report",
            "Reports the files the app merges for a FromSoft loadout, which mods feed each one, and whether an apply would be refused, as JSON. " +
            "Find the loadout with loadouts_list.",
            readOnly: true, ["fromsoft", "merge", "list"], takesLoadout: true, context.Limits.SlowReadTimeout, flags: ["--json"], reportedExitCodes: VerbTool.ExitOneIsAResult),
        VerbTool.Create(context, "loadout_ini_list",
            "Lists, as JSON, a loadout's game INI files with their path on disk, whether a copy exists, whether the last Apply wrote the current bake and whether the file on disk is that bake, " +
            "and the tweak layers of each: name, source, kind (user, list or mod), switch and whether it is merged. Says whether the loadout owns its INIs at all. Find the loadout with loadouts_list.",
            readOnly: true, ["loadout", "ini", "list"], takesLoadout: true, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "loadout_ini_show",
            "Prints one of a loadout's game INIs as text: the result Apply writes (the default), the loadout's copy before any tweak, the user's own tweak, or one tweak layer by the id loadout_ini_list shows. " +
            "Find the loadout with loadouts_list.",
            readOnly: true, ["loadout", "ini", "show"], takesLoadout: true, context.Limits.SlowReadTimeout,
            options:
            [
                MutatingTools.IniFileParam,
                new ToolParam("part", "result (what Apply writes; the default), baseline (the loadout's copy before tweaks) or tweak (the user's own tweak)"),
                new ToolParam("layer", "A layer's id from loadout_ini_list, to read that layer's text instead of a part"),
            ],
            emptyText: args => $"The loadout has no tweak of {args.String("file")}."),
        VerbTool.Create(context, "loadout_vanilla_list",
            "Lists the vanilla regulations the app keeps for a FromSoft loadout's game and where each came from. Find the loadout with loadouts_list.",
            readOnly: true, ["fromsoft", "vanilla", "list"], takesLoadout: true, context.Limits.SlowReadTimeout),
        VerbTool.Create(context, "loadout_heal_plan",
            "Shows the steps that would bring a FromSoft loadout's merged regulation onto the installed game build, without changing anything. " +
            "Find the loadout with loadouts_list.",
            readOnly: true, ["fromsoft", "heal"], takesLoadout: true, context.Limits.SlowReadTimeout, flags: ["--dry-run"], reportedExitCodes: VerbTool.ExitOneIsAResult),
        VerbTool.Create(context, "fromsoft_merge_choices_list",
            "Lists, as JSON, the contested entries of a FromSoft loadout's merged files (param rows, texts, textures): the mods that edit each, the one that wins and whether a choice or the load order decided it. " +
            "Entries a choice names but nothing contests any more are listed with chosen false and a choiceId. Plans the merges, so it can take a while. Find the loadout with loadouts_list.",
            readOnly: true, ["fromsoft", "merge", "choices", "list"], takesLoadout: true, context.Limits.SlowReadTimeout, flags: ["--json"],
            options: [new ToolParam("path", "Only this merged file, as loadout_merge_report spells it.")]),
        VerbTool.Create(context, "games_list",
            "Lists, as JSON, the games found on this machine with their store and install folder.",
            readOnly: true, ["games", "list"], takesLoadout: false, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "loadout_health_check",
            "Runs the Health Check on a loadout again and returns, as JSON, the problems and suggestions it finds. " +
            "Each problem has an index and a list of fixes; a fix with canRunHere true can be run with loadout_diagnostic_fix, using that index and the fix's id. " +
            "Find the loadout with loadouts_list.",
            readOnly: true, ["loadout", "diagnostics"], takesLoadout: true, context.Limits.SlowReadTimeout, flags: ["--refresh", "--json"]),
        VerbTool.Create(context, "settings_list",
            "Lists, as JSON, every app setting with its key, display name, section, current value, default and whether a change needs a restart.",
            readOnly: true, ["settings", "list"], takesLoadout: false, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "settings_get",
            "Reads one app setting. Find the keys with settings_list.",
            readOnly: true, ["settings", "get"], takesLoadout: false, context.Limits.ReadTimeout, options: [SettingKeyParam]),
        VerbTool.Create(context, "wabbajack_list",
            "Lists, as JSON, the Wabbajack modlists in the library with their id, name, version, game and archive count, and marks the one that is downloading.",
            readOnly: true, ["wabbajack", "list"], takesLoadout: false, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "wabbajack_status",
            "Reports, as JSON, how a Wabbajack modlist download is going: archives done, bytes fetched, how many wait on the browser or on hand work, and the latest failures with their reasons. " +
            "Find the modlists with wabbajack_list.",
            readOnly: true, ["wabbajack", "status"], takesLoadout: false, context.Limits.ReadTimeout,
            options: [MutatingTools.WabbajackModlistParam(required: false)], flags: ["--json"]),
        VerbTool.Create(context, "database_backups",
            "Reports, as JSON, the app's database backup made by database_backup or by the app before an update: its folder, size, time, the app version that took it and why, or null when there is none.",
            readOnly: true, ["database", "backups"], takesLoadout: false, context.Limits.ReadTimeout, flags: ["--json"]),
        VerbTool.Create(context, "nexus_search",
            $"Searches the Nexus Mods catalog of a loadout's game, as JSON: one page of {NexusModsSearchQuery.DefaultPageSize} mods with their id, name, author, version, endorsements and downloads, " +
            "then a last line with the page's offset, the total match count and whether another page exists. " +
            "Only when the user asked for this search; do not page through the catalog on your own. Find the loadout with loadouts_list.",
            readOnly: true, ["nexus", "search"], takesLoadout: true, context.Limits.ReadTimeout, flags: ["--json"],
            options:
            [
                new ToolParam("query", "Text the mod name contains; leave it out to list the whole catalog."),
                new ToolParam("sort", "endorsements (the default), downloads, updated or name."),
                new ToolParam("page", "Page number, starting at 1.", Type: "integer"),
                new ToolParam("adult", "true to include adult mods even when the app's Show adult content setting is off.", Type: "boolean"),
            ]),
        VerbTool.Create(context, "nexus_files",
            "Lists, as JSON, the files of one Nexus mod with their id, name, version, category (MAIN, UPDATE, OPTIONAL, OLD_VERSION, MISCELLANEOUS, ARCHIVED, REMOVED), size and date. " +
            "Find the loadout with loadouts_list.",
            readOnly: true, ["nexus", "files"], takesLoadout: true, context.Limits.ReadTimeout, flags: ["--json"],
            options: [new ToolParam("modId", "The mod's id on Nexus Mods, as nexus_search shows it.", Required: true, Type: "integer")]),
        VerbTool.Create(context, "doctor",
            "Reports, as JSON, how each managed game would launch: prefix, Proton, tool runner, Steam launch options and launch lock.",
            readOnly: true, ["doctor"], takesLoadout: false, context.Limits.ReadTimeout, flags: ["--json"], reportedExitCodes: VerbTool.ExitOneIsAResult),
    ];

    /// <summary>
    /// The versions of this binary and of the running app (they differ after an update), the app's uptime, and the
    /// launch locks. The locks are read from files, so they are reported even when the app is down.
    /// </summary>
    private static McpTool AppStatus(McpToolContext context) => new(
        "app_status",
        "Reports whether SilverModManager is running, which version it is, and which game launches hold a lock. Works when the app is closed.",
        [], ReadOnly: true,
        async (_, token) =>
        {
            var call = new VerbCall(context.Limits.ReadTimeout, ReportedExitCodes: new HashSet<int>(), context.Limits.MaxOutputChars);
            var text = new StringBuilder();

            var commit = ApplicationConstants.CommitHash is { } hash ? $" ({hash})" : "";
            text.Append($"This binary: {ApplicationConstants.ProductName} {ApplicationConstants.Version}{commit}\n");

            // Every build answers heartbeat, so it decides whether the app is up; version only exists in newer ones.
            var heartbeat = await context.Verbs.RunAsync(["heartbeat"], call, token);
            if (heartbeat.IsError)
            {
                text.Append($"Running app: {heartbeat.Text.Trim()}\n");
            }
            else
            {
                // An older build answers an unknown verb with its whole usage text, which says nothing useful here.
                var version = await context.Verbs.RunAsync(["version"], call, token);
                text.Append($"Running app: {(version.IsError ? "a build too old to report its version" : version.Text.Trim())}\n");
                text.Append(heartbeat.Text.Trim()).Append('\n');
            }

            // Writers, not the console: stdout carries the protocol.
            using var output = new StringWriter();
            using var error = new StringWriter();
            StatusCommand.Run([], context.RuntimeDir, context.MountInfoPath, output, error);
            text.Append("\nLaunch status:\n").Append(output.ToString()).Append(error.ToString());

            return new ToolResult(VerbResults.Cap(text.ToString(), context.Limits.MaxOutputChars), false);
        });

    private static McpTool AppLogErrors(McpToolContext context) => new(
        "app_log_errors",
        "Reads the warnings and errors from the running app's log file, newest last, with stack traces. " +
        "The time filter is approximate: the log stamps entries with the time since the app started.",
        [
            new ToolParam("minLevel", "The least severe level to include: warn (the default), error or fatal. info, debug and trace also work but are noisy."),
            new ToolParam("limit", $"The most entries to return, newest kept. Default {DefaultLogLimit}.", Type: "integer"),
            new ToolParam("sinceMinutes", "Only entries from the last this many minutes.", Type: "integer"),
        ],
        ReadOnly: true,
        (args, _) =>
        {
            if (context.MainLogPath is not { } path) return Task.FromResult(new ToolResult("Where the app writes its log is not known.", true));

            LogLevel level;
            switch (args.String("minLevel")?.ToLowerInvariant())
            {
                case null or "warn" or "warning": level = LogLevel.Warning; break;
                case "error": level = LogLevel.Error; break;
                case "fatal" or "critical": level = LogLevel.Critical; break;
                case "info": level = LogLevel.Information; break;
                case "debug": level = LogLevel.Debug; break;
                case "trace": level = LogLevel.Trace; break;
                case var other: return Task.FromResult(new ToolResult($"Unknown level '{other}'. Use warn, error, fatal, info, debug or trace.", true));
            }

            var limit = Math.Clamp(args.Int("limit") ?? DefaultLogLimit, 1, MaxLogLimit);
            TimeSpan? since = args.Int("sinceMinutes") is { } minutes && minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;

            return Task.Run(() =>
            {
                var text = LogReader.Read(path, level, limit, since, DateTime.Now);
                return new ToolResult(VerbResults.Cap(text, context.Limits.MaxOutputChars), false);
            });
        });
}
