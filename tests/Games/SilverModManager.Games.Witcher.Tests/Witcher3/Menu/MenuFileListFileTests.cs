using System.Reactive.Linq;
using SilverModManager.Sdk.Hashes;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Rules;
using SilverModManager.Games.TestFramework;
using SilverModManager.Games.Witcher.Witcher3;
using SilverModManager.Games.Witcher.Witcher3.Menu;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.StandardGameLocators.TestHelpers;

namespace SilverModManager.Games.Witcher.Tests.Witcher3.Menu;

public class MenuFileListFileTests(ITestOutputHelper helper) : AIsolatedGameTest<MenuFileListFileTests, Witcher3Game>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services) => base.AddServices(services)
        .AddWitcherGames()
        .AddUniversalGameLocator<Witcher3Game>(new Version("4.0"), locationsFileSystem: IsolatedKnownFolders.Create);

    private static GamePath Menu(string name) => WitcherConstants.W3MenuConfigFolder / name;

    private static SyncNodePart Part() => new() { Identity = FileIdentity.XxHash3(Hash.From(1)), Size = Size.From(1), LastModifiedTicks = 0 };

    private static async Task<string> Written(bool dx12, Dictionary<GamePath, SyncNode> tree)
    {
        using var stream = new MemoryStream();
        await new MenuFileListFile(dx12).Write(stream, default, tree);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public async Task Dx12List_NamesEveryXmlInTheFolder()
    {
        var tree = new Dictionary<GamePath, SyncNode>
        {
            [Menu("graphics.xml")] = new() { Loadout = Part() },
            [Menu("A.xml")] = new() { Disk = Part() },
            [Menu("notes.txt")] = new() { Loadout = Part() },
            [WitcherConstants.W3MenuConfigFolder.Parent / "other.xml"] = new() { Loadout = Part() },
            [Menu("gone.xml")] = new(),
        };

        (await Written(true, tree)).Should().Be("A.xml;\r\ngraphics.xml;\r\n");
    }

    [Fact]
    public async Task Dx11List_NamesGraphicsdx11AndNotGraphics()
    {
        var tree = new Dictionary<GamePath, SyncNode>
        {
            [Menu("graphics.xml")] = new() { Disk = Part() },
            [Menu("graphicsdx11.xml")] = new() { Disk = Part() },
            [Menu("audio.xml")] = new() { Disk = Part() },
        };

        (await Written(false, tree)).Should().Be("audio.xml;\r\ngraphicsdx11.xml;\r\n");
    }

    [Fact]
    public async Task Dx11List_DoesNotInventAGraphicsdx11ForAGraphicsOnlyFolder()
    {
        var tree = new Dictionary<GamePath, SyncNode> { [Menu("graphics.xml")] = new() { Disk = Part() } };

        (await Written(false, tree)).Should().BeEmpty("only the files that exist are listed");
    }

    [Fact]
    public async Task ParkedXmls_AreNotListed()
    {
        var tree = new Dictionary<GamePath, SyncNode>
        {
            [Menu("~old.xml")] = new() { Disk = Part() },
            [Menu("audio.xml")] = new() { Disk = Part() },
        };

        (await Written(true, tree)).Should().Be("audio.xml;\r\n");
    }

    [Fact]
    public async Task Dx12List_LeavesTheDx11GraphicsMenuOut()
    {
        var tree = new Dictionary<GamePath, SyncNode>
        {
            [Menu("graphics.xml")] = new() { Disk = Part() },
            [Menu("graphicsdx11.xml")] = new() { Disk = Part() },
        };

        (await Written(true, tree)).Should().Be("graphics.xml;\r\n");
    }

    [Fact]
    public async Task ListsAreWrittenOnlyWhenTheFolderExists()
    {
        var loadout = await CreateLoadout();
        var synchronizer = (Witcher3Synchronizer)Game.Synchronizer;
        var listPaths = new[] { Menu("dx12filelist.txt"), Menu("dx11filelist.txt") };

        synchronizer.IntrinsicFiles(Refresh(loadout)).Keys.Should().NotContain(listPaths);

        GameInstallation.Locations.ToAbsolutePath(WitcherConstants.W3MenuConfigFolder).CreateDirectory();

        synchronizer.IntrinsicFiles(Refresh(loadout)).Keys.Should().Contain(listPaths);
    }

    [Fact]
    public async Task DeletedXmls_AreOmittedFromFileLists()
    {
        var tree = new Dictionary<GamePath, SyncNode>
        {
            [Menu("graphics.xml")] = new() { Disk = Part() },
            [Menu("replaced.xml")] = new() { Disk = Part(), Loadout = Part(), Actions = Actions.DeleteFromDisk | Actions.ExtractToDisk },
            [Menu("removed.xml")] = new() { Disk = Part(), Actions = Actions.DeleteFromDisk },
        };

        (await Written(true, tree)).Should().Be("graphics.xml;\r\nreplaced.xml;\r\n");
    }

    [Fact]
    public async Task DisablingAMenuModAndApplying_RemovesItsXmlFromBothListsAndLeavesLoadoutCurrent()
    {
        var menuDir = GameInstallation.Locations.ToAbsolutePath(WitcherConstants.W3MenuConfigFolder);
        menuDir.CreateDirectory();
        await menuDir.Combine("graphics.xml").WriteAllTextAsync("<UserConfig/>");
        await menuDir.Combine("graphicsdx11.xml").WriteAllTextAsync("<UserConfig/>");

        var loadout = await CreateLoadout();
        var archive = await RegisterLocalArchive(await Witcher3Fixtures.WriteArchive(
            TemporaryFileManager.CreateFolder().Path / "MenuMod.zip",
            "modMenu/bin/config/r4game/user_config_matrix/pc/custommenu.xml",
            "modMenu/content/scripts/game/menu.ws"));
        var installed = await LoadoutManager.InstallItem(archive.AsLibraryFile().AsLibraryItem(), loadout.LoadoutId);
        var groupId = installed.LoadoutItemGroup!.Value.LoadoutItemGroupId;

        await Synchronizer.Synchronize(Refresh(loadout));

        var dx12List = menuDir.Combine("dx12filelist.txt");
        var dx11List = menuDir.Combine("dx11filelist.txt");
        (await dx12List.ReadAllTextAsync()).Should().Contain("custommenu.xml;");
        (await dx11List.ReadAllTextAsync()).Should().Contain("custommenu.xml;");

        using (var tx = Connection.BeginTransaction())
        {
            tx.Add(groupId.Value, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }

        await Synchronizer.Synchronize(Refresh(loadout));

        menuDir.Combine("custommenu.xml").FileExists.Should().BeFalse();
        (await dx12List.ReadAllTextAsync()).Should().Be("graphics.xml;\r\n");
        (await dx11List.ReadAllTextAsync()).Should().Be("graphicsdx11.xml;\r\n");

        var current = Refresh(loadout);
        var needsSync = await Synchronizer.ShouldSynchronize(
            current,
            Synchronizer.GetPreviouslyAppliedDiskState(current.Installation),
            Synchronizer.GetLastScannedDiskState(current.Installation));
        needsSync.Should().BeFalse();

        var status = await (await SynchronizerService.StatusForLoadout(loadout.LoadoutId))
            .Where(state => state != LoadoutSynchronizerState.Pending)
            .Timeout(TimeSpan.FromSeconds(30))
            .FirstAsync();
        status.Should().Be(LoadoutSynchronizerState.Current);
    }
}
