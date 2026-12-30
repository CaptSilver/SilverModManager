using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.Diagnostics.Writer;

namespace SilverModManager.App.UI.DiagnosticSystem;

public static class Services
{
    public static IServiceCollection AddDiagnosticWriter(this IServiceCollection serviceCollection) =>
        DiagnosticWriterServices.AddDiagnosticWriter(serviceCollection);
}
