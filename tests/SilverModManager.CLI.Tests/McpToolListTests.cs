using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.App.Mcp;

namespace SilverModManager.CLI.Tests;

public sealed class McpToolListTests : IAsyncDisposable
{
    private readonly McpTestHost _host = new();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private IReadOnlyList<McpTool> Tools(bool readOnly) => McpToolTable.Create(_host.Context(_host.ClientWithoutMain()), readOnly);

    [Fact]
    public void AFullServer_ListsTheReadOnlyAndTheMutatingTools()
    {
        Tools(readOnly: false).Select(t => t.Name).Should().BeEquivalentTo(
            "app_status", "app_log_errors", "loadouts_list", "loadout_merge_report", "loadout_vanilla_list", "loadout_heal_plan", "doctor", "games_list", "loadout_health_check", "settings_list", "settings_get", "settings_set", "loadout_apply", "game_launch",
            "wabbajack_list", "wabbajack_status", "wabbajack_download", "wabbajack_cancel",
            "database_backup", "database_backups",
            "loadout_revisions", "loadout_priority_list", "loadout_plugins_list",
            "loadout_group_enable", "loadout_group_disable", "loadout_group_priority_set", "loadout_plugins_set", "loadout_plugins_sort", "loadout_revert",
            "loadout_ini_list", "loadout_ini_show", "loadout_ini_set", "loadout_ini_unset", "loadout_ini_replace",
            "loadout_diagnostic_fix", "loadout_diagnostic_clear",
            "nexus_search", "nexus_files", "nexus_install",
            "fromsoft_merge_choices_list", "fromsoft_merge_choice_set", "fromsoft_merge_choice_clear");
    }

    [Fact]
    public void AReadOnlyServer_LeavesOutTheToolsThatChangeAnything()
    {
        var names = Tools(readOnly: true).Select(t => t.Name).ToList();

        names.Should().NotContain("loadout_apply").And.NotContain("game_launch").And.NotContain("settings_set")
            .And.NotContain("wabbajack_download").And.NotContain("wabbajack_cancel").And.NotContain("database_backup");
        names.Should().Contain(["wabbajack_list", "wabbajack_status", "database_backups"]);
        names.Should().Contain(["loadout_revisions", "loadout_priority_list", "loadout_plugins_list"]);
        Tools(readOnly: true).Should().OnlyContain(t => t.ReadOnly);
    }

    [Fact]
    public void TheHealthCheckTool_SaysItReturnsTheIndexAndTheFixesTheFixToolTakes()
    {
        var description = Tools(readOnly: true).Single(t => t.Name == "loadout_health_check").Description;

        description.Should().Contain("index").And.Contain("fixes").And.Contain("canRunHere").And.Contain("loadout_diagnostic_fix");
    }

