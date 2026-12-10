using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.MnemonicDB.Abstractions;

namespace SilverModManager.DataModel.SchemaVersions.Tests;

public class MigrationServiceTests
{
    [Fact]
    public async Task Test_InitialSetupStampsTheNewestMigration()
    {
        using var folder = new OnDiskDataFolder();
        await using var provider = folder.CreateProvider();

        var migrations = provider.GetRequiredService<MigrationService>();
        await migrations.InitialSetup();
        await migrations.MigrateAll();

        var connection = provider.GetRequiredService<IConnection>();
        SchemaVersion.All(connection.Db).Single().CurrentVersion.Should().Be(provider.GetServices<MigrationDefinition>().Max(m => m.Id));
    }

    [Fact]
    public async Task Test_ADatabaseWithNoRecordedVersion_IsAtZeroWithMigrationsPending()
    {
        using var folder = new OnDiskDataFolder();
        await using var provider = folder.CreateProvider();

        var migrations = provider.GetRequiredService<MigrationService>();

        migrations.CurrentVersion.Should().Be(0);
        migrations.HasPendingMigrations.Should().BeTrue();
        migrations.WouldChangeAnExistingDatabase.Should().BeFalse("a database no build has set up yet holds nothing a backup could protect");
    }

    [Fact]
    public async Task Test_ADatabaseAtTheNewestVersion_HasNothingPending()
    {
        using var folder = new OnDiskDataFolder();
        await using var provider = folder.CreateProvider();
        var migrations = provider.GetRequiredService<MigrationService>();
        await migrations.InitialSetup();

        migrations.CurrentVersion.Should().Be(provider.GetServices<MigrationDefinition>().Max(m => m.Id).Value);
        migrations.HasPendingMigrations.Should().BeFalse();
        migrations.WouldChangeAnExistingDatabase.Should().BeFalse();
    }

    [Fact]
    public async Task Test_OneMigrationNewerThanTheDatabase_IsPending()
    {
        using var folder = new OnDiskDataFolder();
        await using var provider = folder.CreateProvider();
        await provider.GetRequiredService<MigrationService>().InitialSetup();
        var newest = provider.GetServices<MigrationDefinition>().Max(m => m.Id);
        var definitions = provider.GetServices<MigrationDefinition>()
            .Append(new MigrationDefinition(MigrationId.From((ushort)(newest.Value + 1)), "Newer", typeof(object)));

        var migrations = new MigrationService(NullLogger<MigrationService>.Instance, provider.GetRequiredService<IConnection>(), provider, definitions);

        migrations.HasPendingMigrations.Should().BeTrue();
        migrations.WouldChangeAnExistingDatabase.Should().BeTrue();
    }
}
