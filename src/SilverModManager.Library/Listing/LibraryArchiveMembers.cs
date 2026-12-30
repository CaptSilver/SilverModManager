using System.Buffers;
using System.Globalization;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Library;

namespace SilverModManager.Library.Listing;

/// <summary>
/// One member of a library archive as <c>library members</c> prints it: where it sits in its archive, its content hash
/// and size, and which archive and source it came from. A member of an archive inside the download is reported under the
/// download, with the inner archive's path as the front of <see cref="Path"/>. The Nexus Mods and host fields are null for an archive that is not
/// from that source.
/// </summary>
[PublicAPI]
public sealed record LibraryArchiveMember(
    string ArchiveId,
    string ArchiveName,
    string ArchiveFileName,
    string ArchiveKind,
    string? ArchiveVersion,
    string? Host,
    uint? NexusGameId,
    uint? NexusModId,
    uint? NexusFileId,
    string ArchiveHash,
    string? ArchiveSha256,
    ulong ArchiveSize,
    string Path,
    string Hash,
    ulong Size,
    bool InStore)
{
    /// <summary>The key the file store holds the member's bytes under.</summary>
    [JsonIgnore]
    public FileIdentity Identity { get; init; }
}

/// <summary>
/// The members the library keeps for its archives, read-only: the app stores an imported archive as its members in the
/// file store and records each member's path inside the archive in the database. This finds them by path or content hash
/// and copies their bytes out of the file store. Nothing here writes the database or the store.
/// </summary>
[PublicAPI]
public sealed class LibraryArchiveMembers(IConnection connection, IFileStore fileStore, IEnumerable<ILibraryItemKind> kinds)
{
    /// <summary>
    /// The members whose path matches <paramref name="pattern"/> (see <see cref="ArchiveMemberPattern"/>) in downloads whose
    /// name contains <paramref name="archiveName"/>, ignoring case, including the members of archives inside them. A null
    /// filter does not narrow the list.
    /// </summary>
    /// <exception cref="ArchiveMemberException">The pattern names no file.</exception>
    public async ValueTask<IReadOnlyList<LibraryArchiveMember>> Find(string? pattern, string? archiveName = null)
    {
        var matcher = ArchiveMemberPattern.Parse(pattern);
        var rows = new List<LibraryArchiveMember>();
        foreach (var archive in Downloads(archiveName))
        {
            var source = Describe(archive);
            foreach (var (entry, path) in Entries(archive, string.Empty))
            {
                if (matcher.IsMatch(path)) rows.Add(await ToRow(source, entry, path));
            }
        }

        return Ordered(rows);
    }

    /// <summary>The members whose content matches <paramref name="identity"/>, in any archive.</summary>
    public async ValueTask<IReadOnlyList<LibraryArchiveMember>> FindByIdentity(FileIdentity identity)
    {
        if (!identity.TryXxHash3(out var hash)) return [];

        var rows = new List<LibraryArchiveMember>();
        var sources = new Dictionary<EntityId, ArchiveSource>();
        foreach (var file in LibraryFile.FindByHash(connection.Db, hash))
        {
            var entry = LibraryArchiveFileEntry.Load(connection.Db, file.Id);
            if (!entry.IsValid()) continue;

            var (download, prefix) = Outermost(entry.Parent);
            if (!sources.TryGetValue(download.Id, out var source)) sources[download.Id] = source = Describe(download);
            rows.Add(await ToRow(source, entry, Join(prefix, entry.Path.ToString())));
        }

        return Ordered(rows);
    }

    /// <summary>
    /// The member of the download with this id at this path (either separator, any case); a member of an archive inside
    /// the download is at <c>inner archive/path</c>.
    /// </summary>
    public async ValueTask<IReadOnlyList<LibraryArchiveMember>> FindByPath(EntityId archiveId, string path)
    {
        var archive = LibraryArchive.Load(connection.Db, archiveId);
        if (!archive.IsValid()) return [];

        var (download, prefix) = Outermost(archive);
        var source = Describe(download);
        var wanted = ArchiveMemberPattern.Normalize(path).TrimStart('/');
        var rows = new List<LibraryArchiveMember>();
        foreach (var (entry, memberPath) in Entries(archive, prefix))
        {
            if (string.Equals(memberPath, wanted, StringComparison.OrdinalIgnoreCase))
                rows.Add(await ToRow(source, entry, memberPath));
        }

        return Ordered(rows);
    }

