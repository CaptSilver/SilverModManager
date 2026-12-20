using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SilverModManager.Abstractions.Games.LoadOrder;
using SilverModManager.Abstractions.Games.Tools;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Conflicts;
using SilverModManager.Abstractions.Loadouts.Synchronizers.Ini;

namespace SilverModManager.Abstractions.Games;

/// <summary>
///     Adds games related serialization services.
/// </summary>
public static class Services
{
    /// <summary>
    ///     Adds known Game entity related serialization services.
    /// </summary>
    public static IServiceCollection AddGames(this IServiceCollection services)
    {
        return services
            .AddTransient<SortOrderManager>()
            .AddSortOrderItemModel()
            .AddSortOrderQueriesSql()
            .AddLoadoutItemGroupPriorityModel()
            .AddModOrderDroppedEntryModel()
            .AddSingleton<DefaultPriorityOrderSink>()
            .AddSingleton<ModOrderImporter>()
            .AddSingleton<ModPriorityOrderVariety>()
            .AddLoadoutGroupRuleModel()
            .AddLoadoutFileWinnerModel()
            .AddLoadoutMergeChoiceModel()
            .AddLoadoutIniStateModel()
            .AddGeneratedOutputGraph();
    }

    private static IServiceCollection AddGeneratedOutputGraph(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => new GeneratedOutputGraph(sp.GetServices<GeneratedOutputDefinition>()));
        return services;
    }
}
