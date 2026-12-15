using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using R3;
using SilverModManager.CLI.Types;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Settings;

namespace SilverModManager.SingleProcess.Tests;

public class CommandLineFailureTests
{
    public sealed class UnregisteredOption;

    private sealed class RecordingRenderer : IRenderer
    {
        private readonly StringBuilder _output = new();
        public string Output => _output.ToString();

        public ValueTask RenderAsync(IRenderable renderable)
        {
            if (renderable is Text text) _output.Append(string.Format(text.Template, text.Arguments));
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync() => ValueTask.CompletedTask;
    }

    private sealed class ExceptionLog : ILoggerProvider, ILogger
    {
        public List<Exception> Exceptions { get; } = [];
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) Exceptions.Add(exception);
            Lines.Add(formatter(state, exception));
        }

        public void Dispose() { }
    }

    public static Task<int> ReturnsNothing() => null!;

    public static Task<int> TakesAnOption(UnregisteredOption option) => Task.FromResult(0);

    private sealed class ThrowingLinkHandler : IIpcProtocolHandler
    {
        public string Protocol => "nxm";
        public bool IsRegistrationWanted(ISettingsManager settings) => false;
        public Observable<Unit> RegistrationTurnedOn(ISettingsManager settings) => Observable.Empty<Unit>();
        public Task Handle(string url, CancellationToken cancel) => throw new InvalidOperationException("the download failed");
    }

    private static CommandLineConfigurator Configure(ExceptionLog log, params VerbDefinition[] verbs)
    {
        var services = new ServiceCollection().AddSingleton<IIpcProtocolHandler, ThrowingLinkHandler>().AddSingleton<NexusMods.Paths.IFileSystem>(NexusMods.Paths.FileSystem.Shared).AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(log)).BuildServiceProvider();
        return new CommandLineConfigurator(services, verbs, []);
    }

    [Fact]
    public async Task OptionWithNoRegisteredParser_FailsTheCommandAndNamesTheOptionType()
    {
        var verb = new VerbDefinition("take", "", typeof(CommandLineFailureTests).GetMethod(nameof(TakesAnOption))!,
            [new OptionDefinition(typeof(UnregisteredOption), "o", "option", "", IsInjected: false, IsOptional: false)]);
        var renderer = new RecordingRenderer();

        var exitCode = await Configure(new ExceptionLog(), verb).RunAsync(["take", "--option", "x"], renderer, CancellationToken.None);

        exitCode.Should().NotBe(0);
        renderer.Output.Should().Contain(nameof(UnregisteredOption));
    }

    [Fact]
    public async Task VerbThatReturnsNoTask_FailsTheCommandAndNamesTheMethod()
    {
        var verb = new VerbDefinition("nothing", "", typeof(CommandLineFailureTests).GetMethod(nameof(ReturnsNothing))!, []);
        var log = new ExceptionLog();

        var exitCode = await Configure(log, verb).RunAsync(["nothing"], new RecordingRenderer(), CancellationToken.None);

        exitCode.Should().NotBe(0);
        log.Exceptions.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain(nameof(ReturnsNothing));
    }

    [Fact]
    public async Task ALinkWhoseHandlerThrowsIsLoggedWithoutItsQuery()
    {
        var log = new ExceptionLog();

        var exitCode = await Configure(log).RunAsync(["nxm://skyrim/mods/1/files/2?key=secret&expires=1676541088&user_id=12345"], new RecordingRenderer(), CancellationToken.None);

        exitCode.Should().Be(0);
        log.Exceptions.Should().ContainSingle();
        log.Lines.Should().Contain(line => line.Contains("nxm://skyrim/mods/1/files/2"));
        log.Lines.Should().AllSatisfy(line => line.Should().NotContain("secret").And.NotContain("1676541088"));
    }
}
