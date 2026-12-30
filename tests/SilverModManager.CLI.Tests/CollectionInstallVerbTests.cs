using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.Games.TestFramework;
using SilverModManager.Games.TestFramework.Helpers;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.SingleProcess;
using SilverModManager.StandardGameLocators.TestHelpers;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// Verb-level tests for <c>collection install</c>, <c>loadout rename</c>, and ownership-locked <c>loadout group remove</c>
/// routed through <see cref="CommandLineConfigurator"/>.
/// </summary>
[Collection("ConsoleOutput")]
public class CollectionInstallVerbTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<CollectionInstallVerbTests>(helper)
{
    private const string LockedModlistName = "Wabbajack List";

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        base.AddServices(services)
            .AddSingleton<ICollectionLock>(new NamedCollectionLock(LockedModlistName))
            .AddSingleton<CommandLineConfigurator>()
            .AddDefaultParsers()
            .AddCLI()
            .ReplaceDesktopNotifier();
        return services;
    }

    private OfflineCollections Offline => new(ServiceProvider, Connection, LibraryService, TemporaryFileManager);

    private async Task<(int ExitCode, string Output)> Run(params string[] args)
    {
        var renderer = new LoggingRenderer();
        var exitCode = await ServiceProvider.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, CancellationToken.None);
        var output = string.Concat(renderer.Logs.OfType<Text>().Select(t =>
            t.Arguments is { Length: > 0 } ? string.Format(t.Template, t.Arguments) : t.Template));
        return (exitCode, output);
    }

    private async Task<(Loadout.ReadOnly Loadout, CollectionGroup.ReadOnly Collection)> SeedLoadoutAndCollection(string collectionName = "LocalCol")
    {
        var loadout = await CreateLoadout();
        using var tx = Connection.BeginTransaction();
        var collection = new CollectionGroup.New(tx, out var id)
        {
            IsReadOnly = false,
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, id) { Name = collectionName, LoadoutId = loadout.LoadoutId },
            },
        };
        var committed = await tx.Commit();
        return (Loadout.Load(committed.Db, loadout.LoadoutId), committed.Remap(collection));
    }

    private async Task<AbsolutePath> CreatePlainModZip()
    {
        var (path, _) = await Offline.CreateMod(TemporaryFileManager.CreateFolder().Path, 1, ModShape.Plain);
        return path;
    }

    [Fact]
    public async Task CollectionInstall_RelativeFile_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--file", "relative/mod.zip");

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
    }

    [Fact]
    public async Task CollectionInstall_MissingFile_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var missing = TemporaryFileManager.CreateFolder().Path.Combine("missing.zip");

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--file", missing.ToString());

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
        output.Should().Contain("missing.zip");
    }

    [Fact]
    public async Task CollectionInstall_MissingManifest_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var missing = TemporaryFileManager.CreateFolder().Path.Combine("missing-manifest.json");

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--manifest", missing.ToString());

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
        output.Should().Contain("missing-manifest.json");
    }

    [Fact]
    public async Task CollectionInstall_MalformedManifest_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var badManifest = TemporaryFileManager.CreateFolder().Path.Combine("bad-manifest.json");
        await File.WriteAllTextAsync(badManifest.ToString(), "{ not valid json");

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--manifest", badManifest.ToString());

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
        output.Should().Contain("bad-manifest.json");
    }

    [Fact]
    public async Task CollectionInstall_MissingFomodChoices_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var archive = await CreatePlainModZip();
        var missingChoices = TemporaryFileManager.CreateFolder().Path.Combine("missing-choices.json");

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--file", archive.ToString(),
            "--fomod-choices", missingChoices.ToString());

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
        output.Should().Contain("missing-choices.json");
    }

    [Fact]
    public async Task CollectionInstall_MalformedFomodChoices_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var archive = await CreatePlainModZip();
        var badChoices = TemporaryFileManager.CreateFolder().Path.Combine("bad-choices.json");
        await File.WriteAllTextAsync(badChoices.ToString(), "[invalid");

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--file", archive.ToString(),
            "--fomod-choices", badChoices.ToString());

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
        output.Should().Contain("bad-choices.json");
    }

    [Fact]
    public async Task CollectionInstall_ManifestWithName_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var archive = await CreatePlainModZip();
        var manifest = TemporaryFileManager.CreateFolder().Path.Combine("manifest.json");
        var payload = JsonSerializer.Serialize(new[] { new { file = archive.ToString(), name = "FromManifest" } });
        await File.WriteAllTextAsync(manifest.ToString(), payload);

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--manifest", manifest.ToString(),
            "--name", "ConflictingOverride");

        exit.Should().Be(1, output);
        output.Should().Contain("--name").And.Contain("--manifest");
        CollectionGroup.Load(Connection.Db, collection.CollectionGroupId).AsLoadoutItemGroup().Children.Should().BeEmpty();
    }

    [Fact]
    public async Task CollectionInstall_ManifestWithFomodChoices_RefusesWithExitOne()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var archive = await CreatePlainModZip();
        var manifest = TemporaryFileManager.CreateFolder().Path.Combine("manifest.json");
        var choices = TemporaryFileManager.CreateFolder().Path.Combine("choices.json");
        await File.WriteAllTextAsync(manifest.ToString(), JsonSerializer.Serialize(new[] { new { file = archive.ToString() } }));
        await File.WriteAllTextAsync(choices.ToString(), "[]");

        var (exit, output) = await Run(
            "collection", "install",
            "-l", loadout.LoadoutId.ToString(),
            "-c", collection.Id.ToString(),
            "--manifest", manifest.ToString(),
            "--fomod-choices", choices.ToString());

        exit.Should().Be(1, output);
        output.Should().Contain("--fomod-choices").And.Contain("--manifest");
        CollectionGroup.Load(Connection.Db, collection.CollectionGroupId).AsLoadoutItemGroup().Children.Should().BeEmpty();
    }

    [Fact]
    public async Task CollectionInstall_ManifestJson_DoesNotWriteProgressToConsoleError()
    {
        var (loadout, collection) = await SeedLoadoutAndCollection();
        var archive = await CreatePlainModZip();
        var manifest = TemporaryFileManager.CreateFolder().Path.Combine("manifest.json");
        await File.WriteAllTextAsync(manifest.ToString(), JsonSerializer.Serialize(new[] { new { file = archive.ToString(), name = "JsonMod" } }));

        var originalError = Console.Error;
        using var capturedError = new StringWriter();
        Console.SetError(capturedError);
        try
        {
            var (exit, output) = await Run(
                "collection", "install",
                "-l", loadout.LoadoutId.ToString(),
                "-c", collection.Id.ToString(),
                "--manifest", manifest.ToString(),
                "--unattended",
                "--json");

            exit.Should().Be(0, output);
            capturedError.ToString().Should().BeEmpty("JSON mode must not write batch progress to host Console.Error");
            using var doc = JsonDocument.Parse(output);
            var item = doc.RootElement.EnumerateArray().Should().ContainSingle().Subject;
            item.GetProperty("groupName").GetString().Should().Be("JsonMod");
            item.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task LoadoutRename_BlankName_RefusesWithExitOne(string blankName)
    {
        var loadout = await CreateLoadout();
        var originalName = loadout.Name;

        var (exit, output) = await Run(
            "loadout", "rename",
            "-l", loadout.LoadoutId.ToString(),
            "-n", blankName);

        exit.Should().Be(1, output);
        output.Should().NotContain("Details are in the log");
        Loadout.Load(Connection.Db, loadout.LoadoutId).Name.Should().Be(originalName);
    }

    [Fact]
    public async Task LoadoutGroupRemove_OwnershipLockedCollectionChild_RefusesWithExitOne()
    {
        var loadout = await CreateLoadout();
        LoadoutItemGroupId childId;
        using (var tx = Connection.BeginTransaction())
        {
            _ = new CollectionGroup.New(tx, out var collectionId)
            {
                IsReadOnly = false,
                LoadoutItemGroup = new LoadoutItemGroup.New(tx, collectionId)
                {
                    IsGroup = true,
                    LoadoutItem = new LoadoutItem.New(tx, collectionId) { Name = LockedModlistName, LoadoutId = loadout.LoadoutId },
                },
            };
            _ = new LoadoutItemGroup.New(tx, out var modId)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, modId)
                {
                    Name = "Modlist Child",
                    LoadoutId = loadout.LoadoutId,
                    ParentId = LoadoutItemGroupId.From(collectionId.Value),
                },
            };
            var committed = await tx.Commit();
            childId = LoadoutItemGroupId.From(committed[modId].Value);
        }

        var (exit, output) = await Run(
            "loadout", "group", "remove",
            "-l", loadout.LoadoutId.ToString(),
            "-g", "Modlist Child");

        exit.Should().Be(1, output);
        output.Should().Contain(LockedModlistName).And.NotContain("Details are in the log");
        LoadoutItemGroup.Load(Connection.Db, childId).IsValid().Should().BeTrue();
    }

    private sealed class NamedCollectionLock(string lockedName) : ICollectionLock
    {
        public string? WhyLocked(CollectionGroup.ReadOnly collection) =>
            collection.AsLoadoutItemGroup().AsLoadoutItem().Name == lockedName
                ? $"{lockedName} is managed by Wabbajack"
                : null;
    }
}
