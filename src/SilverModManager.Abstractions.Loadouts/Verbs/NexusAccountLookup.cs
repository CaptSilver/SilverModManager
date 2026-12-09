using SilverModManager.Abstractions.NexusWebApi;

namespace SilverModManager.Abstractions.Loadouts.Verbs;

/// <summary>
/// Asks Nexus Mods what the signed-in account may do, for the installs that pick between the download API and browser
/// links by it.
/// </summary>
public static class NexusAccountLookup
{
    /// <summary>
    /// The account kind from <see cref="NexusAccount.Current"/>, which asks Nexus Mods rather than reading the login
    /// manager's cached flag; that flag can still be empty minutes after the app started.
    /// </summary>
    /// <exception cref="LoadoutVerbRefusedException">Nexus Mods did not answer. An outage is not read as a free account,
    /// which would hand a premium user a list of browser links.</exception>
    public static async Task<NexusAccountKind> Current(ILoginManager loginManager, CancellationToken cancellationToken)
    {
        try
        {
            return await NexusAccount.Current(loginManager, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new LoadoutVerbRefusedException($"Nexus Mods did not answer: {e.Message}");
        }
    }
}
