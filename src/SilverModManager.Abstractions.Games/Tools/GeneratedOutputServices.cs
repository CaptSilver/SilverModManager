using Microsoft.Extensions.DependencyInjection;

namespace SilverModManager.Abstractions.Games.Tools;

public static class GeneratedOutputServices
{
    /// <summary>
    /// Adds a generated output. <see cref="GeneratedOutputGraph"/> reads every definition registered this way as an
    /// <c>IEnumerable&lt;GeneratedOutputDefinition&gt;</c>, in registration order.
    /// </summary>
    public static IServiceCollection AddGeneratedOutput(this IServiceCollection services, GeneratedOutputDefinition definition)
        => services.AddSingleton(definition);
}
