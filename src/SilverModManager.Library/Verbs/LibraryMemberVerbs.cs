using System.Text.Json;
using NexusMods.Paths;
using SilverModManager.Abstractions.Cli;
using SilverModManager.Library.Listing;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.ProxyConsole;

namespace SilverModManager.Library.Verbs;

/// <summary>
/// <c>library members</c> and <c>library extract-member</c>: what the library stored from each imported archive, read-only.
/// </summary>
internal static class LibraryMemberVerbs
{
    [Verb("library members", "Lists the stored members of library archives whose path inside the archive matches a pattern, with each member's archive, Nexus Mods ids, content hash and size and whether the file store holds its bytes; exits 0 when nothing matches")]
    internal static async Task<int> Members(
        [Injected] IRenderer renderer,
        [Injected] LibraryArchiveMembers members,
        [Option("p", "pattern", "The member's path inside its archive, ignoring case and with / or \\ as separator: a path or file name that matches the end of it (fomod/ModuleConfig.xml), or a glob with * and ? (*/fomod/*.xml); a member of an archive inside the download is listed as <inner archive>/<path>")] string pattern,
        [Option("a", "archive", "Only the downloads whose name contains this text, ignoring case", true)] string? archive,
        [Option("j", "json", "Print the members as JSON", true)] bool json)
    {
        IReadOnlyList<LibraryArchiveMember> rows;
        try
        {
            rows = await members.Find(pattern, archive);
        }
        catch (ArchiveMemberException refusal)
        {
            await renderer.TextLine(MarkdownText.ToPlain(refusal.Message));
            return CliErrors.RefusalExitCode;
        }

        if (json)
        {
            await renderer.TextLine(JsonSerializer.Serialize(rows, CliJson.Options));
            return 0;
        }

        if (rows.Count == 0)
        {
            await renderer.TextLine("No archive member matches.");
            return 0;
        }

        await renderer.Table(
            ["Archive", "Archive id", "Source", "Path", "Hash", "Size", "In store"],
            rows.Select(row => new object[] { row.ArchiveName, row.ArchiveId, Source(row), row.Path, row.Hash, row.Size, row.InStore ? "yes" : "no" }));
        await renderer.TextLine($"{rows.Count} members.");
        return 0;
    }

    [Verb("library extract-member", "Writes the bytes of one stored archive member, named by content hash or by archive id and path, to a file; refuses with exit code 1 when the member is unknown or the file store holds no bytes for it, and changes neither the store nor the database")]
    internal static async Task<int> ExtractMember(
        [Injected] IRenderer renderer,
        [Injected] LibraryArchiveMembers members,
        [Injected] CancellationToken token,
        [Option("o", "out", "The file to write")] AbsolutePath output,
        [Option("x", "hash", "The member's content hash, as `library members` prints it", true)] string? hash,
        [Option("i", "archive-id", "The id of the download that holds the member, as `library members` prints it; goes with --path", true)] string? archiveId,
        [Option("p", "path", "The member's path as `library members` prints it; goes with --archive-id", true)] string? path)
    {
        try
        {
            var member = await members.Resolve(hash, archiveId, path);
            await members.CopyToFile(member, output, token);
            await renderer.TextLine($"Wrote {member.Size} bytes of {member.Path} to {output}.");
            return 0;
        }
        catch (ArchiveMemberException refusal)
        {
            await renderer.TextLine(MarkdownText.ToPlain(refusal.Message));
            return CliErrors.RefusalExitCode;
        }
    }

    private static string Source(LibraryArchiveMember row) => row switch
    {
        { NexusModId: { } mod } => $"nexus mod {mod}, file {row.NexusFileId}",
        { Host: { } host } => host,
        _ => row.ArchiveKind,
    };
}
