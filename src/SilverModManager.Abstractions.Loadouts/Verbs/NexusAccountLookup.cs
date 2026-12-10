using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;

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
    public static Task<NexusAccountKind> Current(ILoginManager loginManager, CancellationToken cancellationToken) =>
        Answered(async () => await NexusAccount.Current(loginManager, cancellationToken), cancellationToken);

    /// <summary>
    /// The signed-in user, asked of Nexus Mods rather than read from the login manager's cache, or null when nobody is
    /// signed in.
    /// </summary>
    /// <exception cref="LoadoutVerbRefusedException">Nexus Mods did not answer.</exception>
    public static Task<UserInfo?> User(ILoginManager loginManager, CancellationToken cancellationToken) =>
        Answered(async () => await loginManager.GetUserInfoAsync(cancellationToken), cancellationToken);

    private static async Task<T> Answered<T>(Func<Task<T>> ask, CancellationToken cancellationToken)
    {
        try
        {
            return await ask();
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new LoadoutVerbRefusedException($"Nexus Mods did not answer: {e.Message}", "Nexus Mods did not answer");
        }
    }
}
