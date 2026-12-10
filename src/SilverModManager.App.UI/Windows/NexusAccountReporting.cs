using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Sdk.Errors;

namespace SilverModManager.App.UI.Windows;

/// <summary>
/// For commands that run where an exception reaches only the log: a failed account check is shown as the readable
/// refusal it already is.
/// </summary>
public static class NexusAccountReporting
{
    /// <summary>The activity the sign-in commands name when they report a failed account check.</summary>
    public const string SignInActivity = "signing in to Nexus Mods";

    /// <summary>
    /// The signed-in user, asked of Nexus Mods, or null when nobody is signed in or Nexus Mods did not answer. An
    /// outage is shown through <paramref name="errors"/> rather than read as being signed out.
    /// </summary>
    /// <param name="activity">What was being done, as it completes "Something went wrong while ...".</param>
    public static async Task<UserInfo?> SignedInUserOrReport(this IErrorPresenter errors, ILoginManager loginManager, string activity, CancellationToken cancellationToken = default)
    {
        try
        {
            return await NexusAccountLookup.User(loginManager, cancellationToken);
        }
        catch (UserFacingException refusal)
        {
            await errors.Report(refusal, activity);
            return null;
        }
    }
}
