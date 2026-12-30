using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using SilverModManager.Abstractions.Games.Starters;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Games.TestFramework;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Platform.Proton.ToolRunner;
using SilverModManager.StandardGameLocators.TestHelpers;
using SilverModManager.StandardGameLocators.TestHelpers.StubbedGames;
using NSubstitute;

namespace SilverModManager.Abstractions.Games.Tests;

public class RunGameToolTests(ITestOutputHelper helper) : AIsolatedGameTest<RunGameToolTests, StubbedGame>(helper)
{
    private readonly CancellationTokenSource _cts = new();
    private bool _cancelOnOpen = true;
    private readonly List<Uri> _openedUris = [];
    private readonly List<string[]> _eventsAtOpen = [];
    private readonly IProcessRunner _processRunner = Substitute.For<IProcessRunner>();

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        // Registered after the base graph so the fake wins: nothing here may reach the real desktop.
        // Opening the URI cancels the run, which stops it before it starts polling the process table for Steam.
        var steamUris = Substitute.For<ISteamUriLauncher>();
        steamUris.When(x => x.Open(Arg.Any<Uri>())).Do(call =>
        {
            _openedUris.Add(call.Arg<Uri>());
            lock (Session.Events) _eventsAtOpen.Add(Session.Events.ToArray());
            if (_cancelOnOpen) _cts.Cancel();
        });

