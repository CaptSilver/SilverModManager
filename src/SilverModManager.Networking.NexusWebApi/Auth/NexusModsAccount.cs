using R3;
using SilverModManager.Abstractions.Accounts;
using SilverModManager.Abstractions.NexusWebApi;

namespace SilverModManager.Networking.NexusWebApi.Auth;

/// <summary>
/// The Nexus Mods login as an account row. The login manager already works out which credential to use (OAuth or a
/// personal API key), so the row only reports whether a user is signed in and forwards the two buttons.
/// </summary>
/// <remarks>
/// Signed in means a credential is held, which the credential cache knows as soon as it has loaded. The user info
/// cache stays empty until the first check of that credential finishes, and after a failed check, so reading only it
/// would offer "Sign in" to someone who is signed in.
/// </remarks>
public sealed class NexusModsAccount(ILoginManager login, NexusCredentialCache credentials) : IModSourceAccount
{
    public string DisplayName => "Nexus Mods";

    private bool SignedIn => credentials.HasCredential.CurrentValue || login.UserInfo is not null;

    // Where the credential is kept is not said here: `nexus-whoami` reports the origin of the key.
    public AccountStatus Status => new(SignedIn ? AccountState.SignedIn : AccountState.SignedOut, "");

    // Both streams may replay their current value and fire again when nothing the row shows changed. The row reads only
    // signed in or out, so only a flip of that is announced.
    public Observable<Unit> Changed => Observable.Defer(() =>
    {
        var signedIn = SignedIn;
        // The credential cache emits on the thread pool and the user info stream on another thread, and both
        // read and write the last announced state.
        var gate = new object();
        return Observable.Merge(
                login.UserInfoObservable.Select(info => info is not null || credentials.HasCredential.CurrentValue),
                credentials.HasCredential.Select(held => held || login.UserInfo is not null))
            .Where(now =>
            {
                lock (gate)
                {
                    var flipped = now != signedIn;
                    signedIn = now;
                    return flipped;
                }
            })
            .Select(_ => Unit.Default);
    });

    public string? WhyNotAvailable => null;

    public AccountAction? Action => SignedIn
        ? new AccountAction("Sign out", _ => login.Logout())
        : new AccountAction("Sign in", ct => login.LoginAsync(ct));
}
