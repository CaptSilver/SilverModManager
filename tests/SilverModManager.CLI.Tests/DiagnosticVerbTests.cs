using System.Reactive.Linq;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.Abstractions.Diagnostics.Values;
using SilverModManager.Abstractions.Games;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.DataModel.CommandLine.Verbs;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.SingleProcess;
using Loadout = SilverModManager.Sdk.Loadouts.Loadout;

namespace SilverModManager.CLI.Tests;

/// <summary>
/// <c>silvermodmanager loadout diagnostics</c> against a loadout in the test database and a diagnostic manager that returns
/// made-up diagnostics.
/// </summary>
public class DiagnosticVerbTests(IServiceProvider provider)
{
    /// <summary>Message data whose only field is a type no formatter knows.</summary>
    private readonly struct UnformattedData : IDiagnosticMessageData
    {
        private sealed class Opaque
        {
            public override string ToString() => "opaque-value";
        }

        public void Format(IDiagnosticWriter writer, ref DiagnosticWriterState state, DiagnosticMessage message)
        {
            writer.Write(ref state, "Saw ");
            writer.Write(ref state, new Opaque());
        }
    }

    /// <summary>Message data exercising entity references, a named link, and a markdown fragment.</summary>
    private readonly record struct RichDiagnosticData(
        LoadoutItemGroupReference Group,
        LoadoutReference Loadout,
        NamedLink Link,
        MarkdownFragment Note) : IDiagnosticMessageData
    {
        public void Format(IDiagnosticWriter writer, ref DiagnosticWriterState state, DiagnosticMessage message)
        {
            writer.Write(ref state, "Group ".AsSpan());
            writer.Write(ref state, Group);
            writer.Write(ref state, " in ".AsSpan());
            writer.Write(ref state, Loadout);
            writer.Write(ref state, " see ".AsSpan());
            writer.WriteValueType(ref state, Link);
            writer.Write(ref state, " ".AsSpan());
            writer.WriteValueType(ref state, Note);
        }
    }

    private static Diagnostic Plain(DiagnosticSeverity severity, string title, string summary, string details) => new()
    {
        Id = new DiagnosticId("TEST", 7),
        Title = title,
        Severity = severity,
        Summary = DiagnosticMessage.From(summary),
        Details = DiagnosticMessage.From(details),
        DataReferences = new Dictionary<DataReferenceDescription, IDataReference>(),
    };

    private async Task<LoadoutId> SeedLoadout()
    {
        var connection = provider.GetRequiredService<IConnection>();
        using var tx = connection.BeginTransaction();
        var metadata = new GameInstallMetadata.New(tx)
        {
            Path = "/tmp/diagnostic-verb-tests-" + Guid.NewGuid(),
            Name = "Diagnostic Verb Game",
            Store = GameStore.Unknown,
            Game = GameId.From("DiagnosticVerbGame-" + Guid.NewGuid()),
        };
        var loadout = new Loadout.New(tx)
        {
            Name = "Diagnostic Verb Loadout " + Guid.NewGuid(),
            ShortName = "DV" + Guid.NewGuid().ToString("N")[..6],
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };
        var result = await tx.Commit();
        return result.Remap(loadout).LoadoutId;
    }

