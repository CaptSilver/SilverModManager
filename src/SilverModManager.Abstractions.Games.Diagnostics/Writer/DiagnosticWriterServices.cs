using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SilverModManager.Abstractions.Diagnostics.Writer;

/// <summary>
/// Registers <see cref="DiagnosticWriter"/> and the default <see cref="IValueFormatter"/> implementations so both
/// headless and UI hosts format diagnostic entity references, named links, and markdown fragments identically.
/// </summary>
[PublicAPI]
public static class DiagnosticWriterServices
{
    /// <summary>
    /// Adds the default value formatters and <see cref="DiagnosticWriter"/> as <see cref="IDiagnosticWriter"/>.
    /// Safe to call more than once across host profiles.
    /// </summary>
    public static IServiceCollection AddDiagnosticWriter(this IServiceCollection serviceCollection)
    {
        serviceCollection.TryAddEnumerable(ServiceDescriptor.Singleton<IValueFormatter, LoadoutReferenceFormatter>());
        serviceCollection.TryAddEnumerable(ServiceDescriptor.Singleton<IValueFormatter, NamedLinkFormatter>());
        serviceCollection.TryAddEnumerable(ServiceDescriptor.Singleton<IValueFormatter, MarkdownFragmentFormatter>());
        serviceCollection.TryAddEnumerable(ServiceDescriptor.Singleton<IValueFormatter, LoadoutItemGroupFormatter>());
        serviceCollection.TryAddSingleton<IDiagnosticWriter, DiagnosticWriter>();
        return serviceCollection;
    }
}
