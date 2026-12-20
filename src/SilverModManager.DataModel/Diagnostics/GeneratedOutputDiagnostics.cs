using JetBrains.Annotations;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.Abstractions.Diagnostics.Values;
using SilverModManager.Generators.Diagnostics;

namespace SilverModManager.DataModel.Diagnostics;

public partial class GeneratedOutputDiagnostics
{
    private const string Source = "SilverModManager.DataModel.GeneratedOutputs";

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate GeneratedOutputLosesFiles = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 1))
        .WithTitle("Generated output files that lose to other mods")
        .WithSeverity(DiagnosticSeverity.Critical)
        .WithSummary("{FileCount} file(s) of {Output} are not the ones in the game folder")
        .WithDetails("""
{Output} holds files a tool generated, and they are meant to replace the ones mods ship. These mods load after it, so their copies are the ones the game gets instead:

{Winners}

Files affected:

{Files}

Load the output after them to put its files back in charge. If the other mods should win, ignore this.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Output")
            .AddValue<int>("FileCount")
            .AddValue<MarkdownFragment>("Winners")
            .AddValue<MarkdownFragment>("Files")
        )
        .Finish();

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate GeneratedOutputLosesToOverrides = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 2))
        .WithTitle("Generated output files that lose to Overrides")
        .WithSeverity(DiagnosticSeverity.Critical)
        .WithSummary("{FileCount} file(s) of {Output} are replaced by files in Overrides")
        .WithDetails("""
{Output} holds files a tool generated, and they are meant to replace the ones mods ship. Files in Overrides always win, so the copies there are the ones the game gets instead:

{Files}

Delete these files from Overrides to let the output's files win.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Output")
            .AddValue<int>("FileCount")
            .AddValue<MarkdownFragment>("Files")
        )
        .Finish();
}
