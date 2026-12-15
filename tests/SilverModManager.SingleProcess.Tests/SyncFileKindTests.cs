using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Paths;
using SilverModManager.SingleProcess.Exceptions;
using NSubstitute;
using FluentAssertions;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.SingleProcess.Tests;

public sealed class SyncFileKindTests : IDisposable
{
    // Above the kernel's pid_max, so no process can ever have it.
    private const int DeadPid = 0x7FFFFFF0;

    private readonly string _directory = TestScratch.CreateSocketDirectory();

    private AbsolutePath SyncPath => FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "test.sync"));

    private SyncFile Create() => new(NullLogger<SyncFile>.Instance, SyncPath);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void TrySetMainWritesPidKindAndPortAsOneWord()
    {
        var syncFile = Create();

        syncFile.TrySetMain(MainKind.HeadlessRun, 0x1234).Should().BeTrue();

        syncFile.RawMainWord.Should().Be(((ulong)Environment.ProcessId << 32) | (1UL << 16) | 0x1234UL);
    }

    [Theory]
    [InlineData(MainKind.Gui)]
    [InlineData(MainKind.HeadlessRun)]
    [InlineData(MainKind.HeadlessCli)]
    public void KindIsReadBack(MainKind kind)
    {
        var syncFile = Create();
        syncFile.TrySetMain(kind, 4321).Should().BeTrue();

        var (process, readKind, port) = syncFile.GetSyncInfo();

        process!.Id.Should().Be(Environment.ProcessId);
        readKind.Should().Be(kind);
        port.Should().Be(4321);
    }

    [Fact]
    public void PortIsMaskedToSixteenBits()
    {
        var syncFile = Create();
        syncFile.TrySetMain(MainKind.HeadlessCli, 0xFFFF).Should().BeTrue();

        var (_, kind, port) = syncFile.GetSyncInfo();

        kind.Should().Be(MainKind.HeadlessCli);
        port.Should().Be(0xFFFF);
    }

    [Fact]
    public void PortAboveSixteenBitsIsRejected()
    {
        var syncFile = Create();

        var act = () => syncFile.TrySetMain(MainKind.Gui, 0x10000);

        act.Should().Throw<ArgumentOutOfRangeException>();
        syncFile.RawMainWord.Should().Be(0);
    }

    [Theory]
    [InlineData(MainKind.Gui)]
    [InlineData(MainKind.HeadlessRun)]
    [InlineData(MainKind.HeadlessCli)]
    public void DeadPidReadsAsNoMainWhateverTheKind(MainKind kind)
    {
        var syncFile = Create();
        PlantWord(((ulong)DeadPid << 32) | ((ulong)kind << 16) | 99UL);

        syncFile.GetSyncInfo().Process.Should().BeNull();
        syncFile.IsMainRunning.Should().BeFalse();
    }

    [Fact]
    public void DeadPidDoesNotBlockANewMain()
    {
        var syncFile = Create();
        PlantWord(((ulong)DeadPid << 32) | (1UL << 16) | 99UL);

        syncFile.TrySetMain(MainKind.Gui, 5000).Should().BeTrue();

        syncFile.GetSyncInfo().Should().Match<(System.Diagnostics.Process? Process, MainKind Kind, int Port)>(
            info => info.Process!.Id == Environment.ProcessId && info.Kind == MainKind.Gui && info.Port == 5000
        );
    }

    [Fact]
    public void LiveForeignMainBlocksTrySetMain()
    {
        var syncFile = Create();
        // pid 1 is always alive and is never this process
        var foreign = (1UL << 32) | (2UL << 16) | 7UL;
        PlantWord(foreign);

        syncFile.TrySetMain(MainKind.Gui, 5000).Should().BeFalse();

        syncFile.RawMainWord.Should().Be(foreign);
    }

    [Fact]
    public void ReleaseStaleClearsAnEntryThatNamesThatPidAndFreesTheSlot()
    {
        var syncFile = Create();
        // pid 1 is alive and never this process, like a pid some other program was given
        PlantWord((1UL << 32) | (1UL << 16) | 7UL);

        syncFile.ReleaseStale(1).Should().BeTrue();

        syncFile.RawMainWord.Should().Be(0);
        syncFile.TrySetMain(MainKind.Gui, 5000).Should().BeTrue();
    }

    [Fact]
    public void ReleaseStaleLeavesAnEntryThatNamesAnotherPid()
    {
        var syncFile = Create();
        var word = (1UL << 32) | (1UL << 16) | 7UL;
        PlantWord(word);

        syncFile.ReleaseStale(2).Should().BeFalse();

        syncFile.RawMainWord.Should().Be(word);
    }

    [Fact]
    public void ReleaseMainClearsOwnEntry()
    {
        var syncFile = Create();
        syncFile.TrySetMain(MainKind.HeadlessRun, 0).Should().BeTrue();

        syncFile.ReleaseMain().Should().BeTrue();

        syncFile.RawMainWord.Should().Be(0);
        syncFile.IsMainRunning.Should().BeFalse();
    }

    [Fact]
    public void ReleaseMainLeavesAnotherPidsEntryAlone()
    {
        var syncFile = Create();
        var foreign = (1UL << 32) | (1UL << 16) | 7UL;
        PlantWord(foreign);

        syncFile.ReleaseMain().Should().BeFalse();

        syncFile.RawMainWord.Should().Be(foreign);
    }

    [Fact]
    public void ReleaseMainOnEmptyFileIsANoOp()
    {
        Create().ReleaseMain().Should().BeFalse();
    }

    [Fact]
    public async Task ClientRefusesHeadlessMainBeforeConnecting()
    {
        var syncFile = Create();
        // A listening socket that would record any connection attempt.
        using var listener = ServerSocket.Listen(syncFile.SocketPathFor(Environment.ProcessId));
        syncFile.TrySetMain(MainKind.HeadlessRun, 0).Should().BeTrue();
        var client = new CliClient(NullLogger<CliClient>.Instance, syncFile, Substitute.For<IServiceProvider>());

        var act = () => client.ExecuteCommand(["some-verb"]);

        var thrown = (await act.Should().ThrowAsync<HeadlessMainRunning>()).Which;
        thrown.Kind.Should().Be(MainKind.HeadlessRun);
        thrown.ProcessId.Should().Be(Environment.ProcessId);
        thrown.Should().NotBeAssignableTo<NoMainProcessStarted>();
        listener.Poll(0, System.Net.Sockets.SelectMode.SelectRead).Should().BeFalse("nothing connected");
    }

    [Fact]
    public async Task ClientStillReportsNoMainWhenNothingIsRunning()
    {
        var client = new CliClient(NullLogger<CliClient>.Instance, Create(), Substitute.For<IServiceProvider>());

        var act = () => client.ExecuteCommand(["some-verb"]);

        await act.Should().ThrowAsync<NoMainProcessStarted>();
    }

    [Theory]
    [InlineData(MainKind.HeadlessRun, "A game is running through SilverModManager")]
    [InlineData(MainKind.HeadlessCli, "busy in another terminal (pid 42)")]
    public void ExceptionMessageNamesTheKind(MainKind kind, string expected)
    {
        new HeadlessMainRunning(kind, 42).Message.Should().Contain(expected).And.Contain("42");
    }

    [Fact]
    public async Task CliServerClaimsGuiAndPublishesNoPort()
    {
        var syncFile = Create();
        var services = new ServiceCollection()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton<NexusMods.Paths.IFileSystem>(NexusMods.Paths.FileSystem.Shared)
            .BuildServiceProvider();
        var configurator = new CommandLineConfigurator(services, [], []);
        using var server = new CliServer(
            NullLogger<CliServer>.Instance, configurator, Substitute.For<ISettingsManager>(), syncFile, services
        );

        await server.StartCliServerAsync();

        var (process, kind, port) = syncFile.GetSyncInfo();
        process!.Id.Should().Be(Environment.ProcessId);
        kind.Should().Be(MainKind.Gui);
        port.Should().Be(0);
        await server.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AStartThatLosesTheSlot_LeavesTheLiveMainsFilesAlone()
    {
        var syncFile = Create();
        // pid 1 is always alive and is never this process
        var foreign = (1UL << 32) | (2UL << 16);
        PlantWord(foreign);
        using var liveSocket = ServerSocket.Listen(syncFile.SocketPathFor(1));
        var liveToken = ServerToken.Create(syncFile.TokenPathFor(1));
        using var server = NewServer(syncFile);

        var act = () => server.StartCliServerAsync();

        await act.Should().ThrowAsync<SingleProcessLockException>();
        syncFile.RawMainWord.Should().Be(foreign);
        File.Exists(syncFile.SocketPathFor(1).GetFullPath()).Should().BeTrue();
        File.ReadAllText(syncFile.TokenPathFor(1).GetFullPath()).Should().Be(liveToken);
        File.Exists(syncFile.SocketPathFor(Environment.ProcessId).GetFullPath()).Should().BeFalse();
        File.Exists(syncFile.TokenPathFor(Environment.ProcessId).GetFullPath()).Should().BeFalse();
    }

    [Fact]
    public async Task LeftoversOfADeadMain_AreSweptAtStart_AndOtherFilesStay()
    {
        var syncFile = Create();
        // Real sockets: whether a directory listing shows a socket file is part of what this pins.
        using var deadSocket = ServerSocket.Listen(syncFile.SocketPathFor(DeadPid));
        ServerToken.Create(syncFile.TokenPathFor(DeadPid));
        var olderBuildToken = Path.Combine(_directory, "test.sync.launch-token");
        File.WriteAllText(olderBuildToken, "token");

        var notAPid = Path.Combine(_directory, "test.sync.x.token");
        File.WriteAllText(notAPid, "token");
        var otherSync = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(_directory, "other.sync"));
        using var otherSocket = ServerSocket.Listen(new SyncFile(NullLogger<SyncFile>.Instance, otherSync).SocketPathFor(DeadPid));
        using var server = NewServer(syncFile);

        await server.StartCliServerAsync();

        File.Exists(syncFile.SocketPathFor(DeadPid).GetFullPath()).Should().BeFalse();
        File.Exists(syncFile.TokenPathFor(DeadPid).GetFullPath()).Should().BeFalse();
        File.Exists(olderBuildToken).Should().BeFalse();
        File.Exists(notAPid).Should().BeTrue();
        File.Exists(otherSync.AppendExtension(new Extension($".{DeadPid}.sock")).GetFullPath()).Should().BeTrue();
        File.Exists(syncFile.SocketPathFor(Environment.ProcessId).GetFullPath()).Should().BeTrue();
        await server.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task APathTooLongForASocket_FailsTheStartInWords_AndLeavesNoToken()
    {
        var longDirectory = Path.Combine(_directory, new string('d', 110));
        Directory.CreateDirectory(longDirectory);
        var syncPath = FileSystem.Shared.FromUnsanitizedFullPath(Path.Combine(longDirectory, "test.sync"));
        var syncFile = new SyncFile(NullLogger<SyncFile>.Instance, syncPath);
        using var server = NewServer(syncFile);

        var act = () => server.StartCliServerAsync();

        var thrown = (await act.Should().ThrowAsync<CliServerUnavailable>()).Which;
        thrown.Message.Should().Contain(syncFile.SocketPathFor(Environment.ProcessId).GetFullPath()).And.Contain("108 bytes");
        File.Exists(syncFile.TokenPathFor(Environment.ProcessId).GetFullPath()).Should().BeFalse();
        syncFile.RawMainWord.Should().Be(0);
    }

    [Fact]
    public async Task AFolderThatCannotBeWrittenTo_FailsTheStartInWords()
    {
        var syncFile = Create();
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var server = NewServer(syncFile);

            var act = () => server.StartCliServerAsync();

            (await act.Should().ThrowAsync<CliServerUnavailable>()).Which.Message.Should().Contain("cannot create its command socket and access token");
        }
        finally
        {
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task AMainThatPublishesATcpPort_IsRefusedAsOlder_WithoutConnecting()
    {
        var syncFile = Create();
        using var listener = ServerSocket.Listen(syncFile.SocketPathFor(Environment.ProcessId));
        syncFile.TrySetMain(MainKind.Gui, 4242).Should().BeTrue();
        var services = new ServiceCollection().AddSingleton(typeof(ILogger<>), typeof(NullLogger<>)).BuildServiceProvider();
        var client = new CliClient(NullLogger<CliClient>.Instance, syncFile, services);

        var act = () => client.ExecuteCommand(["some-verb"]);

        (await act.Should().ThrowAsync<VersionMismatch>()).Which.Message.Should().Contain("older version");
        (await client.Invoking(c => c.ProbeAsync()).Should().ThrowAsync<VersionMismatch>()).Which.Message.Should().Contain("older version");
        listener.Poll(0, System.Net.Sockets.SelectMode.SelectRead).Should().BeFalse("nothing connected");
    }

    private static CliServer NewServer(SyncFile syncFile)
    {
        var services = new ServiceCollection()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton<NexusMods.Paths.IFileSystem>(NexusMods.Paths.FileSystem.Shared)
            .BuildServiceProvider();
        return new CliServer(NullLogger<CliServer>.Instance, new CommandLineConfigurator(services, [], []), Substitute.For<ISettingsManager>(), syncFile, services);
    }

    private void PlantWord(ulong word)
    {
        using var array = new MultiProcessSharedArray(SyncPath, itemCount: 8);
        array.CompareAndSwap(0, 0, word).Should().BeTrue();
    }
}
