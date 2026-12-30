using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SilverModManager.Abstractions.Diagnostics;
using SilverModManager.Abstractions.Diagnostics.Emitters;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.Abstractions.Diagnostics.Values;

using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Extensions;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using NexusMods.Paths;
using SilverModManager.Sdk.FileStore;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Games.RedEngine.Cyberpunk2077.Emitters;

public class PatternBasedDependencyEmitter : ILoadoutDiagnosticEmitter
{
    /// <summary>
    /// Search patterns indexed by extension for quick lookup.
    /// </summary>
    private readonly Dictionary<Extension, IGrouping<Extension, (Pattern pattern, DependantSearchPattern searchPattern)>> _byExtension;

    /// <summary>
    /// Patterns and their dependency paths in a hashset for quick lookup.
    /// </summary>
    private readonly (HashSet<GamePath> Paths, Pattern Pattern)[] _dependencies;
    
    /// <summary>
    /// A union of all dependency files.
    /// </summary>
    private readonly HashSet<GamePath> _dependencyFiles;

    private readonly IFileStore _fileStore;
    private readonly ILogger<PatternBasedDependencyEmitter> _logger;
    private readonly GameDomain _gameDomain;

    internal record MatchingDependency
    {
        public required LoadoutItemWithTargetPath.ReadOnly File { get; init; } 
        public required Pattern Pattern { get; init; }
        public required DependantSearchPattern SearchPattern { get; init; }
        public required Optional<string> MatchingSegment { get; init; }
        public required int StartingLineNumber { get; init; }
    }

    public PatternBasedDependencyEmitter(Pattern[] patterns, IServiceProvider provider)
    {
        _fileStore = provider.GetRequiredService<IFileStore>();
        _logger = provider.GetService<ILogger<PatternBasedDependencyEmitter>>() ?? NullLogger<PatternBasedDependencyEmitter>.Instance;
        _byExtension = patterns.SelectMany(pattern => pattern.DependantSearchPatterns.Select(searchPattern => (searchPattern.Extension, pattern, searchPattern)))
            .GroupBy(tuple => tuple.Extension, tuple => (tuple.pattern, tuple.searchPattern))
            .ToDictionary(group => group.Key);

        _dependencies = patterns.Select(pattern => (pattern.DependencyPaths.ToHashSet(), pattern)).ToArray();
        _dependencyFiles = _dependencies.SelectMany(dependency => dependency.Paths).ToHashSet();

        var mappingCache = provider.GetRequiredService<IGameDomainToGameIdMappingCache>();
        _gameDomain = mappingCache[Cyberpunk2077Game.NexusModsGameId.Value];
    }

    public async IAsyncEnumerable<Diagnostic> Diagnose(Loadout.ReadOnly loadout, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // TODO: use a sorted index scan here to speed this up
        
        // All loadout items that are parts of dependency mods
        var allFiles = LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath()
            .Where(item => _dependencyFiles.Contains(item.TargetPath))
            .ToHashSet();

        // Just the files that are part of enabled mods
        var enabledFiles = allFiles
            .Where(f => f.AsLoadoutItem().GetThisAndParents().All(p => p.IsEnabled()))
            .ToHashSet();
        
        // Just the paths, as a hashset for quick lookup
        var allPaths = allFiles.Select(f => (GamePath)f.TargetPath).ToHashSet();
        var enabledPaths = enabledFiles.Select(f => (GamePath)f.TargetPath).ToHashSet();
        
        // The installed dependencies are those where all paths are present
        var installedDependencies = _dependencies
            .Where(dependency => dependency.Paths.All(path => allPaths.Contains(path)))
            .ToDictionary(pattern => pattern.Pattern.DependencyName);
        
        // The enabled dependencies are those where all paths are present and the mod is enabled
        var enabledDependencies = _dependencies
            .Where(dependency => dependency.Paths.All(path => enabledPaths.Contains(path)))
            .ToDictionary(pattern => pattern.Pattern.DependencyName);
        
        
        var requiredMods = new Dictionary<string, MatchingDependency>();
        
        // Loop through all loadout items that match one of the patterns we have
        foreach (var file in LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath())
        {
            if (!_byExtension.TryGetValue(file.TargetPath.Item3.Extension, out var patterns))
                continue;

            // Ignore disabled files
            if (!file.AsLoadoutItem().GetThisAndParents().All(f => f.IsEnabled()))
                continue;
            
            // Check if the file is part of a dependency mod
            foreach (var (pattern, searchPattern) in patterns)
            {
                if (requiredMods.ContainsKey(pattern.DependencyName))
                    continue;
                
                if (((GamePath)file.TargetPath).InFolder(searchPattern.Path))
                {
                    // If there is an attached regex, we need to search the file contents
                    if (searchPattern.Regex.HasValue && file.TryGetAsLoadoutFile(out var loadoutFile))
                    {
                        var (isMatch, matchingSegment, startingLineNumber) = await SearchContents(loadoutFile, searchPattern.Regex.Value, cancellationToken);
                        if (isMatch)
                        {
                            requiredMods.Add(pattern.DependencyName, new MatchingDependency
                            {
                                File = file,
                                Pattern = pattern,
                                SearchPattern = searchPattern,
                                MatchingSegment = matchingSegment,
                                StartingLineNumber = startingLineNumber,
                            });
                        }
                    }
                    else
                    {
                        requiredMods.Add(pattern.DependencyName, new MatchingDependency
                        {
                            File = file,
                            Pattern = pattern,
                            SearchPattern = searchPattern,
                            MatchingSegment = Optional<string>.None,
                            StartingLineNumber = 0,
                        });
                    }
                }
            }
        }
        
        // Output diagnostics for all required mods that are not installed
        foreach (var (requiredMod, row) in requiredMods)
        {
            // Check if the dependency is already installed, enabled or disabled
            if (enabledDependencies.ContainsKey(requiredMod))
            {
                continue;
            }
            else if (installedDependencies.TryGetValue(requiredMod, out var group))
            {
                // Disabled Dependency Group
                var (dependencyPaths, pattern) = group;
                var parent = row.File.AsLoadoutItem().Parent;

                var disabledGroup = FindDisabledDependencyGroup(loadout, dependencyPaths, enabledPaths);
                if (disabledGroup is { } groupToEnable)
                {
                    if (row.MatchingSegment.HasValue)
                    {
                        yield return Diagnostics.CreateDisabledGroupDependencyWithStringSegment(parent.ToReference(loadout), groupToEnable.ToReference(loadout), requiredMod,
                            new MarkdownFragment(pattern.Explanation), row.File.TargetPath, row.SearchPattern.Path,
                            row.SearchPattern.Extension, row.MatchingSegment.Value, row.StartingLineNumber
                        );
                    }
                    else
                    {
                        yield return Diagnostics.CreateDisabledGroupDependency(parent.ToReference(loadout), groupToEnable.ToReference(loadout), requiredMod,
                            new MarkdownFragment(pattern.Explanation), row.File.TargetPath, row.SearchPattern.Path,
                            row.SearchPattern.Extension
                        );
                    }
                }
                else
                {
                    yield return CreateMissingDependencyDiagnostic(loadout, requiredMod, row);
                }
            }
            else
            {
                // Missing mod
                yield return CreateMissingDependencyDiagnostic(loadout, requiredMod, row);
            }
        }
    }