        return base.AddServices(services)
            .AddGame<StubbedGame>()
            // Steam locator ids are numeric build ids, and the stubbed file hasher only knows this one for Steam.
            // The store identifier is what ends up in the steam:// URL.
            .AddSingleton<IGameLocator>(s => new UniversalStubbedGameLocator<StubbedGame>(
                s,
                s.GetRequiredService<IFileSystem>(),
                s.GetRequiredService<TemporaryFileManager>(),
                stores: [GameStore.Steam])
            {
                LocatorIds = [LocatorId.From("3976631895")],
            })
            .AddSingleton(steamUris)
            .AddSingleton(_processRunner)
            .ReplaceDesktopNotifier();
    }

    private FakeGameLaunchSession Session => ServiceProvider.GetRequiredService<FakeGameLaunchSession>();
    private RecordingDesktopNotifier Notifier => (RecordingDesktopNotifier)ServiceProvider.GetRequiredService<IDesktopNotifier>();

    // Short waits so the timeout cases don't take minutes; the production values are the base class defaults.
    private sealed class FastTool(IServiceProvider provider, StubbedGame game) : RunGameTool<StubbedGame>(provider, game)
    {
        protected override TimeSpan StartTimeout => TimeSpan.FromMilliseconds(80);
        protected override TimeSpan SteamStartTimeout => TimeSpan.FromMilliseconds(80);
        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(5);
        protected override TimeSpan Settle => TimeSpan.FromMilliseconds(80);
        protected override TimeSpan SteamSettle => TimeSpan.FromMilliseconds(80);
    }

    private uint AppId => uint.Parse(GameInstallation.LocatorResult.StoreIdentifier);

    private FakeProcessTracker Tracker => ServiceProvider.GetRequiredService<FakeProcessTracker>();

    private sealed class ArgsTool(IServiceProvider provider, StubbedGame game, string[] extraArgs) : RunGameTool<StubbedGame>(provider, game)
    {
        public override async ValueTask<LaunchSpec> GetLaunchSpec(Loadout.ReadOnly loadout, CancellationToken cancellationToken)
        {
            var baseSpec = await base.GetLaunchSpec(loadout, cancellationToken);
            return baseSpec with { ExtraArgs = extraArgs };
        }
    }

    [Fact]
    public async Task BaseSpec_IsThePrimaryFileWithNoArguments()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        IRunGameTool tool = new RunGameTool<StubbedGame>(ServiceProvider, Game);

        var spec = await tool.GetLaunchSpec(loadout, CancellationToken.None);

        spec.Exe.Should().Be(GameInstallation.Locations.ToAbsolutePath(Game.GetPrimaryFile(GameInstallation)));
        spec.ExtraArgs.Should().BeEmpty();
    }

    [Fact]
    public async Task NonGenericTool_LaunchesTheGameItIsGivenThroughSteam()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        IGame game = Game;
        var tool = new RunGameTool(ServiceProvider, game);

        await tool.Execute(loadout, _cts.Token, null);

        tool.GameIds.Should().Equal(game.GameId);
        tool.Name.Should().Be($"Run {game.DisplayName}");
        var appId = GameInstallation.LocatorResult.StoreIdentifier;
        _openedUris.Should().ContainSingle().Which.Should().Be(new Uri($"steam://run/{appId}"));
    }

    [Fact]
    public async Task ExtraArgs_NeverReachTheSteamUrl()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        var tool = new ArgsTool(ServiceProvider, Game, ["-extra"]);

        await tool.Execute(loadout, _cts.Token, ["-caller"]);

        // Steam asks the user to confirm any arguments it is handed in the URL.
        var appId = GameInstallation.LocatorResult.StoreIdentifier;
        _openedUris.Should().ContainSingle()
            .Which.Should().Be(new Uri($"steam://run/{appId}"));
    }

    [Fact]
    public async Task ExtraArgs_AloneDoNotReachTheSteamUrl()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        var tool = new ArgsTool(ServiceProvider, Game, ["-extra"]);

        await tool.Execute(loadout, _cts.Token, null);

        var appId = GameInstallation.LocatorResult.StoreIdentifier;
        _openedUris.Should().ContainSingle()
            .Which.Should().Be(new Uri($"steam://run/{appId}"));
    }

    [Fact]
    public async Task ExtraArgs_AreHandedToTheLaunchSessionForTheSteamWrapper()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        var tool = new ArgsTool(ServiceProvider, Game, ["-extra"]);

        await tool.Execute(loadout, _cts.Token, null);

        var spec = ServiceProvider.GetRequiredService<FakeGameLaunchSession>().BegunWith.Should().ContainSingle().Which;
        spec.Should().NotBeNull();
        spec!.Exe.Should().Be(GameInstallation.Locations.ToAbsolutePath(Game.GetPrimaryFile(GameInstallation)));
        spec.ExtraArgs.Should().Equal("-extra");
    }

    private sealed class LauncherTool(IServiceProvider provider, StubbedGame game, string[]? extraArgs = null) : RunGameTool<StubbedGame>(provider, game)
    {
        public override async ValueTask<LaunchSpec> GetLaunchSpec(Loadout.ReadOnly loadout, CancellationToken cancellationToken)
        {
            var baseSpec = await base.GetLaunchSpec(loadout, cancellationToken);
            return baseSpec with { Exe = baseSpec.Exe.Parent.Combine("launcher.exe"), ExtraArgs = extraArgs ?? [] };
        }

        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(5);
        protected override TimeSpan Settle => TimeSpan.FromMilliseconds(80);
    }

    private FakeToolRunner ToolRunner => ServiceProvider.GetRequiredService<FakeToolRunner>();

    // OS interop probes xdg tools through the same runner at startup, so look for the launcher specifically.
    private bool LauncherStartedByProcessRunner()
        => _processRunner.ReceivedCalls().Any(c => c.GetArguments().OfType<CliWrap.Command>().Any(x => x.TargetFilePath.EndsWith("launcher.exe")));

    // The fake prefix resolver hands out a Windows prefix by default; a native build has none.
    private void MakeBuildNative()
        => ServiceProvider.GetRequiredService<FakePrefixResolver>().Resolution = _ => PrefixResolution.Native("runs natively");

    private void RunnerReturnsImmediately()
        => _processRunner.RunAsync(Arg.Any<CliWrap.Command>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult(new CliWrap.CommandResult(0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)));

    // Answers each scan of the installation from the script; the last entry repeats. Notes the session's events at
    // the first empty scan, which is the latest the session can have been finished by.
    private (Func<int> Scans, Func<string[]?> EventsAtFirstEmptyScan) ScriptInstallationScans(params string[] script)
    {
        var scans = 0;
        string[]? eventsAtEmpty = null;
        Tracker.ForInstallation = _ =>
        {
            var scan = Math.Min(Interlocked.Increment(ref scans), script.Length) - 1;
            var pids = script[scan].Length == 0 ? [] : script[scan].Split(',').Select(int.Parse).ToArray();
            if (pids.Length == 0 && eventsAtEmpty is null) lock (Session.Events) eventsAtEmpty = Session.Events.ToArray();
            return pids.Select(pid => new TrackedProcess(pid, "game.exe")).ToArray();
        };
        return (() => Volatile.Read(ref scans), () => eventsAtEmpty);
    }

    [Fact]
    public async Task Execute_WaitsForGameProcessesTheTrackerFindsAfterTheLaunch()
    {
        // Not the primary file, so the tool starts the launcher itself instead of going through the store.
        MakeBuildNative();
        RunnerReturnsImmediately();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        var (scans, eventsAtFirstEmptyScan) = ScriptInstallationScans("10", "10,11", "10", "10", "");

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        scans().Should().BeGreaterThanOrEqualTo(5);
        eventsAtFirstEmptyScan().Should().Equal("lock", "running");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task NonPrimaryExe_ALauncherThatExitsBeforeItsGameAppears_StillWaitsForTheGame()
    {
        MakeBuildNative();
        RunnerReturnsImmediately();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        // The launcher is gone and nothing shows for a few scans, then the game does.
        var (scans, _) = ScriptInstallationScans("", "", "20", "20", "20", "");

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        scans().Should().BeGreaterThanOrEqualTo(6, "the gap before the game appeared must not end the wait");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task NonPrimaryExe_WhenOnlyAStartedToolIsLeft_TheSessionIsToldWhichTool()
    {
        MakeBuildNative();
        RunnerReturnsImmediately();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        // The game is gone after the second scan; xEdit, started by the app, outlives it for two more.
        ServiceProvider.GetRequiredService<IStartedTools>().Register(30, "xEdit");
        ScriptInstallationScans("20", "20,30", "30", "30", "");

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        Session.OpenTools.Should().Contain(names => names.SequenceEqual(new[] { "xEdit" }), "the status names the tool while it is the only thing left");
        Session.OpenTools.First().Should().BeEmpty("the game's own processes are not tools");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task EverySteamLaunchOfThePrimaryExe_GoesThroughBeginSessionWithItsSpec()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, _cts.Token, []);

        Session.BegunWith.Should().ContainSingle().Which.Should().NotBeNull();
    }

    [Fact]
    public async Task NonPrimaryExe_BeginsItsSessionWithoutASpec()
    {
        MakeBuildNative();
        RunnerReturnsImmediately();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        Session.BegunWith.Should().ContainSingle().Which.Should().BeNull("the Steam launch option only ever substitutes the primary exe");
    }

    [Fact]
    public async Task SteamLaunch_HasTakenTheLockAndMarkedItRunningBeforeTheUriOpens()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, _cts.Token, []);

        _eventsAtOpen.Should().ContainSingle().Which.Should().Equal("lock", "running");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task SteamLaunch_RefusedBySession_NeverOpensTheUri()
    {
        Session.Refusal = new GameLaunchException("Game is already being launched.");
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        var act = async () => await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        await act.Should().ThrowAsync<GameLaunchException>().WithMessage("Game is already being launched.");
        _openedUris.Should().BeEmpty();
        Session.Events.Should().EndWith(["release"]);
    }

    [Fact]
    public async Task SteamLaunch_WithoutSteam_TimesOutFinishesAndNotifies()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = false;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        Session.Events.Should().Equal("lock", "running", "finish", "release");
        Notifier.Notifications.Should().ContainSingle()
            .Which.Body.Should().Contain("Steam did not start").And.Contain("within 1 second").And.NotContain("5 minutes");
    }

    [Fact]
    public async Task SteamLaunch_CancelledWhileWaitingForSteam_EndsPromptlyReleasesAndPostsNothing()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = false;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        var tool = new RunGameTool<StubbedGame>(ServiceProvider, Game);
        var waiting = new List<bool>();
        using var subscription = tool.WaitingForSteam.Subscribe(w => { lock (waiting) waiting.Add(w); });

        var run = Task.Run(() => tool.Execute(loadout, _cts.Token, []));
        await WaitUntil(() => { lock (waiting) return waiting.LastOrDefault(); });

        _cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Session.Events.Should().Equal("lock", "running", "finish", "release");
        Notifier.Notifications.Should().BeEmpty();
        lock (waiting) waiting.Last().Should().BeFalse("the launch is no longer waiting once it was cancelled");
    }

    [Fact]
    public async Task SteamLaunch_WaitingForSteam_IsOnlyTrueUntilTheGameShowsUp()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var reaperPid = 0;
        Tracker.ReaperForApp = id => id == AppId && reaperPid != 0 ? new TrackedProcess(reaperPid, "reaper") : null;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        var tool = new FastPollTool(ServiceProvider, Game);
        var waiting = new List<bool>();
        using var subscription = tool.WaitingForSteam.Subscribe(w => { lock (waiting) waiting.Add(w); });

        var run = Task.Run(() => tool.Execute(loadout, CancellationToken.None, []));
        await WaitUntil(() => { lock (waiting) return waiting.LastOrDefault(); });

        reaperPid = 4242;
        await WaitUntil(() => { lock (waiting) return !waiting.Last(); });

        reaperPid = 0;
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        lock (waiting) waiting.Should().Equal(false, true, false);
    }

    // Polls quickly but keeps the real start timeout, so a test can take its time before the game shows up.
    private sealed class FastPollTool(IServiceProvider provider, StubbedGame game) : RunGameTool<StubbedGame>(provider, game)
    {
        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(5);
        protected override TimeSpan SteamSettle => TimeSpan.FromMilliseconds(20);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition never held");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task SteamLaunch_WithSteamButNoReaper_TimesOutFinishesAndNotifies()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        Session.Events.Should().Equal("lock", "running", "finish", "release");
        Notifier.Notifications.Should().ContainSingle().Which.Body.Should().Contain("Steam did not start");
    }

    [Fact]
    public async Task SteamLaunch_Cancelled_FinishesAndPostsNothing()
    {
        Tracker.SteamRunning = false;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, _cts.Token, []);

        Session.Events.Should().Equal("lock", "running", "finish", "release");
        Notifier.Notifications.Should().BeEmpty();
    }

    [Fact]
    public async Task SteamLaunch_WaitsForTheReaperOfItsOwnApp_AndEndsWhenItExits()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var queried = new List<uint>();
        // Another game's reaper never answers for this app id.
        Tracker.ReaperForApp = id =>
        {
            lock (queried) queried.Add(id);
            return id == AppId ? new TrackedProcess(77, "reaper") : null;
        };
        var (scans, eventsAtFirstEmptyScan) = ScriptInstallationScans("77", "77", "77", "");
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        queried.Should().OnlyContain(id => id == AppId);
        scans().Should().BeGreaterThanOrEqualTo(4, "it keeps scanning until the game's processes are gone");
        eventsAtFirstEmptyScan().Should().Equal("lock", "running");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
        Notifier.Notifications.Should().BeEmpty();
    }

    [Fact]
    public async Task SteamLaunch_DoesNotTakeOneMissedScanForTheGameExiting()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        Tracker.ReaperForApp = _ => new TrackedProcess(77, "reaper");
        // Found, missed by one scan (a /proc entry that could not be read), then found again before it really exits.
        var (scans, _) = ScriptInstallationScans("77", "77", "", "77", "77", "");
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        scans().Should().BeGreaterThanOrEqualTo(6, "a single empty scan must not end the wait, or the game gets shut down while it runs");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task SteamLaunch_ARelaunchWithANewReaperPidIsOneSession()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        Tracker.ReaperForApp = _ => new TrackedProcess(1, "reaper");
        // Steam replaces the reaper with no gap the scans can see.
        var (scans, _) = ScriptInstallationScans("1", "1", "2", "2", "2", "");
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        scans().Should().BeGreaterThanOrEqualTo(6);
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    // The production timeouts on a clock the test drives, so nothing here waits in real time.
    private sealed class ClockedTool(IServiceProvider provider, StubbedGame game, TimeProvider clock) : RunGameTool<StubbedGame>(provider, game)
    {
        protected override TimeProvider Clock => clock;
        protected override TimeSpan SteamSettle => TimeSpan.FromMilliseconds(20);
        public TimeProvider ClockForTest => clock;
        public TimeSpan DefaultStartTimeout => StartTimeout;
        public TimeSpan DefaultSteamStartTimeout => SteamStartTimeout;
    }

    // A fake clock that counts the timers the code under test creates. Every wait in the tool is one Task.Delay, which
    // is one timer, so the count says how many waits have begun without the test guessing at real-time scheduling.
    private sealed class SteppedClock : FakeTimeProvider
    {
        private int _timers;
        public int TimersCreated => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    // Runs the tool while stepping the fake clock until it finishes, and returns how much fake time that took.
    private Task<TimeSpan> RunOnFakeClock(Loadout.ReadOnly loadout, SteppedClock clock, Action<TimeSpan>? atEachStep = null)
        => RunOnFakeClock(loadout, new ClockedTool(ServiceProvider, Game, clock), atEachStep);

    // One step of fake time per poll of the tool: the clock only moves once the tool has gone to sleep on it, so the
    // time measured is the number of polls times the poll interval and no thread-pool delay can add to it. The tool
    // synchronizes the loadout in real time before its first wait, and the clock stays still until that wait begins.
    private async Task<TimeSpan> RunOnFakeClock(Loadout.ReadOnly loadout, ClockedTool tool, Action<TimeSpan>? atEachStep = null)
    {
        var clock = (SteppedClock)tool.ClockForTest;
        var run = Task.Run(() => tool.Execute(loadout, CancellationToken.None, []));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        // Nothing moves the clock until the first wait has begun, so this is the start of the measured time.
        var begin = clock.GetUtcNow();
        var slept = 0;

        while (true)
        {
            while (!run.IsCompleted && clock.TimersCreated == slept)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("the launch neither waited nor ended");
                await Task.Delay(1);
            }
            if (run.IsCompleted) break;

            slept = clock.TimersCreated;
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            var step = TimeSpan.FromMilliseconds(300);
            // Told before the clock moves: the poll the advance wakes reads what the callback set.
            atEachStep?.Invoke(clock.GetUtcNow() + step - begin);
            clock.Advance(step);
        }
        await run;
        return clock.GetUtcNow() - begin;
    }

    [Fact]
    public void TheDefaults_GiveSteamTwoMinutesAndTheGameSixtySecondsOnceSteamIsRunning()
    {
        var tool = new ClockedTool(ServiceProvider, Game, TimeProvider.System);

        tool.DefaultStartTimeout.Should().Be(TimeSpan.FromSeconds(60));
        tool.DefaultSteamStartTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task SteamLaunch_WithoutSteam_GivesUpAfterTwoMinutesAndSaysSo()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = false;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        var took = await RunOnFakeClock(loadout, new SteppedClock());

        took.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(2)).And.BeLessThan(TimeSpan.FromMinutes(2.1));
        Notifier.Notifications.Should().ContainSingle().Which.Body.Should().Contain("within 2 minutes");
    }

    [Fact]
    public async Task SteamLaunch_WithSteamButNoGame_GivesUpSixtySecondsAfterSteamIsRunningAndSaysSo()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        var took = await RunOnFakeClock(loadout, new SteppedClock());

        took.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(60)).And.BeLessThan(TimeSpan.FromSeconds(62));
        Notifier.Notifications.Should().ContainSingle().Which.Body.Should().Contain("within 1 minute");
    }

    [Fact]
    public async Task SteamLaunch_AWrapperThatRegisteredExtendsTheSixtySecondsAsBefore()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var elapsed = TimeSpan.Zero;
        var reaperReturned = 0;
        Tracker.ReaperForApp = _ => elapsed > TimeSpan.FromSeconds(100) && reaperReturned++ < 1 ? new TrackedProcess(77, "reaper") : null;
        Session.WrapperActive = () => reaperReturned == 0;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await RunOnFakeClock(loadout, new SteppedClock(), at => elapsed = at);

        Notifier.Notifications.Should().BeEmpty();
        reaperReturned.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task SteamLaunch_KeepsWaitingWhileSteamRunsTheInstallStep_ThenTakesTheRealReaper()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var elapsed = TimeSpan.Zero;
        var reaperReturned = 0;
        // Steam's install step runs for 3 minutes, three times the wait for a game; only then does the game start.
        Tracker.InstallStepForApp = id => id == AppId && elapsed < TimeSpan.FromMinutes(3);
        Tracker.ReaperForApp = id => id == AppId && elapsed >= TimeSpan.FromMinutes(3) && reaperReturned++ < 4 ? new TrackedProcess(77, "reaper") : null;
        var tool = new ClockedTool(ServiceProvider, Game, new SteppedClock());
        var seen = new List<bool>();
        using var subscription = tool.RunningInstallStep.Subscribe(v => { lock (seen) seen.Add(v); });
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await RunOnFakeClock(loadout, tool, at => elapsed = at);

        Notifier.Notifications.Should().BeEmpty("the install step is Steam working, not Steam failing to start the game");
        reaperReturned.Should().BeGreaterThan(0);
        lock (seen) seen.Should().Equal(false, true, false);
    }

    [Fact]
    public async Task SteamLaunch_GivesUpSixtySecondsAfterTheInstallStepEndsWithNoGame()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var elapsed = TimeSpan.Zero;
        Tracker.InstallStepForApp = _ => elapsed < TimeSpan.FromSeconds(100);
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        var took = await RunOnFakeClock(loadout, new ClockedTool(ServiceProvider, Game, new SteppedClock()), at => elapsed = at);

        // The clock restarts at the last poll that saw the install step, which is one poll before it ended.
        took.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(160) - TimeSpan.FromMilliseconds(300)).And.BeLessThan(TimeSpan.FromSeconds(161));
        Notifier.Notifications.Should().ContainSingle().Which.Body.Should().Contain("within 1 minute");
    }

    [Fact]
    public async Task SteamLaunch_KeepsWaitingPastTheTimeoutWhileAWrapperHasRegistered()
    {
        _cancelOnOpen = false;
        Tracker.SteamRunning = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var reaperReturned = 0;
        // The reaper only shows up well after the timeout; the wrapper key is what says the launch is alive.
        Tracker.ReaperForApp = _ => clock.ElapsedMilliseconds > 250 && reaperReturned++ < 1 ? new TrackedProcess(77, "reaper") : null;
        Session.WrapperActive = () => reaperReturned == 0;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new FastTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        Notifier.Notifications.Should().BeEmpty("a wrapper that registered during the wait means the game is starting");
        reaperReturned.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task NonPrimaryExe_RunsInsideTheSessionAndFinishesAfterTheProcessesExit()
    {
        MakeBuildNative();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        string[]? eventsAtStart = null;
        _processRunner.RunAsync(Arg.Any<CliWrap.Command>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lock (Session.Events) eventsAtStart = Session.Events.ToArray();
            return Task.FromResult(new CliWrap.CommandResult(0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        });

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        eventsAtStart.Should().Equal("lock", "running");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task NonPrimaryExe_OnAWindowsBuild_GoesToTheToolRunnerWithTheCallersArgsThenExtraArgs()
    {
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        string[]? eventsAtStart = null;
        ToolRunner.OnRun = () => { lock (Session.Events) eventsAtStart = Session.Events.ToArray(); };

        await new LauncherTool(ServiceProvider, Game, ["-extra"]).Execute(loadout, CancellationToken.None, ["-caller"]);

        var launcher = GameInstallation.Locations.ToAbsolutePath(Game.GetPrimaryFile(GameInstallation)).Parent.Combine("launcher.exe");
        var call = ToolRunner.Calls.Should().ContainSingle().Subject;
        call.Exe.Should().Be(launcher);
        call.Args.Should().Equal("-caller", "-extra");
        call.Purpose.Should().Be(ToolRunPurpose.Game);
        LauncherStartedByProcessRunner().Should().BeFalse();
        eventsAtStart.Should().Equal("lock", "running");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task NonPrimaryExe_OnANativeBuild_StillGoesToTheProcessRunner()
    {
        MakeBuildNative();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        CliWrap.Command? started = null;
        _processRunner.RunAsync(Arg.Any<CliWrap.Command>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            started = call.Arg<CliWrap.Command>();
            return Task.FromResult(new CliWrap.CommandResult(0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        });

        await new LauncherTool(ServiceProvider, Game, ["-extra"]).Execute(loadout, CancellationToken.None, ["-caller"]);

        started.Should().NotBeNull();
        started!.TargetFilePath.Should().EndWith("launcher.exe");
        started.Arguments.Should().Be("-caller -extra");
        ToolRunner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task NonPrimaryExe_OnANativeBuild_WithNonZeroExitCode_DisablesValidationAndStillWaitsForGame()
    {
        MakeBuildNative();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        CliWrap.Command? started = null;
        _processRunner.RunAsync(Arg.Any<CliWrap.Command>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            started = call.Arg<CliWrap.Command>();
            if (started.Validation != CliWrap.CommandResultValidation.None)
                throw new CliWrap.Exceptions.CommandExecutionException(started, 1, "Process exited with non-zero code");
            return Task.FromResult(new CliWrap.CommandResult(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        });
        var (scans, _) = ScriptInstallationScans("10", "10", "");

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        started.Should().NotBeNull();
        started!.Validation.Should().Be(CliWrap.CommandResultValidation.None);
        scans().Should().BeGreaterThanOrEqualTo(3, "WaitUntilGone must still run when the launched command exits non-zero");
        Session.Events.Should().Equal("lock", "running", "finish", "release");
    }

    [Fact]
    public async Task DirectGameStarter_OnNativeNonZeroExit_LogsWarningAndWaitsUntilGone()
    {
        var prefixResolver = Substitute.For<IPrefixResolver>();
        prefixResolver.Resolve(Arg.Any<GameInstallation>()).Returns(PrefixResolution.Native("runs natively"));
        var processRunner = Substitute.For<IProcessRunner>();
        processRunner.RunAsync(Arg.Any<CliWrap.Command>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var command = call.Arg<CliWrap.Command>();
            if (command.Validation != CliWrap.CommandResultValidation.None)
                throw new CliWrap.Exceptions.CommandExecutionException(command, 42, "Process exited with code 42");
            return Task.FromResult(new CliWrap.CommandResult(42, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        });
        var detector = Substitute.For<IRunningGameDetector>();
        var warnings = new List<string>();
        var logger = new RecordingLogger<DirectGameStarter>(warnings);
        var starter = new DirectGameStarter(Substitute.For<IToolRunner>(), processRunner, prefixResolver, detector, logger);
        var request = Starters.StarterRequests.For(client: null);
        var launch = Substitute.For<IGameLaunch>();

        var outcome = await starter.Start(request, launch, CancellationToken.None);

        outcome.Should().Be(GameStartOutcome.Exited);
        await detector.Received(1).WaitUntilGone(request.Installation, Arg.Any<GoneWait>(), CancellationToken.None);
        warnings.Should().ContainSingle().Which.Should().Contain("42");
    }

    private sealed class RecordingLogger<T>(List<string> warnings) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
                warnings.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task NonPrimaryExe_WhenNoPrefixIsFoundForANonWindowsBuild_StillGoesToTheProcessRunner()
    {
        // A manually added game: the resolver gives up on it whatever it is, and nothing says it is Windows.
        ServiceProvider.GetRequiredService<FakePrefixResolver>().Resolution = _ => PrefixResolution.Failed("manually added games carry no Wine prefix yet");
        ToolRunner.CanRunTools = false;
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        LauncherStartedByProcessRunner().Should().BeTrue();
        ToolRunner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task NonPrimaryExe_WhenTheMachineCannotRunX86_64_ThrowsAUserFacingRefusalBeforeTheSessionStarts()
    {
        ToolRunner.CanRunTools = false;
        ToolRunner.CannotRunX86_64 = true;
        ToolRunner.Diagnostic = "this machine is not x86-64";
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        var act = async () => await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        await act.Should().ThrowAsync<X86_64HostRequiredException>().WithMessage("*this machine is not x86-64*");
        Session.Events.Should().BeEmpty("the loadout must not be applied for a program that cannot start");
    }

    [Fact]
    public async Task NonPrimaryExe_WhenTheToolRunnerCannotRunIt_ThrowsItsDiagnosticBeforeTheSessionStarts()
    {
        ToolRunner.CanRunTools = false;
        ToolRunner.Diagnostic = "No Wine prefix was found for the stubbed game.";
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());

        var act = async () => await new LauncherTool(ServiceProvider, Game).Execute(loadout, CancellationToken.None, []);

        await act.Should().ThrowAsync<GameLaunchException>().WithMessage("*No Wine prefix was found for the stubbed game.*");
        Session.Events.Should().BeEmpty("the loadout must not be applied for a program that cannot start");
        LauncherStartedByProcessRunner().Should().BeFalse();
    }

    private sealed class ShellLauncherTool(IServiceProvider provider, StubbedGame game, string[] extraArgs) : RunGameTool<StubbedGame>(provider, game)
    {
        protected override bool UseShell { get; set; } = true;

        public override async ValueTask<LaunchSpec> GetLaunchSpec(Loadout.ReadOnly loadout, CancellationToken cancellationToken)
        {
            var baseSpec = await base.GetLaunchSpec(loadout, cancellationToken);
            return baseSpec with { Exe = baseSpec.Exe.Parent.Combine("launcher.exe"), ExtraArgs = extraArgs };
        }
    }

    // The runner would start a real process, so the test takes the start info it was given and substitutes a harmless one.
    [Fact]
    public async Task NonPrimaryExe_ThroughTheShell_PassesEveryArgumentUnchanged()
    {
        MakeBuildNative();
        var loadout = await LoadoutManager.CreateLoadout(GameInstallation, Guid.NewGuid().ToString());
        string[] callerArgs = ["-caller", "with space", "say \"hi\"", "$HOME;`id`|&>x", "trailing\\", "'single'"];
        string[] extraArgs = ["-extra", ""];
        System.Diagnostics.ProcessStartInfo? seen = null;
        string? argsText = null;
        string[]? argList = null;
        _processRunner.RunAsync(Arg.Any<System.Diagnostics.Process>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var process = call.Arg<System.Diagnostics.Process>();
            seen = process.StartInfo;
            argsText = seen.Arguments;
            argList = seen.ArgumentList.ToArray();
            // Start something harmless so the exit code can be read; the start info under test is already captured.
            process.StartInfo = new System.Diagnostics.ProcessStartInfo("true") { UseShellExecute = false };
            process.Start();
            process.WaitForExit();
            return Task.CompletedTask;
        });

        await new ShellLauncherTool(ServiceProvider, Game, extraArgs).Execute(loadout, CancellationToken.None, callerArgs);

        seen.Should().NotBeNull();
        string[] expected = [..callerArgs, ..extraArgs];
        var received = argList!.Length > 0 ? argList : SplitLikeDotNet(argsText!);
        received.Should().Equal(expected);
    }

    // The way .NET splits ProcessStartInfo.Arguments into argv for a program it starts directly on Linux.
    private static string[] SplitLikeDotNet(string arguments)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var started = false;
        for (var i = 0; i < arguments.Length; i++)
        {
            var c = arguments[i];
            if (c == '\\')
            {
                var slashes = 0;
                while (i < arguments.Length && arguments[i] == '\\') { slashes++; i++; }
                if (i < arguments.Length && arguments[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1) current.Append('"'); else inQuotes = !inQuotes;
                }
                else
                {
                    current.Append('\\', slashes);
                    i--;
                }
                started = true;
            }
            else if (c == '"') { inQuotes = !inQuotes; started = true; }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (started) { result.Add(current.ToString()); current.Clear(); started = false; }
            }
            else { current.Append(c); started = true; }
        }
        if (started) result.Add(current.ToString());
        return result.ToArray();
    }
}
