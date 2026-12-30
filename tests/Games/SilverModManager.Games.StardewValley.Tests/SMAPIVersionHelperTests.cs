using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Games.StardewValley.Emitters;
using SilverModManager.Games.StardewValley.Models;
using SilverModManager.Games.TestFramework;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.StandardGameLocators.TestHelpers;
using Xunit;

namespace SilverModManager.Games.StardewValley.Tests;

public class SMAPIVersionHelperTests : AIsolatedGameTest<SMAPIVersionHelperTests, StardewValley>
{
    public SMAPIVersionHelperTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper) { }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddStardewValley()
            .AddUniversalGameLocator<StardewValley>(new Version("1.6.14"));
    }

    private async Task<SMAPILoadoutItem.ReadOnly> AddSMAPI(LoadoutId loadoutId, string? version)
    {
        using var tx = Connection.BeginTransaction();
        var smapiId = tx.TempId();
        var modDatabasePath = new GamePath(LocationId.Game, "smapi-internal/metadata.json");
        var modDatabase = new SMAPIModDatabaseLoadoutFile.New(tx, out var modDatabaseId)
        {
            IsModDatabaseFile = true,
            LoadoutFile = new LoadoutFile.New(tx, modDatabaseId)
            {
                Hash = Hash.Zero,
                Size = Size.Zero,
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, modDatabaseId)
                {
                    TargetPath = modDatabasePath.ToGamePathParentTuple(loadoutId),
                    LoadoutItem = new LoadoutItem.New(tx, modDatabaseId)
                    {
                        Name = "metadata.json",
                        LoadoutId = loadoutId,
                        ParentId = smapiId,
                    },
                },
            },
        };

        var smapi = new SMAPILoadoutItem.New(tx, smapiId)
        {
            ModDatabaseId = modDatabase,
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, smapiId)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, smapiId)
                {
                    Name = "SMAPI",
                    LoadoutId = loadoutId,
                },
            },
        };

        if (version is not null)
        {
            smapi.Version = version;
        }

        var result = await tx.Commit();
        return result.Remap(smapi);
    }

    [Fact]
    public async Task TryGetSMAPIVersion_ReturnsFalseWithoutLogging_WhenSMAPIIsMissing()
    {
        var loadout = await CreateLoadout();
        var logger = new RecordingLogger();

        var found = Helpers.TryGetSMAPIVersion(loadout, logger, out var smapiVersion);

        found.Should().BeFalse();
        smapiVersion.Should().BeNull();
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task TryGetSMAPIVersion_ReturnsFalseWithoutLogging_WhenSMAPIIsDisabled()
    {
        var loadout = await CreateLoadout();
        var smapi = await AddSMAPI(loadout.LoadoutId, "4.1.10");
        await DisableItem(smapi.Id);
        var logger = new RecordingLogger();

        var found = Helpers.TryGetSMAPIVersion(Refresh(loadout), logger, out var smapiVersion);

        found.Should().BeFalse();
        smapiVersion.Should().BeNull();
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task TryGetSMAPIVersion_ReturnsFalseAndLogsError_WhenVersionAttributeIsMissing()
    {
        var loadout = await CreateLoadout();
        var smapi = await AddSMAPI(loadout.LoadoutId, version: null);
        var logger = new RecordingLogger();

        var found = Helpers.TryGetSMAPIVersion(smapi, logger, out var smapiVersion);

        found.Should().BeFalse();
        smapiVersion.Should().BeNull();
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error &&
            entry.Message.Contains("Unable to get the version of the SMAPI mod", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TryGetSMAPIVersion_ReturnsFalseAndLogsError_WhenVersionCannotBeParsed()
    {
        var loadout = await CreateLoadout();
        await AddSMAPI(loadout.LoadoutId, "not-a-semver");
        var logger = new RecordingLogger();

        var found = Helpers.TryGetSMAPIVersion(Refresh(loadout), logger, out var smapiVersion);

        found.Should().BeFalse();
        smapiVersion.Should().BeNull();
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error &&
            entry.Message.Contains("not-a-semver", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TryGetSMAPIVersion_ReturnsParsedVersionAndItem_WhenSMAPIVersionIsValid()
    {
        var loadout = await CreateLoadout();
        var smapi = await AddSMAPI(loadout.LoadoutId, "4.1.10");
        var logger = new RecordingLogger();

        var found = Helpers.TryGetSMAPIVersion(Refresh(loadout), logger, out var foundSmapi, out var smapiVersion);

        found.Should().BeTrue();
        foundSmapi.Id.Should().Be(smapi.Id);
        smapiVersion.Should().NotBeNull();
        smapiVersion?.ToString().Should().Be("4.1.10");
        logger.Entries.Should().BeEmpty();
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