    private async Task<(int ExitCode, string Output, IDiagnosticManager Manager)> Run(Diagnostic[] diagnostics, params string[] extraArgs)
    {
        var loadoutId = await SeedLoadout();
        var manager = Substitute.For<IDiagnosticManager>();
        manager.GetLoadoutDiagnostics(loadoutId).Returns(Observable.Return(diagnostics));
        manager.RefreshAsync(loadoutId).Returns(Task.CompletedTask);

        var services = new ServiceCollection()
            .AddLogging()
            .AddDefaultParsers()
            .AddSingleton(provider.GetRequiredService<IConnection>())
            .AddSingleton<CommandLineConfigurator>()
            .AddCLI()
            .AddModule("loadout", "Commands for managing a specific loadout")
            .AddSingleton(manager)
            .AddSingleton<IDiagnosticWriter, PlainDiagnosticWriter>()
            .AddDiagnosticVerbs()
            .BuildServiceProvider();

        var renderer = new LoggingRenderer();
        var args = new[] { "loadout", "diagnostics", "--loadout", loadoutId.Value.ToString() }.Concat(extraArgs).ToArray();
        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, CancellationToken.None);
        return (exitCode, string.Concat(renderer.Logs.OfType<Text>().Select(t => t.Template)), manager);
    }

    [Fact]
    public async Task PrintsSeverityTitleSummaryAndDetailsOfEachDiagnostic()
    {
        var (exitCode, output, _) = await Run([Plain(DiagnosticSeverity.Warning, "Missing file", "Two files are gone", "Reinstall **mod A**.")]);

        exitCode.Should().Be(0);
        output.Should().Contain("Warning").And.Contain("Missing file").And.Contain("Two files are gone").And.Contain("Reinstall **mod A**.");
    }

    [Fact]
    public async Task NoDiagnosticsSaysSoInsteadOfPrintingNothing()
    {
        var (exitCode, output, _) = await Run([]);

        exitCode.Should().Be(0);
        output.Trim().Should().Be("No problems were found.");
    }

    [Fact]
    public async Task RefreshRunsTheEmittersAgainBeforeReading()
    {
        var (exitCode, _, manager) = await Run([], "--refresh");

        exitCode.Should().Be(0);
        await manager.Received(1).RefreshAsync(Arg.Any<LoadoutId>());
    }

    [Fact]
    public async Task WithoutRefreshTheEmittersAreNotRerun()
    {
        var (_, _, manager) = await Run([]);

        await manager.DidNotReceive().RefreshAsync(Arg.Any<LoadoutId>());
    }

    [Fact]
    public async Task JsonHasIdSeverityTitleSummaryAndDetails()
    {
        var (exitCode, output, _) = await Run([Plain(DiagnosticSeverity.Critical, "Broken", "It broke", "Fix it.")], "--json");

        exitCode.Should().Be(0);
        using var doc = JsonDocument.Parse(output);
        var row = doc.RootElement.EnumerateArray().Single();
        row.GetProperty("id").GetString().Should().Be("TEST: 7");
        row.GetProperty("severity").GetString().Should().Be("Critical");
        row.GetProperty("title").GetString().Should().Be("Broken");
        row.GetProperty("summary").GetString().Should().Be("It broke");
        row.GetProperty("details").GetString().Should().Be("Fix it.");
    }

    [Fact]
    public async Task NoDiagnosticsIsAnEmptyJsonArray()
    {
        var (_, output, _) = await Run([], "--json");

        JsonDocument.Parse(output).RootElement.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AValueWithoutAFormatterPrintsItsToStringInsteadOfThrowing()
    {
        var diagnostic = new Diagnostic<UnformattedData>
        {
            Id = new DiagnosticId("TEST", 8),
            Title = "Opaque",
            Severity = DiagnosticSeverity.Suggestion,
            Summary = DiagnosticMessage.From("unused"),
            Details = DiagnosticMessage.From("unused"),
            DataReferences = new Dictionary<DataReferenceDescription, IDataReference>(),
            MessageData = default,
        };

        var (exitCode, output, _) = await Run([diagnostic]);

        exitCode.Should().Be(0);
        output.Should().Contain("Saw opaque-value");
    }

    [Fact]
    public void PlainWriterWritesTextAndValuesAsToString()
    {
        var writer = new PlainDiagnosticWriter();
        var state = new DiagnosticWriterState(DiagnosticWriterMode.PlainText);

        writer.Write(ref state, "count: ");
        writer.WriteValueType(ref state, 42);
        writer.Write(ref state, " of ");
        writer.Write(ref state, new Uri("http://example.test/"));

        state.ToOutput().Should().Be("count: 42 of http://example.test/");
    }

    private async Task Dismiss(LoadoutId loadout, string subject, ushort number = 11, string? identity = null)
    {
        var connection = provider.GetRequiredService<IConnection>();
        using var tx = connection.BeginTransaction();
        _ = new DiagnosticDismissal.New(tx)
        {
            LoadoutId = loadout,
            Source = "SilverModManager.Games.Generic",
            Number = number,
            Subject = subject,
            Identity = identity,
            Title = "Code No Mod Provides",
        };
        await tx.Commit();
    }

    private async Task<(int ExitCode, string Output, IDiagnosticManager Manager)> RunVerb(LoadoutId loadoutId, params string[] verbArgs)
    {
        var manager = Substitute.For<IDiagnosticManager>();
        manager.RefreshAsync(loadoutId).Returns(Task.CompletedTask);

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<NexusMods.Paths.IFileSystem>(NexusMods.Paths.FileSystem.Shared)
            .AddDefaultParsers()
            .AddSingleton(provider.GetRequiredService<IConnection>())
            .AddSingleton<CommandLineConfigurator>()
            .AddCLI()
            .AddModule("loadout", "Commands for managing a specific loadout")
            .AddSingleton(manager)
            .AddSingleton<IDiagnosticWriter, PlainDiagnosticWriter>()
            .AddDiagnosticVerbs()
            .BuildServiceProvider();

        var renderer = new LoggingRenderer();
        var args = verbArgs.Concat(["--loadout", loadoutId.Value.ToString()]).ToArray();
        var exitCode = await services.GetRequiredService<CommandLineConfigurator>().RunAsync(args, renderer, CancellationToken.None);
        return (exitCode, string.Concat(renderer.Logs.OfType<Text>().Select(t => string.Format(t.Template, t.Arguments ?? []))), manager);
    }

    private IEnumerable<string> SubjectsOf(LoadoutId loadout)
        => DiagnosticDismissal.FindByLoadout(provider.GetRequiredService<IConnection>().Db, loadout).Select(d => d.Subject);

    [Fact]
    public async Task IgnoredListsTheDismissals()
    {
        var loadout = await SeedLoadout();
        await Dismiss(loadout, "Game|a.dll");
        await Dismiss(loadout, "Game|b.dll", number: 13);

        var (exitCode, output, _) = await RunVerb(loadout, "loadout", "diagnostic", "ignored");

        exitCode.Should().Be(0);
        output.Should().Contain("Game|a.dll").And.Contain("Game|b.dll").And.Contain("SilverModManager.Games.Generic: 11").And.Contain("SilverModManager.Games.Generic: 13");
        output.IndexOf("Game|a.dll", StringComparison.Ordinal).Should().BeLessThan(output.IndexOf("Game|b.dll", StringComparison.Ordinal), "oldest first");
    }

    [Fact]
    public async Task IgnoredWithNothingIgnoredSaysSo()
    {
        var loadout = await SeedLoadout();

        var (exitCode, output, _) = await RunVerb(loadout, "loadout", "diagnostic", "ignored");

        exitCode.Should().Be(0);
        output.Trim().Should().Be("Nothing is ignored.");
    }

    [Fact]
    public async Task UnignoreDeletesOne()
    {
        var loadout = await SeedLoadout();
        await Dismiss(loadout, "Game|a.dll");
        await Dismiss(loadout, "Game|b.dll");

        var (exitCode, _, manager) = await RunVerb(loadout, "loadout", "diagnostic", "unignore", "--index", "1");

        exitCode.Should().Be(0);
        SubjectsOf(loadout).Should().Equal("Game|a.dll");
        await manager.Received(1).RefreshAsync(loadout);
    }

    [Fact]
    public async Task UnignoreAnUnknownIndexIsRefused()
    {
        var loadout = await SeedLoadout();
        await Dismiss(loadout, "Game|a.dll");

        var (exitCode, output, manager) = await RunVerb(loadout, "loadout", "diagnostic", "unignore", "--index", "5");

        exitCode.Should().Be(1);
        output.Should().Contain("no ignored finding with index 5");
        SubjectsOf(loadout).Should().Equal("Game|a.dll");
        await manager.DidNotReceiveWithAnyArgs().RefreshAsync(default);
    }

    [Fact]
    public async Task HeadlessRegistrationFormatsReferencesAndLinksWithoutRecordSyntax()
    {
        var connection = provider.GetRequiredService<IConnection>();
        using var tx = connection.BeginTransaction();
        var metadata = new GameInstallMetadata.New(tx)
        {
            Path = "/tmp/diagnostic-verb-tests-" + Guid.NewGuid(),
            Name = "Diagnostic Verb Game",
            Store = GameStore.Unknown,
            Game = GameId.From("DiagnosticVerbGame-" + Guid.NewGuid()),
        };
        var loadoutNew = new Loadout.New(tx)
        {
            Name = "Headless Test Loadout",
            ShortName = "HL" + Guid.NewGuid().ToString("N")[..6],
            InstallationId = metadata,
            LoadoutKind = LoadoutKind.Default,
            Revision = 0,
            GameVersion = VanityVersion.From("Unknown"),
        };
        var groupNew = new LoadoutItemGroup.New(tx, out var groupId)
        {
            IsGroup = true,
            LoadoutItem = new LoadoutItem.New(tx, groupId)
            {
                Name = "SkyUI Mod",
                LoadoutId = loadoutNew,
            },
        };
        var result = await tx.Commit();
        var loadout = result.Remap(loadoutNew);
        var group = result.Remap(groupNew);

        var diagnostic = new Diagnostic<RichDiagnosticData>
        {
            Id = new DiagnosticId("TEST", 9),
            Title = "Rich diagnostic",
            Severity = DiagnosticSeverity.Warning,
            Summary = DiagnosticMessage.From("unused"),
            Details = DiagnosticMessage.From("unused"),
            DataReferences = new Dictionary<DataReferenceDescription, IDataReference>(),
            MessageData = new RichDiagnosticData(
                group.ToReference(loadout),
                loadout.ToReference(),
                new NamedLink("Mod Page", new Uri("https://example.com/mods/42")),
                new MarkdownFragment("check `foo_bar`")),
        };

        var manager = Substitute.For<IDiagnosticManager>();
        manager.GetLoadoutDiagnostics(loadout.LoadoutId).Returns(Observable.Return<Diagnostic[]>([diagnostic]));
        manager.RefreshAsync(loadout.LoadoutId).Returns(Task.CompletedTask);

        // Use the IDiagnosticWriter registered by AddDataModel() in the headless CLI test host.
        var services = new ServiceCollection()
            .AddLogging()
            .AddDefaultParsers()
            .AddSingleton(connection)
            .AddSingleton<CommandLineConfigurator>()
            .AddCLI()
            .AddModule("loadout", "Commands for managing a specific loadout")
            .AddSingleton(manager)
            .AddSingleton(provider.GetRequiredService<IDiagnosticWriter>())
            .AddDiagnosticVerbs()
            .BuildServiceProvider();

        var renderer = new LoggingRenderer();
        var exitCode = await services.GetRequiredService<CommandLineConfigurator>()
            .RunAsync(["loadout", "diagnostics", "--loadout", loadout.LoadoutId.Value.ToString()], renderer, CancellationToken.None);
        var output = string.Concat(renderer.Logs.OfType<Text>().Select(t => t.Template));

        exitCode.Should().Be(0);
        output.Should().Contain("SkyUI Mod");
        output.Should().Contain("Headless Test Loadout");
        output.Should().Contain("[Mod Page](https://example.com/mods/42)");
        output.Should().Contain("https://example.com/mods/42");
        output.Should().Contain("check foo_bar");
        output.Should().NotContain("LoadoutItemGroupReference {");
        output.Should().NotContain("LoadoutReference {");
        output.Should().NotContain("NamedLink {");
    }
}
