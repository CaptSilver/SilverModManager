using System.Text.Json.Nodes;
using FluentAssertions;
using SilverModManager.App.Mcp;
using SilverModManager.SingleProcess;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// Tools run verbs in a main process through the real server and client, and the result says what happened in words
/// the model can act on: the verb's own text, never a stack trace.
/// </summary>
public sealed class McpForwardedToolTests : IAsyncDisposable
{
    private const int TimeoutMs = 120_000;

    private readonly McpTestHost _host = new();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private async Task<IReadOnlyList<McpTool>> ToolsAsync(McpLimits? limits = null) =>
        McpToolTable.Create(_host.Context(await _host.StartMainAsync(), limits), readOnly: false);

    private static JsonObject Loadout(string value) => new() { ["loadout"] = value };

    [Fact(Timeout = TimeoutMs)]
    public async Task ASuccessfulVerb_ReturnsItsCapturedText()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadouts_list");

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("Id Name\n1a2b Elden Ring\njson=True\n");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AJsonReport_RoundTripsByteForByte_AndGetsTheLoadoutAndJsonFlags()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_merge_report", Loadout("elden-ring/main"));

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("{\"loadout\":\"elden-ring/main\",\"json\":true}\n");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheSettingsTools_PassTheirArgumentsAsOptions()
    {
        var tools = await ToolsAsync();

        (await McpTestHost.CallAsync(tools, "settings_list")).Text.Trim().Should().Be("settings list json=True");
        (await McpTestHost.CallAsync(tools, "settings_get", new JsonObject { ["key"] = "HttpProxySettings.HttpProxy" })).Text.Trim()
            .Should().Be("get key=HttpProxySettings.HttpProxy");
        (await McpTestHost.CallAsync(tools, "settings_set", new JsonObject { ["key"] = "HttpProxySettings.HttpProxy", ["value"] = "http://127.0.0.1:8888" })).Text.Trim()
            .Should().Be("set key=HttpProxySettings.HttpProxy value=[http://127.0.0.1:8888]");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheNexusSearchTool_PassesJsonAndAdultOnlyWhenTrue()
    {
        var tools = await ToolsAsync();

        var adult = await McpTestHost.CallAsync(tools, "nexus_search",
            new JsonObject { ["loadout"] = "cyberpunk/main", ["query"] = "tweaks", ["page"] = 2, ["adult"] = true });
        var plain = await McpTestHost.CallAsync(tools, "nexus_search", Loadout("cyberpunk/main"));
        var notAdult = await McpTestHost.CallAsync(tools, "nexus_search", new JsonObject { ["loadout"] = "cyberpunk/main", ["adult"] = false });

        adult.Text.Trim().Should().Be("nexus search loadout=cyberpunk/main query=tweaks sort= page=2 adult=True json=True");
        plain.Text.Trim().Should().Be("nexus search loadout=cyberpunk/main query= sort= page= adult=False json=True");
        notAdult.Text.Should().Contain("adult=False");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheMergeChoiceTools_PassTheirArguments_AndAllOnlyWhenTrue()
    {
        var tools = await ToolsAsync();

        var list = await McpTestHost.CallAsync(tools, "fromsoft_merge_choices_list", new JsonObject { ["loadout"] = "elden-ring/main", ["path"] = "regulation.bin" });
        var set = await McpTestHost.CallAsync(tools, "fromsoft_merge_choice_set",
            new JsonObject { ["loadout"] = "elden-ring/main", ["path"] = "regulation.bin", ["entry"] = "param:1/2", ["winner"] = "Alpha" });
        var clearOne = await McpTestHost.CallAsync(tools, "fromsoft_merge_choice_clear",
            new JsonObject { ["loadout"] = "elden-ring/main", ["path"] = "regulation.bin", ["entry"] = "param:1/2" });
        var clearAll = await McpTestHost.CallAsync(tools, "fromsoft_merge_choice_clear", new JsonObject { ["loadout"] = "elden-ring/main", ["all"] = true });

        list.Text.Trim().Should().Be("choices list loadout=elden-ring/main path=regulation.bin json=True");
        set.Text.Trim().Should().Be("choices set loadout=elden-ring/main path=regulation.bin entry=param:1/2 winner=Alpha");
        clearOne.Text.Trim().Should().Be("choices clear loadout=elden-ring/main path=regulation.bin entry=param:1/2 all=False");
        clearAll.Text.Trim().Should().Be("choices clear loadout=elden-ring/main path= entry= all=True");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheNexusFilesTool_PassesTheModIdAndJson()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "nexus_files", new JsonObject { ["loadout"] = "cyberpunk/main", ["modId"] = 107 });

        result.Text.Trim().Should().Be("nexus files loadout=cyberpunk/main modId=107 json=True");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheNexusInstallTool_PassesTheIds()
    {
        var tools = await ToolsAsync();

        var byMod = await McpTestHost.CallAsync(tools, "nexus_install", new JsonObject { ["loadout"] = "cyberpunk/main", ["modId"] = 107 });
        var byFile = await McpTestHost.CallAsync(tools, "nexus_install", new JsonObject { ["loadout"] = "cyberpunk/main", ["modId"] = 107, ["fileId"] = 5 });

        byMod.Text.Trim().Should().Be("nexus install loadout=cyberpunk/main modId=107 fileId= json=True");
        byFile.Text.Trim().Should().Be("nexus install loadout=cyberpunk/main modId=107 fileId=5 json=True");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheNexusInstallTool_ReturnsExitTwoAsAResult()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "nexus_install", new JsonObject { ["loadout"] = "free", ["modId"] = 107 });

        result.IsError.Should().BeFalse();
        result.Text.Should().EndWith("exit code 2");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheWabbajackTools_PassTheModlistAndLeaveOutAnOptionalOneThatWasNotGiven()
    {
        var tools = await ToolsAsync();

        (await McpTestHost.CallAsync(tools, "wabbajack_list")).Text.Trim().Should().Be("wabbajack list json=True");
        (await McpTestHost.CallAsync(tools, "wabbajack_download", new JsonObject { ["modlist"] = "Skyrim list" })).Text.Trim().Should().Be("download modlist=[Skyrim list]");
        (await McpTestHost.CallAsync(tools, "wabbajack_status")).Text.Trim().Should().Be("status modlist=[] json=True");
        (await McpTestHost.CallAsync(tools, "wabbajack_status", new JsonObject { ["modlist"] = "Skyrim list" })).Text.Trim().Should().Be("status modlist=[Skyrim list] json=True");
        (await McpTestHost.CallAsync(tools, "wabbajack_cancel")).Text.Trim().Should().Be("cancel");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheDatabaseTools_RunTheDatabaseVerbs_AndPassForceOnlyWhenTrue()
    {
        var tools = await ToolsAsync();

        (await McpTestHost.CallAsync(tools, "database_backup")).Text.Trim().Should().Be("database backup force=False");
        (await McpTestHost.CallAsync(tools, "database_backup", new JsonObject { ["force"] = true })).Text.Trim().Should().Be("database backup force=True");
        (await McpTestHost.CallAsync(tools, "database_backups")).Text.Trim().Should().Be("database backups json=True");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task SettingsSet_AcceptsAnEmptyValueToClearASetting()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "settings_set", new JsonObject { ["key"] = "HttpProxySettings.HttpProxy", ["value"] = "" });

        result.IsError.Should().BeFalse();
        result.Text.Trim().Should().Be("set key=HttpProxySettings.HttpProxy value=[]");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AHealPlan_AlwaysRunsAsADryRun()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_heal_plan", Loadout("abc"));

        result.Text.Should().Be("dry-run=True loadout=abc\n");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task ExitCodeOneFromAReportTool_IsNotAnError_AndSaysTheCode()
    {
        var merge = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_merge_report", Loadout("refused-merge"));
        var heal = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_heal_plan", Loadout("refuse-step"));

        merge.IsError.Should().BeFalse();
        merge.Text.Should().Contain("\"loadout\":\"refused-merge\"").And.Contain("exit code 1");
        heal.IsError.Should().BeFalse();
        heal.Text.Should().Contain("exit code 1");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task ExitCodeOneFromAnotherReadTool_IsAnError_WithTheVerbsText()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_vanilla_list", Loadout("failing"));

        result.IsError.Should().BeTrue();
        result.Text.Trim().Should().Be("That loadout is not a FromSoft game.");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task ARefusalFromAMutatingTool_IsAnError_WithTheRefusalAndNothingElse()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_apply", Loadout("refuse"));

        result.IsError.Should().BeTrue();
        result.Text.Trim().Should().Be("The game is still running. Close it and try again.");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AnApplyThatPrintsNothing_ReportsThatItApplied()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_apply", Loadout("elden-ring/main"));

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("Applied elden-ring/main.");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task GamesList_AsksForJson()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "games_list");

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("[{\"store\":\"Steam\",\"name\":\"Elden Ring\"}]\n");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheHealthCheck_RunsTheChecksAgain_AndAsksForJson()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_health_check", Loadout("elden-ring/main"));

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("{\"loadout\":\"elden-ring/main\",\"refresh\":true,\"json\":true}\n");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task GameLaunch_ReturnsTheVerbsText()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "game_launch", Loadout("elden-ring/main"));

        result.IsError.Should().BeFalse();
        result.Text.Trim().Should().Be("launch in progress for elden-ring/main");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task GameLaunch_WithoutTheWindow_IsAnError_WithTheRefusal()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "game_launch", Loadout("no-window"));

        result.IsError.Should().BeTrue();
        result.Text.Should().Contain("needs the SilverModManager window");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task ACrash_IsAnError_WithAPointerToTheLogAndNoStackTrace()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "doctor");

