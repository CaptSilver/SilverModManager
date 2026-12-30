using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.RedEngine.Cyberpunk2077;
using SilverModManager.Games.RedEngine.Cyberpunk2077.Models;
using SilverModManager.Games.RedEngine.ModInstallers;
using SilverModManager.Games.TestFramework;
using NexusMods.Paths;
using SilverModManager.Sdk.Errors;
using SilverModManager.StandardGameLocators.TestHelpers;
using Xunit;

namespace SilverModManager.Games.RedEngine.Tests.LibraryArchiveInstallerTests;

public class RedModInstallerTests(ITestOutputHelper outputHelper) : ALibraryArchiveInstallerTests<PathBasedInstallerTests, Cyberpunk2077Game>(outputHelper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddRedEngineGames()
            .AddUniversalGameLocator<Cyberpunk2077Game>(new Version("1.6.1"));
    }
    
    [Theory]
    [InlineData("several_red_mods.7z")]
    [InlineData("one_mod.7z")]
    public async Task CanInstallRedMod(string filename)
    {
        var fullPath = FileSystem.GetKnownPath(KnownPath.EntryDirectory).Combine("LibraryArchiveInstallerTests/Resources/" + filename);

        var loadout = await CreateLoadout();
        var libraryArchive = await RegisterLocalArchive(fullPath);
        var group = await Install(typeof(RedModInstaller), loadout, libraryArchive);
        
        await VerifyGroup(libraryArchive, group).UseParameters(filename);
    }

    [Fact]
    public async Task MalformedInfoJsonFailsInstallInsteadOfFallingThrough()
    {
        var loadout = await CreateLoadout();
        var archive = await AddArchiveWithContents(
            "broken_redmod.zip",
            ("my_mod/info.json", "{ not valid json"),
            ("my_mod/archives/my_mod.archive", "data"));

        var act = async () => await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout.LoadoutId);

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("broken_redmod.zip");
        ex.Message.Should().Contain("my_mod/info.json");
    }

    [Fact]
    public async Task NullInfoJsonFailsInstallInsteadOfFallingThrough()
    {
        var loadout = await CreateLoadout();
        var archive = await AddArchiveWithContents(
            "null_redmod.zip",
            ("null_mod/info.json", "null"),
            ("null_mod/archives/null_mod.archive", "data"));

        var act = async () => await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout.LoadoutId);

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("null_redmod.zip");
        ex.Message.Should().Contain("null_mod/info.json");
    }

    [Fact]
    public async Task MultiRedModArchiveWithOneMalformedInfoJsonFailsInstall()
    {
        var loadout = await CreateLoadout();
        var archive = await AddArchiveWithContents(
            "mixed_redmods.zip",
            ("good_mod/info.json", """{"name":"Good Mod","version":"1.0"}"""),
            ("good_mod/archives/good.archive", "good"),
            ("bad_mod/info.json", "{ broken"),
            ("bad_mod/archives/bad.archive", "bad"));

        var act = async () => await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout.LoadoutId);

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("mixed_redmods.zip");
        ex.Message.Should().Contain("bad_mod/info.json");
    }
}
