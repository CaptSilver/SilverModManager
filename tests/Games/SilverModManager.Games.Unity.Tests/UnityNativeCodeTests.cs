using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Games;
using SilverModManager.Games.Unity.BepInEx;
using SilverModManager.Games.Unity.MelonLoader;
using SilverModManager.Games.Unity.Tests.Fixtures;
using SilverModManager.Sdk.Games;

namespace SilverModManager.Games.Unity.Tests;

public class UnityNativeCodeTests(ITestOutputHelper outputHelper) : AUnityInstallerTests<UnityNativeCodeTests>(outputHelper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
        => base.AddServices(services).AddUnityGames();

    private IGameNativeCode BepInExNative => ServiceProvider.GetServices<IGame>().OfType<UnityGame>().First(g => g.Loader is BepInExLoader);

    private IGameNativeCode MelonLoaderNative => ServiceProvider.GetServices<IGame>().OfType<UnityGame>().First(g => g.Loader is MelonLoaderLoader);

    [Theory]
    [InlineData("winhttp.dll", NativeCodeRole.LoaderRuntime)]
    [InlineData("BepInEx/core/0Harmony.dll", NativeCodeRole.LoaderRuntime)]
    [InlineData("BepInEx/plugins/Mod.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("BepInEx/plugins/Sub/Mod.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("BepInEx/patchers/Patcher.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("BepInEx/patchers/Sub/Patcher.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("BepInEx/monomod/Mod.mm.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("BepInEx/monomod/Sub/Mod.mm.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("BepInEx/patchers/x.cfg", null)]
    [InlineData("BepInEx/monomod/x.cfg", null)]
    [InlineData("BepInEx/config/x.cfg", null)]
    [InlineData("Sub/winhttp.dll", null)]
    public void RoleOf_SplitsTheRuntimeFromItsPlugins(string path, NativeCodeRole? role)
    {
        BepInExNative.RoleOf(new GamePath(LocationId.Game, path)).Should().Be(role);
    }

    [Fact]
    public void HooksGameCodeIsUnchanged()
    {
        BepInExNative.HooksGameCode(new GamePath(LocationId.Game, "winhttp.dll")).Should().BeFalse();
        BepInExNative.HooksGameCode(new GamePath(LocationId.Game, "BepInEx/plugins/Mod.dll")).Should().BeTrue();
        BepInExNative.HooksGameCode(new GamePath(LocationId.Game, "BepInEx/patchers/Patcher.dll")).Should().BeTrue();
        BepInExNative.HooksGameCode(new GamePath(LocationId.Game, "BepInEx/monomod/Mod.mm.dll")).Should().BeTrue();
    }

    [Theory]
    [InlineData("version.dll", NativeCodeRole.LoaderRuntime)]
    [InlineData("MelonLoader/net6/MelonLoader.dll", NativeCodeRole.LoaderRuntime)]
    [InlineData("Mods/Mod.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("Mods/Sub/Mod.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("Plugins/Plugin.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("Plugins/Sub/Plugin.dll", NativeCodeRole.LoaderPlugin)]
    [InlineData("UserLibs/Lib.dll", null)]
    [InlineData("UserData/x.cfg", null)]
    [InlineData("Sub/version.dll", null)]
    public void RoleOf_SplitsTheMelonLoaderRuntimeFromItsModsAndPlugins(string path, NativeCodeRole? role)
    {
        MelonLoaderNative.RoleOf(new GamePath(LocationId.Game, path)).Should().Be(role);
    }

    [Fact]
    public void MelonLoaderHooksGameCodeCoversModsAndPlugins()
    {
        MelonLoaderNative.HooksGameCode(new GamePath(LocationId.Game, "version.dll")).Should().BeFalse();
        MelonLoaderNative.HooksGameCode(new GamePath(LocationId.Game, "MelonLoader/net6/MelonLoader.dll")).Should().BeFalse();
        MelonLoaderNative.HooksGameCode(new GamePath(LocationId.Game, "Mods/Mod.dll")).Should().BeTrue();
        MelonLoaderNative.HooksGameCode(new GamePath(LocationId.Game, "Plugins/Plugin.dll")).Should().BeTrue();
    }
}
