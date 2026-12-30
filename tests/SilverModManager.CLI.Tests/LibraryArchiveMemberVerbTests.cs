using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Library.Listing;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.IO;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.NexusModsApi;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.SingleProcess;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// <c>library members</c> and <c>library extract-member</c>, against archives built in the test database with their
/// members in the file store. Every archive and member name carries a fresh suffix, so rows other tests left in the
/// shared database never match.
/// </summary>
public class LibraryArchiveMemberVerbTests(IServiceProvider provider) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("silvermod-archive-members-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IConnection Connection => provider.GetRequiredService<IConnection>();

    private static string Unique(string stem) => $"{stem}-{Guid.NewGuid():N}";

    private async Task<(int ExitCode, string Output)> Run(params string[] args)
    {
        var renderer = new LoggingRenderer();
        var exitCode = await provider.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, CancellationToken.None);
        var text = renderer.Logs.OfType<Text>().Select(t => t.Template)
            .Concat(renderer.Logs.OfType<Table>().SelectMany(table => table.Rows.Select(row => string.Join(" | ", row.OfType<Text>().Select(cell => cell.Template)))));
        return (exitCode, string.Join("\n", text));
    }

    private sealed record Member(string Path, string Content)
    {
        public byte[] Bytes => Encoding.UTF8.GetBytes(Content);
        public Hash Hash => Bytes.xxHash3();
    }

    /// <summary>An archive with the given members; <paramref name="stored"/> says whether their bytes go in the file store.</summary>
    private async Task<LibraryFile.ReadOnly> AddArchive(string archiveName, Member[] members, bool stored = true, uint? nexusModId = null)
    {
        if (stored)
        {
            await provider.GetRequiredService<IFileStore>().BackupFiles(members.Select(m =>
                new ArchivedFileEntry(new MemoryStreamFactory(m.Path, new MemoryStream(m.Bytes)), FileIdentity.XxHash3(m.Hash), Size.FromLong(m.Bytes.Length))));
        }

        using var tx = Connection.BeginTransaction();
        var archiveFile = new LibraryFile.New(tx, out var archiveId)
        {
            FileName = archiveName,
            Hash = Hash.From((ulong)Random.Shared.NextInt64()),
            Size = Size.From(1234),
            LibraryItem = new LibraryItem.New(tx, archiveId) { Name = archiveName },
        };
        var archive = new LibraryArchive.New(tx, archiveId) { IsArchive = true, LibraryFile = archiveFile };

        foreach (var member in members)
        {
            var memberId = tx.TempId();
            _ = new LibraryArchiveFileEntry.New(tx, memberId)
            {
                Path = member.Path,
                ParentId = archive.Id,
                LibraryFile = new LibraryFile.New(tx, memberId)
                {
                    FileName = member.Path.Split('/').Last(),
                    Hash = member.Hash,
                    Size = Size.From((ulong)member.Bytes.Length),
                    LibraryItem = new LibraryItem.New(tx, memberId) { Name = member.Path },
                },
            };
        }

        if (nexusModId is { } modId)
        {
            var page = new NexusModsModPageMetadata.New(tx)
            {
                Uid = new ModUid(ModId.From(modId), NexusModsGameId.From(4333)),
                Name = archiveName + " page",
                GameDomain = GameDomain.From("eldenring"),
                UpdatedAt = DateTimeOffset.UnixEpoch.UtcDateTime,
                DataUpdatedAt = DateTimeOffset.UnixEpoch.UtcDateTime,
            };
            var metadata = new NexusModsFileMetadata.New(tx)
            {
                Uid = new FileUid(FileId.From(modId + 1000), NexusModsGameId.From(4333)),
                Name = archiveName,
                Version = "1.2",
                UploadedAt = DateTimeOffset.UnixEpoch.UtcDateTime,
                ModPageId = page,
            };
            tx.Add(archiveId, NexusModsLibraryItem.FileMetadataId, metadata.Id);
            tx.Add(archiveId, NexusModsLibraryItem.ModPageMetadataId, page.Id);
        }

        var result = await tx.Commit();
        return result.Remap(archiveFile);
    }

    private static JsonObject[] Rows(string output) => JsonNode.Parse(output)!.AsArray().Select(n => n!.AsObject()).ToArray();

    [Fact]
    public async Task ASuffixPatternFindsANestedMemberWhateverTheCaseAndSeparator()
    {
        var name = Unique("fomod-mod") + ".zip";
        var config = new Member("Data/FOMOD/ModuleConfig.xml", "<config/>");
        var archive = await AddArchive(name, [config, new Member("Data/readme.txt", "read me")]);

        foreach (var pattern in new[] { "fomod/moduleconfig.xml", "FOMOD\\ModuleConfig.XML", "ModuleConfig.xml", "*/fomod/ModuleConfig.xml", "Data\\*\\ModuleConfig.xml" })
        {
            var (exitCode, output) = await Run("library", "members", "--pattern", pattern, "--archive", name, "--json");

            exitCode.Should().Be(0, output);
            var row = Rows(output).Should().ContainSingle($"pattern {pattern} should match the one member").Subject;
            ((string?)row["archiveId"]).Should().Be(archive.Id.ToString());
            ((string?)row["archiveName"]).Should().Be(name);
            ((string?)row["path"]).Should().Be("Data/FOMOD/ModuleConfig.xml");
            ((string?)row["hash"]).Should().Be(config.Hash.Value.ToString("x16"));
            ((long?)row["size"]).Should().Be(config.Bytes.Length);
        }
    }

    [Fact]
    public async Task AGlobWithALeadingWildcardAlsoMatchesAMemberAtTheTopOfTheArchive()
    {
        var name = Unique("top") + ".zip";
        await AddArchive(name, [new Member("fomod/ModuleConfig.xml", "<top/>")]);

        var (_, output) = await Run("library", "members", "-p", "*/fomod/ModuleConfig.xml", "-a", name, "-j");

        Rows(output).Select(r => (string?)r["path"]).Should().Equal("fomod/ModuleConfig.xml");
    }

    [Fact]
    public async Task APatternMatchesWholePathSegmentsOnly()
    {
        var name = Unique("segments") + ".zip";
        await AddArchive(name, [new Member("Data/notfomod/ModuleConfig.xml", "<no/>")]);

        var (exitCode, output) = await Run("library", "members", "-p", "fomod/ModuleConfig.xml", "-a", name, "-j");

        exitCode.Should().Be(0, output);
        Rows(output).Should().BeEmpty();
    }

    [Fact]
    public async Task APatternThatMatchesNothingIsAnEmptyResultAndExitCodeZero()
    {
        var name = Unique("nomatch") + ".zip";
        await AddArchive(name, [new Member("Data/a.txt", "a")]);

        var (jsonExit, json) = await Run("library", "members", "-p", "*/nothing-like-this.bin", "-a", name, "-j");
        var (textExit, text) = await Run("library", "members", "-p", "*/nothing-like-this.bin", "-a", name);

        jsonExit.Should().Be(0, json);
        JsonNode.Parse(json)!.AsArray().Should().BeEmpty();
        textExit.Should().Be(0, text);
        text.Should().Contain("No archive member");
    }

    [Fact]
    public async Task TheArchiveNameFilterNarrowsTheMatches()
    {
        var stem = Unique("shared");
        var first = await AddArchive(stem + "-first.zip", [new Member($"{stem}/fomod/ModuleConfig.xml", "<one/>")]);
        var second = await AddArchive(stem + "-second.zip", [new Member($"{stem}/fomod/ModuleConfig.xml", "<two/>")]);

        var (_, both) = await Run("library", "members", "-p", $"{stem}/fomod/ModuleConfig.xml", "-j");
        var (_, onlySecond) = await Run("library", "members", "-p", $"{stem}/fomod/ModuleConfig.xml", "-a", stem.ToUpperInvariant() + "-SECOND", "-j");

        Rows(both).Select(r => (string?)r["archiveId"]).Should().BeEquivalentTo([first.Id.ToString(), second.Id.ToString()]);
        Rows(onlySecond).Select(r => (string?)r["archiveId"]).Should().Equal(second.Id.ToString());
    }

    [Fact]
    public async Task EachRowCarriesTheArchivesSourceIdentity()
    {
        var name = Unique("sourced") + ".zip";
        var archive = await AddArchive(name, [new Member("Data/a.esp", "plugin")], nexusModId: 4242);

        var (_, output) = await Run("library", "members", "-p", "a.esp", "-a", name, "-j");

        var row = Rows(output).Single();
        ((string?)row["archiveKind"]).Should().Be("nexus-mod-file");
        ((long?)row["nexusGameId"]).Should().Be(4333);
        ((long?)row["nexusModId"]).Should().Be(4242);
        ((long?)row["nexusFileId"]).Should().Be(5242);
        ((string?)row["archiveVersion"]).Should().Be("1.2");
        ((string?)row["archiveFileName"]).Should().Be(name);
        ((string?)row["archiveHash"]).Should().Be(archive.Hash.Value.ToString("x16"));
        ((long?)row["archiveSize"]).Should().Be(1234);
        ((bool?)row["inStore"]).Should().BeTrue();
    }

    [Fact]
    public async Task ARowSaysWhenTheMembersBytesAreNotInTheStore()
    {
        var name = Unique("unstored") + ".zip";
        await AddArchive(name, [new Member("Data/gone.esp", Unique("never stored"))], stored: false);

        var (_, output) = await Run("library", "members", "-p", "gone.esp", "-a", name, "-j");

        ((bool?)Rows(output).Single()["inStore"]).Should().BeFalse();
    }

    [Fact]
    public async Task TheTableListsTheArchiveThePathAndTheHash()
    {
        var name = Unique("table") + ".zip";
        var member = new Member("Data/table.esp", "table bytes");
        await AddArchive(name, [member]);

        var (exitCode, output) = await Run("library", "members", "-p", "table.esp", "-a", name);

        exitCode.Should().Be(0, output);
        output.Should().Contain(name).And.Contain("Data/table.esp").And.Contain(member.Hash.Value.ToString("x16"));
    }

    [Fact]
    public async Task ExtractingByHashWritesTheMembersBytes()
    {
        var content = Unique("exact bytes\r\n\0 and a binary tail ");
        var member = new Member("Data/Extract/me.bin", content);
        await AddArchive(Unique("extract") + ".zip", [member]);
        var target = Path.Combine(_root, "me.bin");

        var (exitCode, output) = await Run("library", "extract-member", "--hash", member.Hash.Value.ToString("x16"), "--out", target);

        exitCode.Should().Be(0, output);
        (await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)).Should().Equal(member.Bytes);
        Directory.GetFiles(_root).Should().ContainSingle("no temporary file is left next to the output");
    }

    [Fact]
    public async Task ExtractingByArchiveIdAndPathWritesTheMembersBytes()
    {
        var first = new Member("Data/same.txt", "first archive version");
        var second = new Member("Data/same.txt", "second archive version");
        var archive = await AddArchive(Unique("by-path-one") + ".zip", [first]);
        await AddArchive(Unique("by-path-two") + ".zip", [second]);
        var target = Path.Combine(_root, "same.txt");

        var (exitCode, output) = await Run("library", "extract-member", "--archive-id", archive.Id.ToString(), "--path", "data\\SAME.txt", "--out", target);

        exitCode.Should().Be(0, output);
        (await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken)).Should().Be(first.Content);
    }

    [Fact]
    public async Task CopyingToAStreamWritesTheMembersBytes()
    {
        var member = new Member("Data/stdout.txt", Unique("to stdout"));
        await AddArchive(Unique("stdout") + ".zip", [member]);
        using var destination = new MemoryStream();

        var extractor = provider.GetRequiredService<LibraryArchiveMembers>();
        var found = (await extractor.FindByIdentity(FileIdentity.XxHash3(member.Hash))).First();
        await extractor.CopyTo(found, destination, CancellationToken.None);

        destination.ToArray().Should().Equal(member.Bytes);
    }

    [Fact]
    public async Task ExtractingAnUnknownHashRefusesPlainlyAndWritesNothing()
    {
        var target = Path.Combine(_root, "none.bin");

        var (exitCode, output) = await Run("library", "extract-member", "--hash", "0123456789abcdef", "--out", target);

        exitCode.Should().Be(1, output);
        output.Should().Contain("0123456789abcdef").And.Contain("no archive member").And.NotContain("   at ").And.NotContain("Exception");
        File.Exists(target).Should().BeFalse();
    }

    [Fact]
    public async Task ExtractingAMemberWhoseBytesAreNotInTheStoreRefusesPlainly()
    {
        var member = new Member("Data/missing.bin", Unique("not stored"));
        await AddArchive(Unique("missing") + ".zip", [member], stored: false);
        var target = Path.Combine(_root, "missing.bin");

        var (exitCode, output) = await Run("library", "extract-member", "--hash", member.Hash.Value.ToString("x16"), "--out", target);

        exitCode.Should().Be(1, output);
        output.Should().Contain("file store").And.NotContain("   at ");
        File.Exists(target).Should().BeFalse();
    }

    [Fact]
    public async Task ExtractingWithAnUnparsableHashRefuses()
    {
        var (exitCode, output) = await Run("library", "extract-member", "--hash", "not-a-hash", "--out", Path.Combine(_root, "x"));

        exitCode.Should().Be(1, output);
        output.Should().Contain("not-a-hash");
    }

    [Fact]
    public async Task ExtractingNeedsEitherAHashOrAnArchiveAndPath()
    {
        var (neither, neitherOutput) = await Run("library", "extract-member", "--out", Path.Combine(_root, "x"));
        var (pathOnly, pathOutput) = await Run("library", "extract-member", "--path", "a.txt", "--out", Path.Combine(_root, "x"));

        neither.Should().Be(1, neitherOutput);
        pathOnly.Should().Be(1, pathOutput);
        neitherOutput.Should().Contain("--hash");
    }

    /// <summary>A download whose only member is itself an archive holding <paramref name="inner"/>, as the library stores nested archives.</summary>
    private async Task<(LibraryFile.ReadOnly Outer, LibraryFile.ReadOnly Inner)> AddNestedArchive(string outerName, string innerName, Member[] inner)
    {
        await provider.GetRequiredService<IFileStore>().BackupFiles(inner.Select(m =>
            new ArchivedFileEntry(new MemoryStreamFactory(m.Path, new MemoryStream(m.Bytes)), FileIdentity.XxHash3(m.Hash), Size.FromLong(m.Bytes.Length))));

        using var tx = Connection.BeginTransaction();
        var outerFile = new LibraryFile.New(tx, out var outerId)
        {
            FileName = outerName,
            Hash = Hash.From((ulong)Random.Shared.NextInt64()),
            Size = Size.From(1234),
            LibraryItem = new LibraryItem.New(tx, outerId) { Name = outerName },
        };
        var outer = new LibraryArchive.New(tx, outerId) { IsArchive = true, LibraryFile = outerFile };

        var innerId = tx.TempId();
        var innerFile = new LibraryFile.New(tx, innerId)
        {
            FileName = innerName,
            Hash = Hash.From((ulong)Random.Shared.NextInt64()),
            Size = Size.From(99),
            LibraryItem = new LibraryItem.New(tx, innerId) { Name = innerName },
        };
        var innerArchive = new LibraryArchive.New(tx, innerId) { IsArchive = true, LibraryFile = innerFile };
        _ = new LibraryArchiveFileEntry.New(tx, innerId) { Path = innerName, ParentId = outer.Id, LibraryFile = innerFile };

        foreach (var member in inner)
        {
            var memberId = tx.TempId();
            _ = new LibraryArchiveFileEntry.New(tx, memberId)
            {
                Path = member.Path,
                ParentId = innerArchive.Id,
                LibraryFile = new LibraryFile.New(tx, memberId)
                {
                    FileName = member.Path.Split('/').Last(),
                    Hash = member.Hash,
                    Size = Size.From((ulong)member.Bytes.Length),
                    LibraryItem = new LibraryItem.New(tx, memberId) { Name = member.Path },
                },
            };
        }

        var result = await tx.Commit();
        return (result.Remap(outerFile), result.Remap(innerFile));
    }

    [Fact]
    public async Task AMemberOfANestedArchiveIsListedUnderTheDownloadItCameIn()
    {
        var name = Unique("nested") + ".zip";
        var config = new Member("fomod/ModuleConfig.xml", "<nested/>");
        var (outer, _) = await AddNestedArchive(name, "Main.7z", [config]);

        var (exitCode, output) = await Run("library", "members", "-p", "fomod/ModuleConfig.xml", "-a", name, "-j");

        exitCode.Should().Be(0, output);
        var row = Rows(output).Should().ContainSingle().Subject;
        ((string?)row["archiveId"]).Should().Be(outer.Id.ToString());
        ((string?)row["archiveName"]).Should().Be(name);
        ((string?)row["path"]).Should().Be("Main.7z/fomod/ModuleConfig.xml");
        ((string?)row["hash"]).Should().Be(config.Hash.Value.ToString("x16"));
    }

    [Fact]
    public async Task ANestedMemberIsExtractedByTheDownloadsIdAndItsFullPath()
    {
        var name = Unique("nested-extract") + ".zip";
        var config = new Member("fomod/ModuleConfig.xml", Unique("<nested bytes/>"));
        var (outer, _) = await AddNestedArchive(name, "Main.7z", [config]);
        var byHash = Path.Combine(_root, "nested-hash.xml");
        var byPath = Path.Combine(_root, "nested-path.xml");

        var viaHash = await Run("library", "extract-member", "-x", config.Hash.Value.ToString("x16"), "-o", byHash);
        var viaPath = await Run("library", "extract-member", "--archive-id", outer.Id.ToString(), "-p", "main.7z\\FOMOD/ModuleConfig.xml", "-o", byPath);

        viaHash.ExitCode.Should().Be(0, viaHash.Output);
        viaPath.ExitCode.Should().Be(0, viaPath.Output);
        (await File.ReadAllBytesAsync(byHash, TestContext.Current.CancellationToken)).Should().Equal(config.Bytes);
        (await File.ReadAllBytesAsync(byPath, TestContext.Current.CancellationToken)).Should().Equal(config.Bytes);
    }

    [Fact]
    public async Task ADotInAPatternIsLiteralAndRegexCharactersInANameAreMatchedAsText()
    {
        var name = Unique("escape") + ".zip";
        await AddArchive(name, [new Member("a.esp", "dot"), new Member("aXesp", "no dot"), new Member("Data/Mod [v2] (x) +.esp", "brackets")]);

        var dot = Rows((await Run("library", "members", "-p", "a.esp", "-a", name, "-j")).Output);
        var brackets = Rows((await Run("library", "members", "-p", "Mod [v2] (x) +.esp", "-a", name, "-j")).Output);

        dot.Select(r => (string?)r["path"]).Should().Equal("a.esp");
        brackets.Select(r => (string?)r["path"]).Should().Equal("Data/Mod [v2] (x) +.esp");
    }

    [Fact]
    public async Task AQuestionMarkMatchesOneCharacterButNotASeparator()
    {
        var name = Unique("question") + ".zip";
        await AddArchive(name, [new Member("Data/a1.esp", "one"), new Member("Data/a12.esp", "two"), new Member("Data/a/.esp", "slash")]);

        var (_, output) = await Run("library", "members", "-p", "Data/a?.esp", "-a", name, "-j");

        Rows(output).Select(r => (string?)r["path"]).Should().Equal("Data/a1.esp");
    }

    [Theory]
    [InlineData("")]
    [InlineData("*/")]
    [InlineData("fomod/")]
    public async Task APatternWithNoFileNameIsRefusedInsteadOfMatchingNothing(string pattern)
    {
        var (exitCode, output) = await Run("library", "members", "-p", pattern, "-j");

        exitCode.Should().Be(1, output);
        output.Should().Contain("file name").And.NotContain("   at ");
    }

    [Fact]
    public async Task ManyWildcardsAgainstALongPathFinishWithoutAnException()
    {
        var name = Unique("wildcards") + ".zip";
        await AddArchive(name, [new Member(string.Join('/', Enumerable.Repeat("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 20)) + "/x.txt", "deep")]);

        var (exitCode, output) = await Run("library", "members", "-p", "*a*a*a*a*a*a*a*a*a*a*a*a*b", "-a", name, "-j");

        exitCode.Should().Be(0, output);
        Rows(output).Should().BeEmpty();
    }

    [Fact]
    public async Task ExtractingNeedsAnOutputFile()
    {
        var member = new Member("Data/needs-out.txt", Unique("needs out"));
        await AddArchive(Unique("needs-out") + ".zip", [member]);

        var (exitCode, output) = await Run("library", "extract-member", "-x", member.Hash.Value.ToString("x16"));

        exitCode.Should().NotBe(0, output);
        output.Should().Contain("out");
    }

    [Fact]
    public async Task ExtractingRefusesBothAHashAndAPath()
    {
        var (exitCode, output) = await Run("library", "extract-member", "-x", "0123456789abcdef", "-p", "a.txt", "-o", Path.Combine(_root, "both"));

        exitCode.Should().Be(1, output);
        output.Should().Contain("not both");
    }

    [Fact]
    public async Task ExtractingWithAnUnparsableArchiveIdRefuses()
    {
        var (exitCode, output) = await Run("library", "extract-member", "--archive-id", "not-an-id", "-p", "a.txt", "-o", Path.Combine(_root, "bad-id"));

        exitCode.Should().Be(1, output);
        output.Should().Contain("not-an-id");
    }

    [Fact]
    public async Task ExtractingAPathThatDiffersOnlyByCaseNeedsTheExactSpelling()
    {
        var archive = await AddArchive(Unique("case") + ".zip", [new Member("Data/Same.txt", "upper"), new Member("Data/same.txt", "lower")]);

        var (exitCode, output) = await Run("library", "extract-member", "--archive-id", archive.Id.ToString(), "-p", "DATA/SAME.TXT", "-o", Path.Combine(_root, "case"));

        exitCode.Should().Be(1, output);
        output.Should().Contain("2 members");
    }

    [Fact]
    public async Task ExtractingToAMissingFolderRefusesPlainly()
    {
        var member = new Member("Data/nowhere.txt", Unique("nowhere"));
        await AddArchive(Unique("nowhere") + ".zip", [member]);

        var (exitCode, output) = await Run("library", "extract-member", "-x", member.Hash.Value.ToString("x16"), "-o", Path.Combine(_root, "no-such-folder", "out.txt"));

        exitCode.Should().Be(1, output);
        output.Should().Contain("Could not write").And.NotContain("   at ");
    }

    [Fact]
    public async Task ExtractingOverAnExistingFileReplacesIt()
    {
        var member = new Member("Data/replace.txt", Unique("replacement"));
        await AddArchive(Unique("replace") + ".zip", [member]);
        var target = Path.Combine(_root, "replace.txt");
        await File.WriteAllTextAsync(target, "old and much longer than the replacement text", TestContext.Current.CancellationToken);

        var (exitCode, output) = await Run("library", "extract-member", "-x", member.Hash.Value.ToString("x16"), "-o", target);

        exitCode.Should().Be(0, output);
        (await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)).Should().Equal(member.Bytes);
    }

    [Fact]
    public async Task ExtractingAMemberWhoseRecordedSizeIsWrongRefusesAndLeavesNoFile()
    {
        var member = new Member("Data/size.txt", Unique("wrong size"));
        await provider.GetRequiredService<IFileStore>().BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory(member.Path, new MemoryStream(member.Bytes)), FileIdentity.XxHash3(member.Hash), Size.FromLong(member.Bytes.Length))]);
        using (var tx = Connection.BeginTransaction())
        {
            var archiveFile = new LibraryFile.New(tx, out var archiveId)
            {
                FileName = Unique("size") + ".zip", Hash = Hash.From((ulong)Random.Shared.NextInt64()), Size = Size.From(1), LibraryItem = new LibraryItem.New(tx, archiveId) { Name = "size" },
            };
            var archive = new LibraryArchive.New(tx, archiveId) { IsArchive = true, LibraryFile = archiveFile };
            var memberId = tx.TempId();
            _ = new LibraryArchiveFileEntry.New(tx, memberId)
            {
                Path = member.Path, ParentId = archive.Id,
                LibraryFile = new LibraryFile.New(tx, memberId) { FileName = "size.txt", Hash = member.Hash, Size = Size.From((ulong)member.Bytes.Length + 7), LibraryItem = new LibraryItem.New(tx, memberId) { Name = member.Path } },
            };
            await tx.Commit();
        }

        var target = Path.Combine(_root, "size.txt");
        var (exitCode, output) = await Run("library", "extract-member", "-x", member.Hash.Value.ToString("x16"), "-o", target);

        exitCode.Should().Be(1, output);
        output.Should().Contain("recorded");
        File.Exists(target).Should().BeFalse();
        Directory.GetFiles(_root, ".*", SearchOption.TopDirectoryOnly).Should().BeEmpty();
    }

    [Fact]
    public async Task NeitherCommandWritesTheDatabase()
    {
        var member = new Member("Data/readonly.esp", Unique("read only"));
        var archive = await AddArchive(Unique("readonly") + ".zip", [member]);

        // Other tests commit to the shared database while this one runs, so a transaction counter would move for
        // reasons that have nothing to do with these commands. The rows these commands read are the ones to compare:
        // a back-filled digest or a touched entry would add or change a datom on them.
        string Snapshot()
        {
            var db = Connection.Db;
            var ids = LibraryArchive.Load(db, archive.Id).Children.Select(child => child.Id).Prepend(archive.Id);
            return string.Join("\n", ids.SelectMany(id => db.Get(id).Select(datom => datom.ToString())).Order(StringComparer.Ordinal));
        }

        var before = Snapshot();
        before.Should().NotBeEmpty();

        var listed = await Run("library", "members", "-p", "readonly.esp", "-j");
        var target = Path.Combine(_root, "readonly.esp");
        var extracted = await Run("library", "extract-member", "-x", member.Hash.Value.ToString("x16"), "-o", target);
        var refused = await Run("library", "extract-member", "-x", "0123456789abcdef", "-o", Path.Combine(_root, "unknown"));

        listed.ExitCode.Should().Be(0, listed.Output);
        extracted.ExitCode.Should().Be(0, extracted.Output);
        refused.ExitCode.Should().Be(1, refused.Output);
        (await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken)).Should().Equal(member.Bytes);
        Snapshot().Should().Be(before);
    }
}
