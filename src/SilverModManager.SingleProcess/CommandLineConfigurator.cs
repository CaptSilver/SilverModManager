using NexusMods.Paths;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.Cli;
using SilverModManager.Sdk.Errors;
using SilverModManager.CLI.Types;
using SilverModManager.Sdk.ProxyConsole;
using SilverModManager.Sdk.Reflection;

namespace SilverModManager.SingleProcess;

/// <summary>
/// A configurator for the commandline parser. It looks for all verb definitions (created by AddVerb)
/// and adds them to the parser. It also adds all injected types to the binding context. The RunAsync method
/// can be used to run the parser and execute the matching verb.
/// </summary>
public class CommandLineConfigurator
{
    private readonly VerbDefinition[] _verbDefinitions;
    private readonly ModuleDefinition[] _moduleDefinitions;
    private readonly IServiceProvider _provider;
    private readonly MethodInfo _makeOptionMethod;
    private readonly MethodInfo _makeNullableOptionMethod;

    private ILogger _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="provider"></param>
    /// <param name="verbDefinitions"></param>
    public CommandLineConfigurator(IServiceProvider provider, IEnumerable<VerbDefinition> verbDefinitions, IEnumerable<ModuleDefinition> moduleDefinitions)
    {
        _provider = provider;
        _logger = provider.GetRequiredService<ILogger<CommandLineConfigurator>>();
        _makeOptionMethod = GetType().GetRequiredMethod(nameof(MakeOption), BindingFlags.Instance | BindingFlags.NonPublic);
        _makeNullableOptionMethod = GetType().GetRequiredMethod(nameof(MakeNullableOption), BindingFlags.Instance | BindingFlags.NonPublic);
        _verbDefinitions = verbDefinitions.ToArray();
        _moduleDefinitions = moduleDefinitions.ToArray();

        // Fail on a bad definition at construction rather than on the first invocation.
        MakeRootCommand(_verbDefinitions, _moduleDefinitions);
    }

