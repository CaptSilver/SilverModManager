using System.Text.Json;
using Humanizer;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Cli;
using SilverModManager.DataModel;
using SilverModManager.Sdk;
using SilverModManager.Sdk.ProxyConsole;

namespace SilverModManager.App.Commandline;

/// <summary>
/// Backs up the app's database, with the window open or closed, and shows the backup there is.
/// </summary>
public static class DatabaseVerbs
{
    public static IServiceCollection AddDatabaseVerbs(this IServiceCollection services) =>
        services
            .AddModule("database", "Commands for the app's database")
            .AddVerb(() => Backup)
            .AddVerb(() => Backups);

    private sealed record BackupRow(string Folder, string AppVersion, int SchemaVersion, string Reason, DateTimeOffset TakenAt, string Source, long SizeBytes);

    private static BackupRow ToRow(DatabaseBackupInfo info) =>
        new(info.Folder, info.AppVersion, info.SchemaVersion, info.Reason.ToString(), info.TakenAt, info.Source, info.SizeBytes);

    private sealed record BackupReport(BackupRow Backup, string? Removed, long RemovedSizeBytes);

    [Verb("database backup", "Copies the database next to itself, keeping one backup and replacing the previous one. Works while the window is open")]
    private static async Task<int> Backup([Injected] IRenderer renderer,
        [Injected] DatabaseBackup backup,
        [Injected] TimeProvider time,
        [Option("f", "force", "Replace a backup that was taken before an update's database changes, even though the database has changed since", true)] bool force,
        [Option("j", "json", "Print the result as JSON", true)] bool json)
    {
        var result = backup.Take(DatabaseBackupReason.Manual, ApplicationConstants.Version.ToString(), time.GetUtcNow(), force);

        if (json)
        {
            await renderer.TextLine(JsonSerializer.Serialize(new BackupReport(ToRow(result.Backup), result.Removed, result.RemovedSizeBytes), CliJson.Options));
            return 0;
        }

        await renderer.TextLine($"Backed up the database to {result.Backup.Folder} ({result.Backup.SizeBytes.Bytes().Humanize()}).");
        await renderer.TextLine(result.Removed is null
            ? "There was no earlier backup to remove."
            : $"Removed the previous backup in {result.Removed} ({result.RemovedSizeBytes.Bytes().Humanize()}).");
        return 0;
    }

    [Verb("database backups", "Shows the backup the database has, if any")]
    private static async Task<int> Backups([Injected] IRenderer renderer,
        [Injected] DatabaseBackup backup,
        [Option("j", "json", "Print the backup as JSON, or null when there is none", true)] bool json)
    {
        var current = backup.Current();

        if (json)
        {
            await renderer.TextLine(JsonSerializer.Serialize(current is null ? null : ToRow(current), CliJson.Options));
            return 0;
        }

        if (current is null)
        {
            await renderer.TextLine("There is no backup. Run `database backup` to take one.");
            return 0;
        }

        var why = current.Reason == DatabaseBackupReason.BeforeMigration ? "taken automatically before an update changed the database" : "taken on request";
        await renderer.TextLine($"{current.Folder} ({current.SizeBytes.Bytes().Humanize()}), {why}, at {current.TakenAt:u} by version {current.AppVersion}.");
        return 0;
    }
}
