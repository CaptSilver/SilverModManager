using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Settings;
using SilverModManager.StandardGameLocators.TestHelpers;

namespace SilverModManager.Games.MountAndBlade2Bannerlord.Tests;

public class BannerlordLoadoutSynchronizerTests(ITestOutputHelper helper) : AIsolatedGameTest<BannerlordLoadoutSynchronizerTests, Bannerlord>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddMountAndBlade2Bannerlord()
            .AddUniversalGameLocator<Bannerlord>(new Version("1.0"));
    }

    [Fact]
    public void IsIgnoredBackupPath_WithFullGameBackupDisabled_IgnoresMultiplayerFilesExceptSubModuleManifest()
    {
        var settings = ServiceProvider.GetRequiredService<ISettingsManager>().Get<BannerlordSettings>();
        settings.DoFullGameBackup = false;

        Synchronizer.IsIgnoredBackupPath(new GamePath(LocationId.Game, "Modules/Multiplayer/bin/Win64_Shipping_Client/x.dll"))
            .Should().BeTrue("base-game Multiplayer module files should be excluded from backup when full game backup is disabled");
        Synchronizer.IsIgnoredBackupPath(new GamePath(LocationId.Game, "Modules/Multiplayer/SubModule.xml"))
            .Should().BeFalse("SubModule.xml is kept by ForceBackupList");
        Synchronizer.IsIgnoredBackupPath(new GamePath(LocationId.Game, "Modules/BirthAndDeath/bin/Win64_Shipping_Client/x.dll"))
            .Should().BeTrue("base-game BirthAndDeath module files remain excluded from backup");
        Synchronizer.IsIgnoredBackupPath(new GamePath(LocationId.Game, "Modules/MyCustomMod/bin/Win64_Shipping_Client/x.dll"))
            .Should().BeFalse("third-party module files should not be excluded from backup");
    }

    [Fact]
    public void IsIgnoredBackupPath_WithFullGameBackupEnabled_DoesNotIgnoreMultiplayerFiles()
    {
        var settings = ServiceProvider.GetRequiredService<ISettingsManager>().Get<BannerlordSettings>();
        settings.DoFullGameBackup = true;

        Synchronizer.IsIgnoredBackupPath(new GamePath(LocationId.Game, "Modules/Multiplayer/bin/Win64_Shipping_Client/x.dll"))
            .Should().BeFalse("full game backup includes all base-game module files");
        Synchronizer.IsIgnoredBackupPath(new GamePath(LocationId.Game, "Modules/Multiplayer/SubModule.xml"))
            .Should().BeFalse();
    }
}
