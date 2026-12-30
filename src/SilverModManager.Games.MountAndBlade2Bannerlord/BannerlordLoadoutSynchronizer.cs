using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.Games.MountAndBlade2Bannerlord;

public class BannerlordLoadoutSynchronizer : ALoadoutSynchronizer
{
    // Paths to known locations
    private static GamePath GameGenegratedImGuiFile => new(LocationId.Game, "bin/Win64_Shipping_Client/imgui.ini");
    private static GamePath GameGeneratedSteamAppIdFile => new(LocationId.Game, "bin/Win64_Shipping_Client/steam_appid.txt");
    
    // Base game mods that are part of the game distribution and which MUST be enabled
    private static GamePath ModuleNative => new(LocationId.Game, "Modules/Native");
    private static GamePath ModuleSandboxCore => new(LocationId.Game, "Modules/SandBoxCore");
    private static GamePath ModuleCustomBattle => new(LocationId.Game, "Modules/CustomBattle");
    private static GamePath ModuleSandbox => new(LocationId.Game, "Modules/SandBox");
    private static GamePath ModuleStoryMode => new(LocationId.Game, "Modules/StoryMode");
    private static GamePath ModuleBirthAndAgingOptions => new(LocationId.Game, "Modules/BirthAndDeath");
    private static GamePath ModuleMultiplayer => new(LocationId.Game, "Modules/Multiplayer");

    // Base game folders that are never modified
    private static GamePath BaseGameXmlSchemas => new(LocationId.Game, "XmlSchemas");
    private static GamePath BaseGameSounds => new(LocationId.Game, "Sounds");
    private static GamePath BaseGameShaders => new(LocationId.Game, "Shaders");
    private static GamePath BaseGameMusic => new(LocationId.Game, "music"); // yes it's lowercase
    private static GamePath BaseGameIcons => new(LocationId.Game, "Icons");
    private static GamePath BaseGameGui => new(LocationId.Game, "GUI");
    private static GamePath BaseGameDigitalCompanion => new(LocationId.Game, "DigitalCompanion");
    private static GamePath BaseGameData => new(LocationId.Game, "Data");
    private static GamePath BaseGameCrashUploader => new(LocationId.Game, "bin/CrashUploader.Publish");
    
    // Paths ignored for backup.
    private static readonly GamePath[] IgnoredBackupPaths =
    [
        GameGenegratedImGuiFile,
        GameGeneratedSteamAppIdFile,
    ];
    
    // Folders ignored for backup.
    private static readonly GamePath[] IgnoredBackupFolders =
    [
        // Base game mods
        ModuleNative,
        ModuleSandboxCore,
        ModuleCustomBattle,
        ModuleSandbox,
        ModuleStoryMode,
        ModuleBirthAndAgingOptions,
        ModuleMultiplayer,
        
        // Base game folders that are never modified
        BaseGameXmlSchemas,
        BaseGameSounds,
        BaseGameShaders,
        BaseGameMusic,
        BaseGameIcons,
        BaseGameGui,
        BaseGameDigitalCompanion,
        BaseGameData,
        BaseGameCrashUploader,
    ];
    
    // An 'allow list' which takes priority over the 'not allowed' ignore list.
    // In some cases, you may want to capture metadata files with specific names.
    private static RelativePath[] ForceBackupList =
    {
        "SubModule.xml", // Metadata about mods shipped with basegame.
    };

    public BannerlordLoadoutSynchronizer(IServiceProvider provider) : base(provider)
    {
        var settingsManager = provider.GetRequiredService<ISettingsManager>();
        _settings = settingsManager.Get<BannerlordSettings>();
    }

    private readonly BannerlordSettings _settings;

    public override bool IsIgnoredBackupPath(GamePath path)
    {
        if (_settings.DoFullGameBackup) return false;
        return path.LocationId == LocationId.Game && IsIgnoredPathInner(path);
    }

    private static bool IsIgnoredPathInner(GamePath path)
    {
        // File names in 'force allow list' should always be matches, such as
        // module names required by diagnostics.
        var fileName = path.FileName;
        foreach (var file in ForceBackupList)
        {
            if (file == fileName) 
                return false;
        }
        
        // Note(sewer): No LINQ, game has a lot of files and a lot of things to ignore.
        // Ignore the standard module set if we're not doing a full game backup 
        foreach (var folder in IgnoredBackupFolders)
        {
            if (path.InFolder(folder))
                return true; 
        }
        
        // And ignore any runtime generated files that are not in game depot
        foreach (var ignoredPath in IgnoredBackupPaths)
        {
            if (path == ignoredPath)
                return true; 
        }

        return false;
    }
}