    [Fact]
    public void AReadOnlyServer_LeavesOutTheLoadoutOrderToolsThatWrite()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().NotContain(
            ["loadout_group_enable", "loadout_group_disable", "loadout_group_priority_set", "loadout_plugins_set", "loadout_plugins_sort", "loadout_revert"]);
    }

    [Fact]
    public void EveryMutatingToolIsMarkedAsNotReadOnly_AndNoReadOnlyToolIsMutating()
    {
        var all = Tools(readOnly: false);

        all.Where(t => !t.ReadOnly).Select(t => t.Name).Should().BeEquivalentTo(
            "settings_set", "loadout_apply", "game_launch", "wabbajack_download", "wabbajack_cancel", "database_backup",
            "loadout_group_enable", "loadout_group_disable", "loadout_group_priority_set", "loadout_plugins_set", "loadout_plugins_sort", "loadout_revert",
            "loadout_ini_set", "loadout_ini_unset", "loadout_ini_replace", "loadout_diagnostic_fix", "loadout_diagnostic_clear", "nexus_install", "fromsoft_merge_choice_set", "fromsoft_merge_choice_clear");
    }

    [Fact]
    public void AReadOnlyServer_LeavesOutTheHealthCheckToolsThatWrite()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().NotContain(["loadout_diagnostic_fix", "loadout_diagnostic_clear"]);
    }

    [Fact]
    public void TheHealthCheckFixTool_TakesTheDiagnosticAndAnOptionalAction()
    {
        var tool = Tools(readOnly: false).Single(t => t.Name == "loadout_diagnostic_fix");

        tool.Params.Select(p => (p.Name, p.Required)).Should().Equal(("loadout", true), ("diagnostic", true), ("action", false));
    }

    [Fact]
    public void AReadOnlyServer_LeavesOutTheIniToolsThatWrite()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().NotContain(["loadout_ini_set", "loadout_ini_unset", "loadout_ini_replace"]);
    }

    [Fact]
    public void AReadOnlyServer_OffersToReadTheInis()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().Contain(["loadout_ini_list", "loadout_ini_show"]);
    }

    [Fact]
    public void TheIniToolsTakeTheFileAndTheKeyAsRequiredArguments()
    {
        var tools = Tools(readOnly: false).ToDictionary(t => t.Name);

        tools["loadout_ini_list"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("loadout", true));
        tools["loadout_ini_show"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("loadout", true), ("file", true), ("part", false), ("layer", false));
        tools["loadout_ini_set"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("loadout", true), ("file", true), ("section", true), ("key", true), ("value", true));
        tools["loadout_ini_unset"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("loadout", true), ("file", true), ("section", true), ("key", true));
        tools["loadout_ini_replace"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("loadout", true), ("file", true), ("text", true));
        tools["loadout_ini_set"].Description.Should().Contain("Papyrus").And.Contain("loadout_apply");
        tools["loadout_ini_replace"].Description.Should().Contain("loadout_ini_show");
        tools["loadout_ini_show"].Description.Should().Contain("loadout_ini_list");
    }

    [Fact]
    public void AReadOnlyServer_OffersGamesAndTheHealthCheck()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().Contain(["games_list", "loadout_health_check"]);
    }

    [Fact]
    public void AReadOnlyServer_OffersToSearchNexusAndListAModsFiles()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().Contain(["nexus_search", "nexus_files"]);
    }

    [Fact]
    public void TheNexusSearchTool_SaysOnlyWhenTheUserAsked()
    {
        var tool = Tools(readOnly: true).Single(t => t.Name == "nexus_search");

        tool.Description.Should().Contain("Only when the user asked for this search").And.Contain("do not page through the catalog");
        tool.Params.Select(p => (p.Name, p.Type, p.Required)).Should().Equal(
            ("loadout", "string", true), ("query", "string", false), ("sort", "string", false), ("page", "integer", false), ("adult", "boolean", false));
    }

    [Fact]
    public void TheNexusFilesTool_TakesTheModIdAsARequiredInteger()
    {
        var tool = Tools(readOnly: true).Single(t => t.Name == "nexus_files");

        tool.Params.Select(p => (p.Name, p.Type, p.Required)).Should().Equal(("loadout", "string", true), ("modId", "integer", true));
    }

    [Fact]
    public void AReadOnlyServer_LeavesOutNexusInstall()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().NotContain("nexus_install");
    }

    [Fact]
    public void TheNexusInstallTool_SaysOnlyWhenTheUserAskedAndWhatAFreeAccountGets()
    {
        var tool = Tools(readOnly: false).Single(t => t.Name == "nexus_install");

        tool.ReadOnly.Should().BeFalse();
        tool.Description.Should().Contain("Only when the user asked for this install").And.Contain("chain installs")
            .And.Contain("Stopping the call does not stop the download").And.Contain("needsBrowser").And.Contain("loadout_revert");
        tool.Params.Select(p => (p.Name, p.Type, p.Required)).Should().Equal(("loadout", "string", true), ("modId", "integer", false), ("fileId", "integer", false));
    }

    [Fact]
    public void AReadOnlyServer_ListsMergeChoicesButCannotChangeThem()
    {
        var names = Tools(readOnly: true).Select(t => t.Name).ToList();

        names.Should().Contain("fromsoft_merge_choices_list").And.NotContain(["fromsoft_merge_choice_set", "fromsoft_merge_choice_clear"]);
        Tools(readOnly: true).Single(t => t.Name == "fromsoft_merge_choices_list").Params.Select(p => (p.Name, p.Type, p.Required))
            .Should().Equal(("loadout", "string", true), ("path", "string", false));
    }

    [Fact]
    public void TheMergeChoiceWriteTools_TakeTheirArgumentsAndPointAtRevert()
    {
        var all = Tools(readOnly: false);
        var set = all.Single(t => t.Name == "fromsoft_merge_choice_set");
        var clear = all.Single(t => t.Name == "fromsoft_merge_choice_clear");

        set.Params.Select(p => (p.Name, p.Type, p.Required)).Should().Equal(("loadout", "string", true), ("path", "string", true), ("entry", "string", true), ("winner", "string", true));
        clear.Params.Select(p => (p.Name, p.Type, p.Required)).Should().Equal(("loadout", "string", true), ("path", "string", false), ("entry", "string", false), ("all", "boolean", false));
        set.Description.Should().Contain("loadout_revert").And.Contain("fromsoft_merge_choices_list");
        clear.Description.Should().Contain("loadout_revert");
    }

    [Fact]
    public void AReadOnlyServer_OffersToReadSettings()
    {
        Tools(readOnly: true).Select(t => t.Name).Should().Contain(["settings_list", "settings_get"]);
    }

    [Fact]
    public void TheSettingsToolsTakeTheKeyAndTheValueAsRequiredArguments()
    {
        var tools = Tools(readOnly: false).ToDictionary(t => t.Name);

        tools["settings_list"].Params.Should().BeEmpty();
        tools["settings_get"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("key", true));
        tools["settings_set"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("key", true), ("value", true));
        tools["settings_get"].Description.Should().Contain("settings_list");
    }

    [Fact]
    public void TheWabbajackToolsTakeTheModlistAndOnlyStatusMayLeaveItOut()
    {
        var tools = Tools(readOnly: false).ToDictionary(t => t.Name);

        tools["wabbajack_download"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("modlist", true));
        tools["wabbajack_status"].Params.Select(p => (p.Name, p.Required)).Should().Equal(("modlist", false));
        tools["wabbajack_list"].Params.Should().BeEmpty();
        tools["wabbajack_cancel"].Params.Should().BeEmpty();
        tools["wabbajack_download"].Description.Should().Contain("wabbajack_list").And.Contain("wabbajack_status");
    }

    [Fact]
    public void EveryLoadoutToolRequiresALoadout_AndPointsToLoadoutsList()
    {
        foreach (var tool in Tools(readOnly: false).Where(t => t.Params.Any(p => p.Name == "loadout")))
        {
            tool.Params.Single(p => p.Name == "loadout").Required.Should().BeTrue(tool.Name);
            tool.Description.Should().Contain("loadouts_list", tool.Name);
        }
    }

    [Fact]
    public async Task OnAReadOnlyServer_CallingLoadoutApply_IsAnUnknownToolError()
    {
        var server = new JsonRpcStdioServer(Tools(readOnly: true), NullLogger.Instance, "t", "1");
        using var output = new MemoryStream();

        await server.RunAsync(
            new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"loadout_apply","arguments":{"loadout":"x"}}}""" + "\n"),
            output, CancellationToken.None);

        var reply = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(output.ToArray()).Trim())!;
        reply["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
        reply["error"]!["message"]!.GetValue<string>().Should().Contain("loadout_apply");
    }
}
