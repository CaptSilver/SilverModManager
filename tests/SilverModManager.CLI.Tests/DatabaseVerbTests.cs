using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Paths;
using SilverModManager.Abstractions.Cli;
using SilverModManager.App.Commandline;
using SilverModManager.DataModel;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.SingleProcess;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// <c>silvermodmanager database backup|backups</c> over a database made of one file in a scratch folder.
/// </summary>
public sealed class DatabaseVerbTests : IDisposable
{
    private readonly string _folder = TestScratch.Combine("database-verb-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string LivePath => Path.Combine(_folder, "MnemonicDB.rocksdb");
    private string BackupPath => Path.Combine(_folder, "MnemonicDB.backup");

    private sealed class FolderSource(string livePath) : IDatabaseBackupSource
    {
        public AbsolutePath DatabasePath => FileSystem.Shared.FromUnsanitizedFullPath(livePath);
        public int SchemaVersion { get; set; } = 2;

        public void Checkpoint(AbsolutePath destination)
        {
            Directory.CreateDirectory(destination.ToString());
            File.Copy(Path.Combine(livePath, "live.sst"), Path.Combine(destination.ToString(), "copy.sst"));
        }

        public void Verify(AbsolutePath checkpoint) { }
        public long FreeSpace(AbsolutePath folder) => long.MaxValue;
    }

    private (ServiceProvider Provider, FolderSource Source) Build()
    {
        Directory.CreateDirectory(LivePath);
        File.WriteAllBytes(Path.Combine(LivePath, "live.sst"), new byte[2048]);
        var source = new FolderSource(LivePath);
        var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IFileSystem>(FileSystem.Shared)
            .AddDefaultParsers()
            .AddSingleton<CommandLineConfigurator>()
            .AddCLI()
            .AddSingleton<IDatabaseBackupSource>(source)
            .AddSingleton<DatabaseBackup>()
            .AddSingleton(TimeProvider.System)
            .AddDatabaseVerbs()
            .BuildServiceProvider();
        return (provider, source);
    }

    private static async Task<(int ExitCode, string Output)> Run(ServiceProvider provider, params string[] args)
    {
        var renderer = new LoggingRenderer();
        var exitCode = await provider.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, CancellationToken.None);
        var output = string.Concat(renderer.Logs.OfType<Text>().Select(t => t.Arguments is { Length: > 0 } a ? string.Format(t.Template, a) : t.Template));
        return (exitCode, output);
    }

    [Fact]
    public async Task Backup_PrintsWhereItIs_ItsSize_AndThatNothingWasRemoved()
    {
        var (provider, _) = Build();

        var (exitCode, output) = await Run(provider, "database", "backup");

        exitCode.Should().Be(0);
        output.Should().Contain(BackupPath).And.Contain("no earlier backup");
        File.Exists(Path.Combine(BackupPath, "MnemonicDB.rocksdb", "copy.sst")).Should().BeTrue();
    }

    [Fact]
    public async Task ASecondBackup_SaysWhichBackupItRemoved_AndLeavesOne()
    {
        var (provider, _) = Build();
        await Run(provider, "database", "backup");

        var (exitCode, output) = await Run(provider, "database", "backup");

        exitCode.Should().Be(0);
        output.Should().Contain("Removed the previous backup in " + BackupPath);
        Directory.GetDirectories(_folder).Select(Path.GetFileName).Order().Should().Equal("MnemonicDB.backup", "MnemonicDB.rocksdb");
    }

    [Fact]
    public async Task BackupJson_HasThePathSizeAndTheRemovedBackup()
    {
        var (provider, _) = Build();
        await Run(provider, "database", "backup");

        var (_, output) = await Run(provider, "database", "backup", "--json");

        using var doc = JsonDocument.Parse(output);
        doc.RootElement.GetProperty("backup").GetProperty("folder").GetString().Should().Be(BackupPath);
        doc.RootElement.GetProperty("backup").GetProperty("sizeBytes").GetInt64().Should().BeGreaterThan(2048);
        doc.RootElement.GetProperty("removed").GetString().Should().Be(BackupPath);
    }

    [Fact]
    public async Task Backups_ShowsNoneThenTheBackup()
    {
        var (provider, _) = Build();

        (await Run(provider, "database", "backups")).Output.Should().Contain("no backup");
        await Run(provider, "database", "backup");
        var (exitCode, output) = await Run(provider, "database", "backups");

        exitCode.Should().Be(0);
        output.Should().Contain(BackupPath).And.Contain("on request");
        using var doc = JsonDocument.Parse((await Run(provider, "database", "backups", "--json")).Output);
        doc.RootElement.GetProperty("folder").GetString().Should().Be(BackupPath);
    }

    [Fact]
    public async Task AFolderTheToolDidNotMake_IsRefusedInWordsAndLeftAlone()
    {
        var (provider, _) = Build();
        Directory.CreateDirectory(BackupPath);
        File.WriteAllText(Path.Combine(BackupPath, "mine.txt"), "x");

        var (exitCode, output) = await Run(provider, "database", "backup");

        exitCode.Should().NotBe(0);
        output.Should().Contain("not made by this backup").And.NotContain("   at ");
        File.Exists(Path.Combine(BackupPath, "mine.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task Force_ReplacesABackupTakenBeforeAnUpdate_AndItIsRefusedWithoutIt()
    {
        var (provider, source) = Build();
        provider.GetRequiredService<DatabaseBackup>().Take(DatabaseBackupReason.BeforeMigration, "0.8.0", DateTimeOffset.UtcNow);
        source.SchemaVersion = 4;

        var (refused, text) = await Run(provider, "database", "backup");
        var (forced, _) = await Run(provider, "database", "backup", "--force");

        refused.Should().NotBe(0);
        text.Should().Contain("before the update").And.Contain("--force");
        forced.Should().Be(0);
        provider.GetRequiredService<DatabaseBackup>().Current()!.SchemaVersion.Should().Be(4);
    }
}
