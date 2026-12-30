using System.IO.Compression;
using System.Security.Cryptography;
using FluentAssertions;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Backend;
using SilverModManager.Library.Tests.DownloadsService;
using SilverModManager.MnemonicDB.Abstractions;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Library;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.Library.Tests;

public class AddLibraryFileJobTests(IServiceProvider serviceProvider, IConnection connection, TemporaryFileManager temporaryFileManager)
{
    // 7z-with-symlinks.7z holds links aimed at an absolute path and at ../outside-secret.txt next to the
    // extraction folder, plus links to files and a folder inside the archive. The secret is unreadable, so
    // reading through a link that escaped would fail the import instead of quietly hashing it.
    [Fact]
    public async Task ImportingAnArchiveWithSymlinksNeverReadsOutsideTheArchive()
    {
        // The extraction folder is created next to this one, so ../ from its root lands here.
        await using var sibling = temporaryFileManager.CreateFolder();
        var secret = sibling.Path.Parent.Combine("outside-secret.txt");
        await secret.WriteAllTextAsync("private", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(secret.ToString(), UnixFileMode.None);

        try
        {
            var archive = FileSystem.Shared.GetKnownPath(KnownPath.CurrentDirectory).Combine("Resources/7z-with-symlinks.7z");

            using var tx = connection.BeginTransaction();
            var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, archive, UnassignedAcquisition.Instance);
            var result = await tx.Commit();

            result.Remap(libraryFile).TryGetAsLibraryArchive(out var libraryArchive).Should().BeTrue();
            libraryArchive.Children.Select(c => c.Path.ToString()).Should().BeEquivalentTo(
                "real.txt", "sub/inner.txt", "link-file", "link-chain", "link-sub-file"
            );
        }
        finally
        {
            File.SetUnixFileMode(secret.ToString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(secret.ToString());
        }
    }

    [Fact]
    public async Task AddingAFileRecordsItsSha256()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var file = folder.Path.Combine("plain.bin");
        var bytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 31)).ToArray();
        await File.WriteAllBytesAsync(file.ToString(), bytes, TestContext.Current.CancellationToken);

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, file, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var stored = result.Remap(libraryFile);
        stored.Sha256.HasValue.Should().BeTrue();
        stored.Sha256.Value.ToString().Should().Be(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    [Fact]
    public async Task NestedArchiveEntriesHaveNoSha256()
    {
        var archive = FileSystem.Shared.GetKnownPath(KnownPath.CurrentDirectory).Combine("Resources/7z-with-symlinks.7z");

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, archive, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var stored = result.Remap(libraryFile);
        stored.Sha256.HasValue.Should().BeTrue("the archive itself is a top-level file");
        stored.TryGetAsLibraryArchive(out var libraryArchive).Should().BeTrue();
        libraryArchive.Children.Should().NotBeEmpty();
        libraryArchive.Children.Should().OnlyContain(child => !child.AsLibraryFile().Sha256.HasValue);
    }

    [Fact]
    public async Task AddingAFileRecordsItsXxHash64()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var file = folder.Path.Combine("plain.bin");
        var bytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 17)).ToArray();
        await File.WriteAllBytesAsync(file.ToString(), bytes, TestContext.Current.CancellationToken);

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, file, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var stored = result.Remap(libraryFile);
        stored.XxHash64.HasValue.Should().BeTrue();
        stored.XxHash64.Value.Should().Be(Xx64Hasher.Hash(bytes));
    }

    [Fact]
    public async Task AddingAZipRecordsXxHash64OnTheArchiveAndEveryMember()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var zipPath = folder.Path.Combine("pack.zip");
        var members = new Dictionary<string, byte[]>
        {
            ["a.txt"] = "first member"u8.ToArray(),
            ["sub/b.bin"] = Enumerable.Range(0, 3000).Select(i => (byte)(i * 5)).ToArray(),
        };
        using (var zip = new ZipArchive(File.Create(zipPath.ToString()), ZipArchiveMode.Create))
        {
            foreach (var (name, bytes) in members)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        }

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, zipPath, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var stored = result.Remap(libraryFile);
        await using (var stream = zipPath.Read())
            stored.XxHash64.Value.Should().Be(await Xx64Hasher.HashAsync(stream, cancellationToken: TestContext.Current.CancellationToken));

        stored.TryGetAsLibraryArchive(out var libraryArchive).Should().BeTrue();
        libraryArchive.Children.Should().HaveCount(members.Count);
        foreach (var child in libraryArchive.Children)
        {
            var file = child.AsLibraryFile();
            file.XxHash64.HasValue.Should().BeTrue();
            file.XxHash64.Value.Should().Be(Xx64Hasher.Hash(members[child.Path.ToString()]));
        }
    }

    // The inner zip stores "filename_with_" + 0x8B + "o" + 0x94 + ".txt" as raw code page 437 bytes (no UTF-8 flag).
    [Fact]
    public async Task AnArchiveHoldingAZipWithLegacyEncodedNamesCanBeAdded()
    {
        var archive = FileSystem.Shared.GetKnownPath(KnownPath.CurrentDirectory).Combine("Resources/7z-with-cp437-zip.7z");

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, archive, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        result.Remap(libraryFile).TryGetAsLibraryArchive(out var outer).Should().BeTrue();
        var inner = outer.Children.Should().ContainSingle().Which;
        inner.Path.ToString().Should().Be("legacy-names.zip");
        inner.AsLibraryFile().TryGetAsLibraryArchive(out var innerArchive).Should().BeTrue();
        innerArchive.Children.Select(c => c.Path.ToString()).Should().Equal("filename_with_\u00EFo\u00F6.txt");
    }

    [Fact]
    public async Task ANestedArchiveThatCannotBeOpenedIsKeptAsAPlainFile()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var outerPath = folder.Path.Combine("outer.zip");
        // Starts like a zip so the signature check accepts it, but is cut off after the first bytes.
        byte[] broken = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00, 0xDE, 0xAD, 0xBE, 0xEF];
        using (var zip = new ZipArchive(File.Create(outerPath.ToString()), ZipArchiveMode.Create))
        {
            using (var entry = zip.CreateEntry("broken.zip").Open()) entry.Write(broken);
            using (var entry = zip.CreateEntry("fine.txt").Open()) entry.Write("fine"u8);
        }

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, outerPath, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var stored = result.Remap(libraryFile);
        stored.Sha256.Value.ToString().Should().Be(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(outerPath.ToString(), TestContext.Current.CancellationToken))).ToLowerInvariant());
        stored.TryGetAsLibraryArchive(out var outer).Should().BeTrue();
        outer.Children.Select(c => c.Path.ToString()).Should().BeEquivalentTo("broken.zip", "fine.txt");

        var brokenEntry = outer.Children.Single(c => c.Path.ToString() == "broken.zip").AsLibraryFile();
        brokenEntry.TryGetAsLibraryArchive(out _).Should().BeFalse("an archive that can't be opened is recorded as the file it is");
        brokenEntry.Size.Value.Should().Be((ulong)broken.Length);
    }

    [Fact]
    public async Task AnArchiveNestedInADownloadKeepsItsOwnBytesInTheFileStore()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var innerBytes = BuildZip(("deep.txt", "deep member"u8.ToArray()));
        var outerPath = folder.Path.Combine("outer.zip");
        using (var zip = new ZipArchive(File.Create(outerPath.ToString()), ZipArchiveMode.Create))
        {
            using (var entry = zip.CreateEntry("lib/inner.zip").Open()) entry.Write(innerBytes);
        }

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, outerPath, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        result.Remap(libraryFile).TryGetAsLibraryArchive(out var outer).Should().BeTrue();
        var inner = outer.Children.Should().ContainSingle().Which.AsLibraryFile();
        inner.TryGetAsLibraryArchive(out _).Should().BeTrue("the library still lists what is inside it");

        var store = serviceProvider.GetRequiredService<IFileStore>();
        (await store.HaveFile(inner.Identity)).Should().BeTrue("a directive can copy the nested archive whole");
        await using var kept = await store.GetFileStream(inner.Identity, TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await kept.CopyToAsync(copy, TestContext.Current.CancellationToken);
        copy.ToArray().Should().Equal(innerBytes);
    }

    [Fact]
    public async Task FetchingAHeldArchiveAgainKeepsOneRowAndStoresTheNestedBytesItLacked()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var innerBytes = BuildZip(("again.txt", "member of the nested archive"u8.ToArray()));
        var outerPath = folder.Path.Combine("outer.zip");
        using (var zip = new ZipArchive(File.Create(outerPath.ToString()), ZipArchiveMode.Create))
        {
            using var entry = zip.CreateEntry("lib/inner.zip").Open();
            entry.Write(innerBytes);
        }
        var outerBytes = await File.ReadAllBytesAsync(outerPath.ToString(), TestContext.Current.CancellationToken);

        // The library as an earlier import left it: rows for the archive and the nested archive, no bytes for the latter.
        EntityId held;
        using (var seed = connection.BeginTransaction())
        {
            var outer = SeedFile(seed, "outer.zip", outerBytes);
            var outerArchive = new LibraryArchive.New(seed, outer.Id) { IsArchive = true, LibraryFile = outer };
            var inner = SeedFile(seed, "inner.zip", innerBytes);
            _ = new LibraryArchive.New(seed, inner.Id) { IsArchive = true, LibraryFile = inner };
            _ = new LibraryArchiveFileEntry.New(seed, inner.Id) { Path = "lib/inner.zip", LibraryFile = inner, ParentId = outerArchive.Id };
            held = (await seed.Commit()).Remap(outer).Id;
        }

        var store = serviceProvider.GetRequiredService<IFileStore>();
        var innerIdentity = FileIdentity.XxHash3(innerBytes.xxHash3());
        (await store.HaveFile(innerIdentity)).Should().BeFalse("this is how the earlier import left it");

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, outerPath, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        result.Remap(libraryFile).Id.Should().Be(held, "the fetch reuses the copy the library holds");
        connection.Db.Datoms(LibraryFile.Hash, outerBytes.xxHash3()).Should().ContainSingle("a second row for the same archive is a duplicate");
        LibraryArchive.Load(connection.Db, held).Children.Should().ContainSingle("the nested archive is listed once");
        (await store.HaveFile(innerIdentity)).Should().BeTrue("the fetch brings back the nested archive's bytes");
    }

    [Fact]
    public async Task AddingAnArchiveWithANestedArchiveCleansUpItsExtractionFolders()
    {
        await using var folder = temporaryFileManager.CreateFolder();
        var innerBytes = BuildZip(("inside.txt", "nested payload"u8.ToArray()));
        var outerPath = folder.Path.Combine("outer-cleanup.zip");
        await File.WriteAllBytesAsync(outerPath.ToString(), BuildZip(("inner.zip", innerBytes)), TestContext.Current.CancellationToken);

        var tempRoot = folder.Path.Parent;
        var before = Directory.GetDirectories(tempRoot.ToString()).ToHashSet();

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, outerPath, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var leaked = Directory.GetDirectories(tempRoot.ToString()).Except(before).ToArray();
        leaked.Should().BeEmpty("the job must dispose its extraction folders once finished");

        result.Remap(libraryFile).TryGetAsLibraryArchive(out var outer).Should().BeTrue();
        var inner = outer.Children.Should().ContainSingle().Which.AsLibraryFile();
        inner.TryGetAsLibraryArchive(out var innerArchive).Should().BeTrue();
        innerArchive.Children.Select(c => c.Path.ToString()).Should().Equal("inside.txt");
    }

    [Fact]
    public async Task NestedArchivesPastTheDepthLimitAreKeptAsPlainFiles()
    {
        await using var folder = temporaryFileManager.CreateFolder();

        // Build outer.zip -> level1.zip -> level2.zip -> level3.zip -> level4.zip -> level5.zip -> payload.txt.
        // Depth 0 is outer.zip; levels 1..4 are expanded; level5.zip exceeds the depth cap of 4 and stays a plain file.
        var level5Bytes = BuildZip(("payload.txt", "deep leaf"u8.ToArray()));
        var level4Bytes = BuildZip(("level5.zip", level5Bytes));
        var level3Bytes = BuildZip(("level4.zip", level4Bytes));
        var level2Bytes = BuildZip(("level3.zip", level3Bytes));
        var level1Bytes = BuildZip(("level2.zip", level2Bytes));
        var outerPath = folder.Path.Combine("deep-nested.zip");
        await File.WriteAllBytesAsync(outerPath.ToString(), BuildZip(("level1.zip", level1Bytes)), TestContext.Current.CancellationToken);

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(serviceProvider, tx, outerPath, UnassignedAcquisition.Instance);
        var result = await tx.Commit();

        var current = result.Remap(libraryFile);
        foreach (var expectedName in new[] { "level1.zip", "level2.zip", "level3.zip", "level4.zip" })
        {
            current.TryGetAsLibraryArchive(out var archive).Should().BeTrue($"{expectedName} parent should be expanded");
            var child = archive.Children.Should().ContainSingle().Which;
            child.Path.ToString().Should().Be(expectedName);
            current = child.AsLibraryFile();
        }

        current.TryGetAsLibraryArchive(out var level4Archive).Should().BeTrue("level4.zip is at the depth limit and should still be expanded");
        var level5Entry = level4Archive.Children.Should().ContainSingle().Which;
        level5Entry.Path.ToString().Should().Be("level5.zip");

        var level5File = level5Entry.AsLibraryFile();
        level5File.TryGetAsLibraryArchive(out _).Should().BeFalse("level5.zip exceeds the nested archive depth limit and must stay a plain file");
        level5File.Size.Value.Should().Be((ulong)level5Bytes.Length);

        var store = serviceProvider.GetRequiredService<IFileStore>();
        (await store.HaveFile(level5File.Identity)).Should().BeTrue("the unexpanded nested archive's own bytes must still be stored");
    }

    [Fact]
    public async Task NestedArchivesPastTheExtractedByteBudgetAreKeptAsPlainFilesWithoutCappingTopLevelArchive()
    {
        await using var folder = temporaryFileManager.CreateFolder();

        // Top-level archive holds a large plain file (larger than the nested budget) plus a nested archive whose
        // extracted payload exceeds the nested budget, containing a deeper nested archive that must stay plain.
        var deeperBytes = BuildZip(("leaf.txt", "leaf"u8.ToArray()));
        var innerBytes = BuildZip(
            ("big-nested.bin", new byte[2048]),
            ("deeper.zip", deeperBytes));
        var outerPath = folder.Path.Combine("budget-nested.zip");
        await File.WriteAllBytesAsync(
            outerPath.ToString(),
            BuildZip(("top-level-big.bin", new byte[8192]), ("inner.zip", innerBytes)),
            TestContext.Current.CancellationToken);

        using var tx = connection.BeginTransaction();
        var libraryFile = await AddLibraryFileJob.Create(
            serviceProvider, tx, outerPath, UnassignedAcquisition.Instance, maxNestedExtractedBytes: 1024);
        var result = await tx.Commit();

        var stored = result.Remap(libraryFile);
        stored.TryGetAsLibraryArchive(out var outer).Should().BeTrue("the nested byte budget must never cap top-level archives");
        outer.Children.Select(c => c.Path.ToString()).Should().BeEquivalentTo("top-level-big.bin", "inner.zip");

        var inner = outer.Children.Single(c => c.Path.ToString() == "inner.zip").AsLibraryFile();
        inner.TryGetAsLibraryArchive(out var innerArchive).Should().BeTrue("the top-level file's bytes do not count against the nested budget");

        var deeper = innerArchive.Children.Single(c => c.Path.ToString() == "deeper.zip").AsLibraryFile();
        deeper.TryGetAsLibraryArchive(out _).Should().BeFalse("extracting inner.zip spent the nested byte budget so deeper.zip stays a plain file");
        deeper.Size.Value.Should().Be((ulong)deeperBytes.Length);
    }

    private static LibraryFile.New SeedFile(ITransaction tx, string name, byte[] bytes)
    {
        var file = new LibraryFile.New(tx, out var id)
        {
            FileName = name,
            Hash = bytes.xxHash3(),
            Size = Size.FromLong(bytes.Length),
            LibraryItem = new LibraryItem.New(tx, id) { Name = name },
        };
        tx.Add(id, LibraryFile.XxHash64, Xx64Hasher.Hash(bytes));
        return file;
    }

    private static byte[] BuildZip(params (string Name, byte[] Bytes)[] members)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in members)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    public class Startup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            DIHelpers.ConfigureServices(services);
            services
                .AddLibraryModels()
                .AddOSInterop()
                .AddFileExtractors();
        }
    }
}
