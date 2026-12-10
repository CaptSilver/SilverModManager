namespace SilverModManager.App.Mcp;

/// <summary>The tools that change something. A read-only server does not offer them.</summary>
public static class MutatingTools
{
    internal static ToolParam WabbajackModlistParam(bool required) => new(
        "modlist", "The modlist: its name or id as wabbajack_list shows them, or the file name of its .wabbajack in the library." + (required ? "" : " Leave out for whichever batch ran last."),
        Required: required);

    private static readonly ToolParam GroupParam = new(
        "group", "The group's name as loadout groups lists it, or its id from the JSON when two groups share a name.", Required: true);

    internal static readonly ToolParam IniFileParam = new(
        "file", "The INI's file name as loadout_ini_list shows it, e.g. SkyrimVR.ini", Required: true);

    private static readonly ToolParam IniSectionParam = new("section", "The section, without brackets, e.g. Papyrus.", Required: true);

    private static readonly ToolParam IniKeyParam = new("key", "The key, e.g. bEnableLogging.", Required: true);

    private const string UndoNote = " Undo with loadout_revert. Find the loadout with loadouts_list.";

    public static IReadOnlyList<McpTool> Create(McpToolContext context) =>
    [
        VerbTool.Create(context, "loadout_apply",
            "Applies a loadout to its game folder, the same as the Apply button: files are added, changed and removed on disk. " +
            "Stopping the call does not stop the apply in the app. Find the loadout with loadouts_list.",
            readOnly: false, ["loadout", "synchronize"], takesLoadout: true, context.Limits.ApplyTimeout,
            emptyText: args => $"Applied {args.String("loadout")}."),
        VerbTool.Create(context, "loadout_group_enable",
            "Switches a mod group on in a loadout, the same as its switch on the Library page. Groups a collection or the game's install controls are left alone and named. " +
            "A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "group", "enable"], takesLoadout: true, context.Limits.ReadTimeout, options: [GroupParam]),
        VerbTool.Create(context, "loadout_group_disable",
            "Switches a mod group off in a loadout; its files stay. Groups a collection or the game's install controls are left alone and named. " +
            "A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "group", "disable"], takesLoadout: true, context.Limits.ReadTimeout, options: [GroupParam]),
        VerbTool.Create(context, "loadout_group_priority_set",
            "Moves a mod group to an index in the loadout's priority order, as dragging it on the Load Order page does. Index 0 loses and the last index wins; an index past the end is clamped. " +
            "A restore point is written first. Read the order with loadout_priority_list." + UndoNote,
            readOnly: false, ["loadout", "group", "priority", "set"], takesLoadout: true, context.Limits.ReadTimeout,
            options:
            [
                GroupParam,
                new ToolParam("index", "The index to move the group to, 0 or more.", Required: true, Type: "integer"),
            ]),
        VerbTool.Create(context, "loadout_plugins_set",
            "Puts the named plugins in the order given and leaves the others where they are: the first keeps its place and each following one goes just after the one before. " +
            "Nothing is written when a name is unknown or locked. A restore point is written first. Read the order with loadout_plugins_list." + UndoNote,
            readOnly: false, ["loadout", "plugins", "set"], takesLoadout: true, context.Limits.ReadTimeout,
            options: [new ToolParam("order", "Plugin file names separated by ';' in the order they should load, for example 'a.esp;b.esp'.", Required: true)]),
        VerbTool.Create(context, "loadout_plugins_sort",
            "Sorts a loadout's plugins with LOOT's masterlist, as the Sort with LOOT button does, and reports the outcome. " +
            "It reads plugin headers and hashes files, so it can take a while. A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "plugins", "sort"], takesLoadout: true, context.Limits.SlowReadTimeout),
        VerbTool.Create(context, "loadout_revert",
            "Puts a loadout back to one of its restore points, undoing what was changed after it (group switches, priority and plugin order, removed files). " +
            "List the numbers with loadout_revisions. Find the loadout with loadouts_list.",
            readOnly: false, ["loadout", "revert"], takesLoadout: true, context.Limits.ReadTimeout,
            options: [new ToolParam("revision", "The revision number from loadout_revisions.", Required: true, Type: "integer", CliName: "revisionNumber")],
            emptyText: args => $"Reverted {args.String("loadout")} to revision {args.Int("revision")}."),
        VerbTool.Create(context, "loadout_diagnostic_fix",
            "Runs a fix the Health Check offers, the same as its button. Read loadout_health_check first: each problem has an index and a list of fixes, and only a fix whose canRunHere is true can run here; " +
            "the others ask a question in the app and are refused. A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "diagnostic", "fix"], takesLoadout: true, context.Limits.SlowReadTimeout,
            options:
            [
                new ToolParam("diagnostic", "The problem's index from loadout_health_check, or its id when only one problem has it.", Required: true),
                new ToolParam("action", "The fix's id from loadout_health_check. Needed only when the problem offers several."),
            ],
            emptyText: args => $"Ran the fix on {args.String("loadout")}."),
        VerbTool.Create(context, "loadout_diagnostic_clear",
            "Clears what the Health Check offers to clear, such as old crash logs, then runs its checks again. It deletes files, with no restore point to undo it. Find the loadout with loadouts_list.",
            readOnly: false, ["loadout", "diagnostic", "clear"], takesLoadout: true, context.Limits.SlowReadTimeout),
        VerbTool.Create(context, "loadout_ini_set",
            "Sets one key in the loadout's own INI tweak, the same as the INI page's Settings tab: for example section Papyrus, key bEnableLogging, value 1 in SkyrimVR.ini. " +
            "The tweak is merged over the game's INI on the next Apply (run loadout_apply) and wins over any mod's or modlist's tweak, except keys the app sets itself, which are refused and named. " +
            "A value cannot start with '-'. A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "ini", "set"], takesLoadout: true, context.Limits.ReadTimeout,
            options: [IniFileParam, IniSectionParam, IniKeyParam, new ToolParam("value", "The new value, e.g. 1.", Required: true)]),
        VerbTool.Create(context, "loadout_ini_unset",
            "Removes one key from the loadout's own INI tweak, so the game's INI or a mod's tweak decides it again. A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "ini", "unset"], takesLoadout: true, context.Limits.ReadTimeout,
            options: [IniFileParam, IniSectionParam, IniKeyParam]),
        VerbTool.Create(context, "loadout_ini_replace",
            "Replaces the loadout's own INI tweak for one file with the text given, the same as saving the tweak editor on the INI page; " +
            "an empty text clears it so the game's INI and the mods' tweaks decide every key again. Read the current tweak with loadout_ini_show first. A restore point is written first." + UndoNote,
            readOnly: false, ["loadout", "ini", "replace"], takesLoadout: true, context.Limits.ReadTimeout,
            options: [IniFileParam, new ToolParam("text", "The whole tweak as INI text with sections and key=value lines; an empty string clears the tweak.", Required: true)]),
        VerbTool.Create(context, "settings_set",
            "Changes one app setting, the same as the Settings page, and says if a restart is needed for it to take effect. " +
            "Values are checked against the setting's type and rules. An empty value clears a text setting. " +
            "Find the keys with settings_list.",
            readOnly: false, ["settings", "set"], takesLoadout: false, context.Limits.ReadTimeout,
            options:
            [
                ReadOnlyTools.SettingKeyParam,
                new ToolParam("value", "The new value: true or false, a number, the name of an option, or text. It cannot start with '-'.", Required: true),
            ]),
        VerbTool.Create(context, "wabbajack_download",
            "Starts downloading a Wabbajack modlist's archives in the running app, the same as the Download button on the modlist's page, " +
            "and returns once the batch is under way with how many archives download automatically, need the browser, need hand work or are already there. " +
            "It needs the SilverModManager window to be open, because the batch goes on in the app and continues after a restart. Follow it with wabbajack_status. Find the modlists with wabbajack_list.",
            readOnly: false, ["wabbajack", "download"], takesLoadout: false, context.Limits.SlowReadTimeout,
            options: [WabbajackModlistParam(required: true)]),
        VerbTool.Create(context, "wabbajack_cancel",
            "Stops the Wabbajack modlist download that is running. It is not resumed after a restart.",
            readOnly: false, ["wabbajack", "cancel"], takesLoadout: false, context.Limits.ReadTimeout),
        VerbTool.Create(context, "database_backup",
            "Backs up the app's database next to itself, as a consistent copy taken while the app runs, and returns where it is, its size and which earlier backup it replaced. " +
            "It keeps exactly one backup and removes only one it made itself. The copy shares storage with the live database, so it guards against a bad update or edit, not against losing the disk. " +
            "It needs the SilverModManager window to be open. A backup the app took before an update's database changes is kept unless force is true.",
            readOnly: false, ["database", "backup"], takesLoadout: false, context.Limits.SlowReadTimeout,
            options: [new ToolParam("force", "true to replace a backup taken before an update's database changes with a copy of the updated database.", Type: "boolean")]),
        VerbTool.Create(context, "nexus_install",
            "Installs one Nexus Mods file into a loadout, as JSON: give modId for the mod's one main file, fileId for a specific file (nexus_files lists them), or both. " +
            "Only when the user asked for this install; do not chain installs on your own. " +
            "A file the app's library already holds installs for any account; a premium account downloads the rest. " +
            "A free account gets the file's page back in needsBrowser (exit code 2): the user clicks \"Download with manager\" there, the window reports the download, then call this again. " +
            "Stopping the call does not stop the download in the app. A restore point is written first." + UndoNote,
            readOnly: false, ["nexus", "install"], takesLoadout: true, context.Limits.ApplyTimeout, flags: ["--json"],
            reportedExitCodes: VerbTool.ExitTwoIsAResult,
            options:
            [
                new ToolParam("modId", "The mod's id on Nexus Mods, as nexus_search shows it.", Type: "integer"),
                new ToolParam("fileId", "The file's id, as nexus_files shows it. Needed when the mod has no single main file.", Type: "integer"),
            ]),
        VerbTool.Create(context, "fromsoft_merge_choice_set",
            "Makes one mod win a contested entry of a FromSoft loadout's merged file, whatever the load order says. Read the entries and their candidates with fromsoft_merge_choices_list first; " +
            "a mod that does not edit the entry, an entry nothing contests and binder members are refused. It takes effect on the next loadout_apply. A restore point is written first." + UndoNote,
            readOnly: false, ["fromsoft", "merge", "choices", "set"], takesLoadout: true, context.Limits.SlowReadTimeout,
            options:
            [
                new ToolParam("path", "The merged file, as fromsoft_merge_choices_list spells it.", Required: true),
                new ToolParam("entry", "The entry's key from fromsoft_merge_choices_list, e.g. param:12/3400, fmg:1/10 or tpf:icon.", Required: true),
                new ToolParam("winner", "The mod that should win: its group name as loadout groups lists it, or its id when two groups share a name.", Required: true),
            ]),
        VerbTool.Create(context, "fromsoft_merge_choice_clear",
            "Removes a merge choice so the load order decides that entry again: give path and entry for one, or all true for every choice of the loadout (with path, only that file's). " +
            "It takes effect on the next loadout_apply. A restore point is written first." + UndoNote,
            readOnly: false, ["fromsoft", "merge", "choices", "clear"], takesLoadout: true, context.Limits.ReadTimeout,
            options:
            [
                new ToolParam("path", "The merged file; with entry it names one choice, with all it limits the removal to that file."),
                new ToolParam("entry", "The entry's key from fromsoft_merge_choices_list."),
                new ToolParam("all", "true to remove every choice instead of one.", Type: "boolean"),
            ]),
        VerbTool.Create(context, "game_launch",
            "Applies a loadout and starts its game, the same as the Play button, and returns once the launch is under way, not when the game exits. " +
            "It needs the SilverModManager window to be open. Check app_status afterwards for the game process. Find the loadout with loadouts_list.",
            readOnly: false, ["loadout", "launch"], takesLoadout: true, context.Limits.SlowReadTimeout),
    ];
}