        result.IsError.Should().BeTrue();
        result.Text.Should().Contain("Details are in the log at").And.NotContain("   at ").And.NotContain("InvalidOperationException");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AVerbThatNeverAnswers_IsAnErrorOnceTheToolsTimeoutPasses()
    {
        var quick = new McpLimits(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300), 10_000);

        var result = await McpTestHost.CallAsync(await ToolsAsync(quick), "loadout_vanilla_list", Loadout("slow"));

        result.IsError.Should().BeTrue();
        result.Text.Should().Contain("did not answer within").And.Contain("may still be running");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task LongOutput_IsCut_AndSaysSo()
    {
        var small = McpLimits.Default with { MaxOutputChars = 1_000 };

        var result = await McpTestHost.CallAsync(await ToolsAsync(small), "loadout_vanilla_list", Loadout("big"));

        result.Text.Length.Should().BeLessThan(1_300);
        result.Text.Should().Contain("cut");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task WithNoMainProcess_ASingleSentenceSaysSilverModManagerIsNotRunning()
    {
        var tools = McpToolTable.Create(_host.Context(_host.ClientWithoutMain()), readOnly: false);

        var result = await McpTestHost.CallAsync(tools, "loadouts_list");

        result.IsError.Should().BeTrue();
        result.Text.Should().Contain("SilverModManager is not running").And.NotContain("No main process").And.NotContain("   at ");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task WithAHeadlessMain_TheRefusalSaysWhyAndIsAnError()
    {
        _host.ClaimMain(MainKind.HeadlessRun);
        var tools = McpToolTable.Create(_host.Context(_host.ClientWithoutMain()), readOnly: false);

        var result = await McpTestHost.CallAsync(tools, "loadouts_list");

        result.IsError.Should().BeTrue();
        result.Text.Should().Contain("A game is running through SilverModManager");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AppStatus_WithAMainRunning_ReportsTheVersionsAndTheHeartbeat()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "app_status");

        result.IsError.Should().BeFalse();
        result.Text.Should().Contain("SilverModManager 9.9.9 (abc1234)").And.Contain("ProcessId: 4242");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AppStatus_WithAnOlderMainThatHasNoVersionVerb_StillReportsTheHeartbeat()
    {
        await using var olderMain = new McpTestHost(withVersionVerb: false);
        var tools = McpToolTable.Create(olderMain.Context(await olderMain.StartMainAsync()), readOnly: false);

        var result = await McpTestHost.CallAsync(tools, "app_status");

        result.IsError.Should().BeFalse();
        result.Text.Should().Contain("ProcessId: 4242").And.Contain("too old to report its version")
            .And.NotContain("SilverModManager is not running").And.NotContain("Usage:");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task WithNoTokenFile_AToolCallIsAnErrorThatSaysSo()
    {
        await using var main = new McpTestHost();
        var client = await main.StartMainAsync();
        foreach (var token in Directory.EnumerateFiles(main.Directory, "*.token")) File.Delete(token);
        var tools = McpToolTable.Create(main.Context(client), readOnly: false);

        var result = await McpTestHost.CallAsync(tools, "games_list");

        result.IsError.Should().BeTrue();
        result.Text.Should().Contain("left no access token");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task AppStatus_WithNoMain_StillAnswers_AndSaysTheAppIsNotRunning()
    {
        var tools = McpToolTable.Create(_host.Context(_host.ClientWithoutMain()), readOnly: false);

        var result = await McpTestHost.CallAsync(tools, "app_status");

        result.IsError.Should().BeFalse();
        result.Text.Should().Contain("SilverModManager is not running");
    }

    [Fact]
    public void TheTestHost_KeepsEverythingUnderTheTempFolder_NeverTheUsersHome()
    {
        var home = Environment.GetEnvironmentVariable("HOME");

        Path.GetFullPath(_host.Directory).Should().StartWith(TestScratch.SocketRoot(Path.GetTempPath()));
        if (!string.IsNullOrEmpty(home) && !Path.GetTempPath().StartsWith(home)) _host.Directory.Should().NotStartWith(home);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheLoadoutOrderTools_PassTheirArgumentsAsOptions()
    {
        var tools = await ToolsAsync();
        var group = new JsonObject { ["loadout"] = "elden-ring/main", ["group"] = "Plain Mod" };

        (await McpTestHost.CallAsync(tools, "loadout_group_enable", group)).Text.Trim().Should().Be("enable loadout=elden-ring/main group=[Plain Mod]");
        (await McpTestHost.CallAsync(tools, "loadout_group_disable", group)).Text.Trim().Should().Be("disable loadout=elden-ring/main group=[Plain Mod]");
        (await McpTestHost.CallAsync(tools, "loadout_group_priority_set", new JsonObject { ["loadout"] = "elden-ring/main", ["group"] = "Plain Mod", ["index"] = 3 })).Text.Trim()
            .Should().Be("priority set loadout=elden-ring/main group=[Plain Mod] index=3");
        (await McpTestHost.CallAsync(tools, "loadout_priority_list", Loadout("elden-ring/main"))).Text.Trim().Should().Be("priority list loadout=elden-ring/main json=True");
        (await McpTestHost.CallAsync(tools, "loadout_plugins_list", Loadout("elden-ring/main"))).Text.Trim().Should().Be("plugins list loadout=elden-ring/main json=True");
        (await McpTestHost.CallAsync(tools, "loadout_plugins_set", new JsonObject { ["loadout"] = "elden-ring/main", ["order"] = "a.esp;b.esp" })).Text.Trim()
            .Should().Be("plugins set loadout=elden-ring/main order=[a.esp;b.esp]");
        (await McpTestHost.CallAsync(tools, "loadout_plugins_sort", Loadout("elden-ring/main"))).Text.Trim().Should().Be("plugins sort loadout=elden-ring/main");
        (await McpTestHost.CallAsync(tools, "loadout_revisions", Loadout("elden-ring/main"))).Text.Trim().Should().Be("revisions loadout=elden-ring/main json=True");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task LoadoutRevert_PassesTheRevisionUnderTheVerbsOptionName()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_revert", new JsonObject { ["loadout"] = "elden-ring/main", ["revision"] = 4 });

        result.IsError.Should().BeFalse();
        result.Text.Trim().Should().Be("revert loadout=elden-ring/main revisionNumber=4");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task LoadoutPluginsList_OnAGameWithoutPlugins_IsAnAnswerNotAFailure()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_plugins_list", Loadout("no-plugins"));

        result.IsError.Should().BeFalse();
        result.Text.Should().Contain("This game has no plugin order.");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task TheIniTools_PassTheFileSectionKeyAndValueAsOptions()
    {
        var tools = await ToolsAsync();
        JsonObject Args(Action<JsonObject> add)
        {
            var args = Loadout("skyrim/main");
            args["file"] = "SkyrimVR.ini";
            add(args);
            return args;
        }

        (await McpTestHost.CallAsync(tools, "loadout_ini_list", Loadout("skyrim/main"))).Text.Trim().Should().Be("ini list loadout=skyrim/main json=True");
        (await McpTestHost.CallAsync(tools, "loadout_ini_show", Args(_ => { }))).Text.Trim().Should().Be("ini show loadout=skyrim/main file=[SkyrimVR.ini] part=[] layer=[]");
        (await McpTestHost.CallAsync(tools, "loadout_ini_show", Args(a => { a["part"] = "tweak"; }))).Text.Trim().Should().Be("ini show loadout=skyrim/main file=[SkyrimVR.ini] part=[tweak] layer=[]");
        (await McpTestHost.CallAsync(tools, "loadout_ini_show", Args(a => { a["layer"] = "ab12"; }))).Text.Trim().Should().Be("ini show loadout=skyrim/main file=[SkyrimVR.ini] part=[] layer=[ab12]");
        (await McpTestHost.CallAsync(tools, "loadout_ini_set", Args(a => { a["section"] = "Papyrus"; a["key"] = "bEnableLogging"; a["value"] = "1"; }))).Text.Trim()
            .Should().Be("ini set loadout=skyrim/main file=[SkyrimVR.ini] section=[Papyrus] key=[bEnableLogging] value=[1]");
        (await McpTestHost.CallAsync(tools, "loadout_ini_unset", Args(a => { a["section"] = "Papyrus"; a["key"] = "bEnableLogging"; }))).Text.Trim()
            .Should().Be("ini unset loadout=skyrim/main file=[SkyrimVR.ini] section=[Papyrus] key=[bEnableLogging]");
        (await McpTestHost.CallAsync(tools, "loadout_ini_replace", Args(a => { a["text"] = ""; }))).Text.Trim()
            .Should().Be("ini replace loadout=skyrim/main file=[SkyrimVR.ini] text=[]");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task ShowingATweakThatDoesNotExistAnswersInWords()
    {
        var result = await McpTestHost.CallAsync(await ToolsAsync(), "loadout_ini_show",
            new JsonObject { ["loadout"] = "no-tweak", ["file"] = "Skyrim.ini", ["part"] = "tweak" });

        result.IsError.Should().BeFalse();
        result.Text.Should().Be("The loadout has no tweak of Skyrim.ini.");
    }
}