    /// <summary>
    /// The one member a command line names, either by content hash or by archive id and path.
    /// </summary>
    /// <exception cref="ArchiveMemberException">The arguments are wrong, or name no member, or name two different ones.</exception>
    public async ValueTask<LibraryArchiveMember> Resolve(string? hash, string? archiveId, string? path)
    {
        if (hash is not null)
        {
            if (archiveId is not null || path is not null)
                throw new ArchiveMemberException("Give either --hash or --archive-id with --path, not both.");

            var digits = hash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hash[2..] : hash;
            if (digits.Length is 0 or > 16 || !ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                throw new ArchiveMemberException($"'{hash}' is not a content hash. Use the 16 hex digits `library members` prints in its hash column.");

            var byHash = await FindByIdentity(FileIdentity.XxHash3(NexusMods.Hashing.xxHash3.Hash.From(value)));
            if (byHash.Count == 0)
                throw new ArchiveMemberException($"The library has no archive member with the content hash {value:x16}.");
            // Equal hashes are equal bytes, and the store is keyed by hash, so any row is as good as another.
            return byHash[0];
        }

        if (archiveId is null || path is null)
            throw new ArchiveMemberException("Name the member with --hash, or with both --archive-id (the archive id `library members` prints) and --path.");
        if (!EntityId.TryParseFromHex(archiveId, out var id))
            throw new ArchiveMemberException($"'{archiveId}' is not an archive id. Use the id `library members` prints in its archive id column.");

        var byPath = await FindByPath(id, path);
        return byPath.Count switch
        {
            0 => throw new ArchiveMemberException($"The archive {archiveId} has no member at {path}."),
            1 => byPath[0],
            _ => byPath.FirstOrDefault(member => string.Equals(member.Path, ArchiveMemberPattern.Normalize(path).TrimStart('/'), StringComparison.Ordinal))
                 ?? throw new ArchiveMemberException($"{byPath.Count} members of the archive {archiveId} match {path} apart from case; give the path exactly as `library members` prints it."),
        };
    }

    /// <summary>
    /// Streams the member's bytes from the file store into <paramref name="destination"/>. The member is never loaded whole.
    /// </summary>
    /// <exception cref="ArchiveMemberException">The file store holds no bytes for the member, or its length differs from the one recorded.</exception>
    public async Task CopyTo(LibraryArchiveMember member, Stream destination, CancellationToken token)
    {
        var holdsNoBytes = new ArchiveMemberException($"The file store holds no bytes for {member.Path} of {member.ArchiveName} (content hash {member.Hash}), so it cannot be written out.");
        if (!await fileStore.HaveFile(member.Identity)) throw holdsNoBytes;

        Stream source;
        try
        {
            source = await fileStore.GetFileStream(member.Identity, token);
        }
        catch (MissingArchiveException)
        {
            // The store lost the bytes between the check above and the open.
            throw holdsNoBytes;
        }
        catch (IOException exception)
        {
            throw new ArchiveMemberException($"Could not read {member.Path} of {member.ArchiveName} from the file store: {exception.Message}", exception);
        }

        await using var _ = source;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            ulong copied = 0;
            int read;
            while ((read = await ReadFromStore(source, buffer, member, token)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), token);
                copied += (ulong)read;
            }

            if (copied != member.Size)
                throw new ArchiveMemberException($"The file store holds {copied} bytes for {member.Path} of {member.ArchiveName}, but the library recorded {member.Size}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<int> ReadFromStore(Stream source, byte[] buffer, LibraryArchiveMember member, CancellationToken token)
    {
        try
        {
            return await source.ReadAsync(buffer.AsMemory(), token);
        }
        catch (IOException exception)
        {
            throw new ArchiveMemberException($"Could not read {member.Path} of {member.ArchiveName} from the file store: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Writes the member to <paramref name="output"/>. The bytes go to a temporary file beside it first, so a failed copy
    /// leaves neither a partial file nor an earlier one overwritten.
    /// </summary>
    public async Task CopyToFile(LibraryArchiveMember member, AbsolutePath output, CancellationToken token)
    {
        var temporary = output.Parent.Combine($".{output.FileName}.{Guid.NewGuid():N}.tmp").ToString();
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await CopyTo(member, file, token);
            }

            File.Move(temporary, output.ToString(), overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ArchiveMemberException($"Could not write {output}: {exception.Message}", exception);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>The archives that were added to the library themselves, not found inside another one.</summary>
    private IEnumerable<LibraryArchive.ReadOnly> Downloads(string? archiveName)
    {
        var archives = LibraryArchive.All(connection.Db).Where(archive => !LibraryArchiveFileEntry.IsMember(connection.Db, archive.Id));
        if (string.IsNullOrEmpty(archiveName)) return archives;

        return archives.Where(archive =>
            archive.AsLibraryFile().AsLibraryItem().Name.Contains(archiveName, StringComparison.OrdinalIgnoreCase)
            || archive.AsLibraryFile().FileName.ToString().Contains(archiveName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every member of the archive and, below each member that is itself an archive, its members, with the path of the
    /// inner archive in front.
    /// </summary>
    private IEnumerable<(LibraryArchiveFileEntry.ReadOnly Entry, string Path)> Entries(LibraryArchive.ReadOnly archive, string prefix)
    {
        foreach (var entry in archive.Children)
        {
            var path = Join(prefix, entry.Path.ToString());
            yield return (entry, path);

            var inner = LibraryArchive.Load(connection.Db, entry.Id);
            if (!inner.IsValid()) continue;
            foreach (var nested in Entries(inner, path)) yield return nested;
        }
    }

    /// <summary>The download an archive sits in, and the path of the archive inside it ("" for the download itself).</summary>
    private (LibraryArchive.ReadOnly Download, string Prefix) Outermost(LibraryArchive.ReadOnly archive)
    {
        var prefix = string.Empty;
        // Nesting is a few levels at most; the bound only keeps a malformed cycle from looping.
        for (var depth = 0; depth < 32; depth++)
        {
            var entry = LibraryArchiveFileEntry.Load(connection.Db, archive.Id);
            if (!entry.IsValid()) break;
            prefix = Join(entry.Path.ToString(), prefix);
            archive = entry.Parent;
        }

        return (archive, prefix);
    }

    private static string Join(string prefix, string path)
    {
        var normalized = ArchiveMemberPattern.Normalize(path).TrimStart('/');
        return prefix.Length == 0 ? normalized : normalized.Length == 0 ? prefix : $"{ArchiveMemberPattern.Normalize(prefix).TrimEnd('/')}/{normalized}";
    }

    private ArchiveSource Describe(LibraryArchive.ReadOnly download)
    {
        var file = download.AsLibraryFile();
        var item = file.AsLibraryItem();
        return new ArchiveSource(download.Id, file, item, kinds.Classify(item));
    }

    private static IReadOnlyList<LibraryArchiveMember> Ordered(List<LibraryArchiveMember> rows)
        => rows.OrderBy(row => row.ArchiveName, StringComparer.Ordinal)
            .ThenBy(row => row.ArchiveId, StringComparer.Ordinal)
            .ThenBy(row => row.Path, StringComparer.Ordinal)
            .ToArray();

    private async ValueTask<LibraryArchiveMember> ToRow(ArchiveSource download, LibraryArchiveFileEntry.ReadOnly entry, string path)
    {
        var member = entry.AsLibraryFile();
        var source = download.Source;
        return new LibraryArchiveMember(
            ArchiveId: download.Id.ToString(),
            ArchiveName: download.Item.Name,
            ArchiveFileName: download.File.FileName.ToString(),
            ArchiveKind: source.Kind,
            ArchiveVersion: source.Version,
            Host: source.Host,
            NexusGameId: source.NexusGameId,
            NexusModId: source.NexusModId,
            NexusFileId: source.NexusFileId,
            ArchiveHash: download.File.Hash.Value.ToString("x16", CultureInfo.InvariantCulture),
            ArchiveSha256: download.File.Sha256.HasValue ? download.File.Sha256.Value.ToString() : null,
            ArchiveSize: download.File.Size.Value,
            Path: path,
            Hash: member.Hash.Value.ToString("x16", CultureInfo.InvariantCulture),
            Size: member.Size.Value,
            InStore: await fileStore.HaveFile(member.Identity))
        {
            Identity = member.Identity,
        };
    }

    /// <summary>A download with the item and source classification every one of its members repeats.</summary>
    private sealed record ArchiveSource(EntityId Id, LibraryFile.ReadOnly File, LibraryItem.ReadOnly Item, LibraryItemKindMatch Source);
}

/// <summary>
/// A refusal of <c>library extract-member</c>: the member asked for is not there to write, or the arguments do not name one.
/// </summary>
public sealed class ArchiveMemberException : UserFacingException
{
    /// <inheritdoc />
    public ArchiveMemberException(string message) : base(message) { }

    /// <inheritdoc />
    public ArchiveMemberException(string message, Exception? innerException) : base(message, innerException) { }

    /// <inheritdoc />
    public override string Title => "Could not write the archive member";
}