    private Diagnostic CreateMissingDependencyDiagnostic(Loadout.ReadOnly loadout, string requiredMod, MatchingDependency row)
    {
        var parent = row.File.AsLoadoutItem().Parent;
        var downloadLink = new NamedLink("Nexus Mods", NexusModsUrlBuilder.GetModUri(_gameDomain, row.Pattern.ModId));
        if (row.MatchingSegment.HasValue)
        {
            return Diagnostics.CreateMissingModWithKnownNexusUriWithStringSegment(
                parent.ToReference(loadout), requiredMod, downloadLink, new MarkdownFragment(row.Pattern.Explanation),
                row.File.TargetPath, row.SearchPattern.Path, row.SearchPattern.Extension, row.MatchingSegment.Value, row.StartingLineNumber);
        }

        return Diagnostics.CreateMissingModWithKnownNexusUri(
            parent.ToReference(loadout), requiredMod, downloadLink, new MarkdownFragment(row.Pattern.Explanation),
            row.File.TargetPath, row.SearchPattern.Path, row.SearchPattern.Extension);
    }

    private static LoadoutItemGroup.ReadOnly? FindDisabledDependencyGroup(
        Loadout.ReadOnly loadout,
        HashSet<GamePath> dependencyPaths,
        HashSet<GamePath> enabledPaths)
    {
        var groups = LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemGroup().ToArray();

        // First look for a single group whose direct children hold every dependency path.
        var fullMatch = groups
            .Where(candidate =>
            {
                var groupPaths = candidate.Children.OfTypeLoadoutItemWithTargetPath().Select(p => (GamePath)p.TargetPath).ToHashSet();
                return dependencyPaths.All(path => groupPaths.Contains(path));
            })
            .FirstOrDefault();
        if (fullMatch.IsValid())
            return fullMatch;

        // When a multi-file dependency is split across groups, fall back to a disabled group holding any of its files,
        // preferring one that holds a path not already enabled elsewhere.
        LoadoutItemGroup.ReadOnly? fallbackDisabled = null;
        foreach (var candidate in groups)
        {
            if (candidate.AsLoadoutItem().GetThisAndParents().All(p => p.IsEnabled()))
                continue;

            var holdsAnyDependencyPath = false;
            foreach (var child in candidate.Children.OfTypeLoadoutItemWithTargetPath())
            {
                var path = (GamePath)child.TargetPath;
                if (!dependencyPaths.Contains(path))
                    continue;

                if (!enabledPaths.Contains(path))
                    return candidate;

                holdsAnyDependencyPath = true;
            }

            if (holdsAnyDependencyPath && fallbackDisabled is null)
                fallbackDisabled = candidate;
        }

        return fallbackDisabled;
    }

    public async Task<(bool isMatch, string matchingSegment, int startingLineNumber)> SearchContents(
        LoadoutFile.ReadOnly file,
        Regex regex,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var stream = await _fileStore.GetFileStream(file.Identity, cancellationToken);
            using var reader = new StreamReader(stream, leaveOpen: true);
            var content = await reader.ReadToEndAsync(cancellationToken);
        
            var match = regex.Match(content);
            if (!match.Success)
            {
                return (false, "", 0);
            }

            // Find the first \n before and after the matching segment
            var start = content.LastIndexOf('\n', match.Index) + 1;
            var end = content.IndexOf('\n', match.Index + match.Length);
            if (end == -1) end = content.Length;

            var matchingSegment = content.Substring(start, end - start);

            // Calculate the starting line number
            var startingLineNumber = content.Substring(0, start).Count(c => c == '\n') + 1;

            return (true, matchingSegment, startingLineNumber);
        }
        catch (Exception ex) when (ex is MissingArchiveException or IOException or UnauthorizedAccessException or KeyNotFoundException or InvalidDataException)
        {
            _logger.LogWarning(ex, "Failed to read file {FileIdentity} while scanning for dependency patterns", file.Identity);
            return (false, "", 0);
        }
    }
}