    /// <summary>
    /// Builds the root command and returns it, along with the list of injected types.
    /// </summary>
    /// <param name="verbDefinitions"></param>
    /// <returns></returns>
    private (RootCommand, Type[]) MakeRootCommand(IEnumerable<VerbDefinition> verbDefinitions, IEnumerable<ModuleDefinition> moduleDefinitions)
    {
        var rootCommand = new RootCommand();
        var injectedTypes = new HashSet<Type>();

        var modules = new Dictionary<string, Command>();

        // Create the modules first so we can tie verbs to them
        foreach (var module in moduleDefinitions.OrderBy(v => v.Name.Length).ThenBy(v => v.Name.Last()))
        {
            if (modules.ContainsKey(module.Name))
                throw new InvalidOperationException($"Module {module.Name} already exists can't define it again");
            
            var nameParts = module.Name.Split(" ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var localName = nameParts[^1];
            var command = new Command(localName, module.Description);
            modules.Add(module.Name, command);

            if (nameParts.Length > 1)
            {
                var parentName = string.Join(" ", nameParts[..^1]);
                if (!modules.TryGetValue(parentName, out var parent))
                    throw new InvalidOperationException($"Parent module {module.Name} does not exist");
                
                parent.AddCommand(command);
            }
            else
            {
                rootCommand.AddCommand(command);
            }
            
        }

        foreach (var verbDefinition in verbDefinitions.OrderBy(v => v.Name.Last()))
        {
            Command parentCommand = rootCommand;
            var nameParts = verbDefinition.Name.Split(" ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (nameParts.Length > 1)
            {
                var moduleName = string.Join(" ", nameParts[..^1]);
                if (!modules.TryGetValue(moduleName, out var moduleCommand))
                    throw new InvalidOperationException($"Module {moduleName} does not exist");
                parentCommand = moduleCommand;
            }

            var command = new Command(nameParts[^1], verbDefinition.Description);
            var getters = new List<Func<InvocationContext, object?>>();

            foreach (var optionDefinition in verbDefinition.Options)
            {
                if (optionDefinition.IsInjected)
                {
                    // Injected options are pulled from the service provider via the binding context
                    injectedTypes.Add(optionDefinition.Type);
                    getters.Add(ctx => ctx.BindingContext.GetRequiredService(optionDefinition.Type));
                }
                else
                {
                    var underlyingType = Nullable.GetUnderlyingType(optionDefinition.Type);
                    var option = (underlyingType is null ? _makeOptionMethod : _makeNullableOptionMethod)
                        .MakeGenericMethod(underlyingType ?? optionDefinition.Type)
                        .Invoke(this, [optionDefinition]) as Option
                        ?? throw new InvalidOperationException($"MakeOption<{optionDefinition.Type}> returned no option for --{optionDefinition.LongName}");

                    option.IsRequired = !optionDefinition.IsOptional;
                    
                    command.AddOption(option);
                    getters.Add(ctx => ctx.ParseResult.GetValueForOption(option));
                }
            }
            command.Handler = new CommandHandler(_provider, getters, verbDefinition.Info);

            parentCommand.AddCommand(command);
        }
        rootCommand.AddCommand(MakeRunHelpCommand());
        rootCommand.AddCommand(MakeStatusHelpCommand());
        return (rootCommand, injectedTypes.ToArray());
    }

    /// <summary>
    /// Exit code of a failed launch, the same one the launch session uses.
    /// </summary>
    private const int LaunchFailureExitCode = 125;

    private const string RunSynopsis = "run <loadout> [--game <appid|name>] [--secrets-file <path>] [--dry-run] -- <command> [args...]";

    /// <summary>
    /// <c>run</c> never reaches the verb parser: the process start-up takes it before any verb is parsed. This
    /// command only puts it in <c>--help</c>. Running it here means the start-up routing was bypassed, which
    /// is reported rather than ignored.
    /// </summary>
    private static Command MakeRunHelpCommand()
    {
        var command = new Command("run", $"Run a command against a loadout, as from a Steam launch option: {RunSynopsis}")
        {
            new Argument<string>("loadout", "The name of the loadout to run"),
            new Option<string>("--game", "The Steam app id or name of the game, when the loadout name is not unique"),
            new Option<string>("--secrets-file", "Read credentials from this NAME=value file instead of the secret store (SILVERMM_SECRETS_FILE does the same for every process)"),
            new Option<bool>("--dry-run", "Print the command that would be started and exit, without locking, applying or starting anything"),
            new Argument<string[]>("command", "The command to run, after '--'") { Arity = ArgumentArity.ZeroOrMore },
        };
        command.TreatUnmatchedTokensAsErrors = false;
        command.SetHandler(context =>
        {
            context.Console.Error.Write($"The run command is not handled by this process. usage: silvermodmanager {RunSynopsis}");
            context.ExitCode = LaunchFailureExitCode;
        });
        return command;
    }

    /// <summary>
    /// <c>status</c> is answered by the process start-up before any host exists, so like <c>run</c> this only
    /// puts it in <c>--help</c>.
    /// </summary>
    private static Command MakeStatusHelpCommand()
    {
        var command = new Command("status", "Show the games launched through SilverModManager and any launch that died without cleaning up: status [--json]")
        {
            new Option<bool>("--json", "Print the report as JSON"),
        };
        command.SetHandler(context =>
        {
            context.Console.Error.Write("The status command is not handled by this process. usage: silvermodmanager status [--json]");
            context.ExitCode = 1;
        });
        return command;
    }

    private static string[] OptionAliases(OptionDefinition optionDefinition)
    {
        // An option may have no short form; `--secrets-file` must not be reachable as anything the pre-host scan misses.
        return string.IsNullOrEmpty(optionDefinition.ShortName)
            ? ["--" + optionDefinition.LongName]
            : ["-" + optionDefinition.ShortName, "--" + optionDefinition.LongName];
    }

    private Option MakeOption<T>(OptionDefinition optionDefinition) where T : notnull
    {
        ParseArgument<T?> parser = result =>
        {
            return TryParseValue<T>(optionDefinition, result, out var value) ? value : default;
        };

        return new Option<T?>(OptionAliases(optionDefinition), parser, false, optionDefinition.HelpText);
    }

    /// <summary>
    /// An option declared as <c>int?</c> and the like: parsed with the parser of the underlying type, and null when
    /// the option is left out.
    /// </summary>
    private Option MakeNullableOption<T>(OptionDefinition optionDefinition) where T : struct
    {
        ParseArgument<T?> parser = result =>
        {
            return TryParseValue<T>(optionDefinition, result, out var value) ? value : null;
        };

        return new Option<T?>(OptionAliases(optionDefinition), parser, false, optionDefinition.HelpText);
    }

    private bool TryParseValue<T>(OptionDefinition optionDefinition, ArgumentResult result, [NotNullWhen(true)] out T? value) where T : notnull
    {
        value = default;

        // A flag given without a value, such as --write, is true. Only an explicit --write false is parsed.
        if (typeof(T) == typeof(bool) && result.Tokens.Count == 0)
        {
            value = (T)(object)true;
            return true;
        }

        // A verb option whose type has no registered parser can never be filled; failing the command says so
        // instead of running the verb with nothing.
        var service = _provider.GetService<IOptionParser<T>>();
        if (service is null)
        {
            result.ErrorMessage = $"No parser is registered for the type {typeof(T).Name} of --{optionDefinition.LongName}";
            return false;
        }

        try
        {
            if (service.TryParse(result.Tokens.Single().Value, out value, out var error)) return true;
            result.ErrorMessage = error;
        }
        catch (Exception ex)
        {
            // A parser should report a bad value through its error, but one that throws instead must still fail
            // only this command. Escaping here would leave the client without an exit code and the server with
            // an unobserved task exception.
            _logger.LogFailure(ex, "The parser for --{Option} threw", optionDefinition.LongName);
            result.ErrorMessage = CliErrors.Describe(ex, _provider.GetRequiredService<IFileSystem>());
        }
        return false;
    }

    private async Task<bool> RunLink(string[] args, CancellationToken cancellationToken)
    {
        // NOTE(erri120): The CLI framework we're using was designed for verbs and options only.
        // This method circumvents the entire framework to deal with this invocation:
        // SilverModManager nxm://something
        // This invocation can't be parsed with the CLI framework, so we hand-role the parsing.
        // See https://github.com/Nexus-Mods/NexusMods.App/issues/1677 for details.

        if (args.Length != 1) return false;
        if (!Uri.TryCreate(args[0], UriKind.Absolute, out var uri)) return false;

        var handlers = _provider.GetServices<IIpcProtocolHandler>().ToArray();
        var handler = handlers.FirstOrDefault(handler => handler.Protocol.Equals(uri.Scheme, StringComparison.OrdinalIgnoreCase));

        if (handler is null) return false;

        try
        {
            _logger.LogInformation("Using handler {Handler} for `{Scheme}`", handler.GetType(), uri.Scheme);
            await handler.Handle(uri.ToString(), cancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while running handler {Handler} for `{Uri}`", handler.GetType(), Redact(uri));
        }

        return true;
    }

    /// <summary>
    /// A link as it may appear in a log: scheme, host and path. The query and fragment are dropped because that is where
    /// download keys and OAuth codes travel, and the path alone says what the link was for.
    /// </summary>
    internal static string Redact(Uri link) => link.GetLeftPart(UriPartial.Path);

    private const string Redacted = "\u2026";

    /// <summary>
    /// The command line as it may appear in a log: the verb name and the option names, with every value and
    /// positional argument replaced by an ellipsis. A key or password typed on the command line must not reach a
    /// log file, and a log file is what people attach to bug reports.
    /// </summary>
    /// <remarks>
    /// A value that itself starts with '-' is indistinguishable from an option here and is kept; the verbs that take
    /// secrets read them from stdin for that reason.
    /// </remarks>
    public static string Redact(string[] args)
    {
        var parts = new List<string>(args.Length);
        var afterSeparator = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            // A link handed to the executable by the desktop (`exe nxm://...?key=...`) is the first argument.
            if (i == 0 && Uri.TryCreate(arg, UriKind.Absolute, out var link) && arg.Contains("://")) parts.Add(Redact(link));
            else if (i == 0 && !arg.StartsWith('-')) parts.Add(arg);
            else if (afterSeparator) parts.Add(Redacted);
            else if (arg == "--")
            {
                afterSeparator = true;
                parts.Add(arg);
            }
            else if (arg.StartsWith('-'))
            {
                var equals = arg.IndexOf('=');
                parts.Add(equals < 0 ? arg : $"{arg[..equals]}={Redacted}");
            }
            else parts.Add(Redacted);
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// Runs the commandline parser and executes the verb using the given renderer and arguments.
    /// </summary>
    /// <param name="args"></param>
    /// <param name="renderer"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    public async Task<int> RunAsync(string[] args, IRenderer renderer, CancellationToken token)
    {
        if (await RunLink(args, token)) return 0;
        if (_logger.IsEnabled(LogLevel.Debug)) _logger.LogDebug("Received command `{Command}`", Redact(args));

        // The builder adds the help option to the root command it is given, so every invocation gets its own
        // tree. Sharing one would let concurrent invocations modify it while another renders help.
        var (rootCommand, injectedTypes) = MakeRootCommand(_verbDefinitions, _moduleDefinitions);

        var parser = new CommandLineBuilder(rootCommand)
            .UseHelp()
            .UseParseErrorReporting()
            .AddMiddleware((ctx, next) =>
            {
                foreach (var type in injectedTypes)
                {
                    if (type == typeof(IRenderer))
                        ctx.BindingContext.AddService(type, _ => renderer);
                    else if (type == typeof(CancellationToken))
                        ctx.BindingContext.AddService(type, _ => token);
                    else
                        ctx.BindingContext.AddService(type, _ => _provider.GetRequiredService(type));
                }
                return next(ctx);
            })
            .Build();

        return await parser.InvokeAsync(args, new ConsoleToRendererAdapter(renderer));
    }
}
