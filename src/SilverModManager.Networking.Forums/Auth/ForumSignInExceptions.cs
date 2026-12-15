using SilverModManager.Networking.HttpDownloader;
using SilverModManager.Sdk.Errors;

namespace SilverModManager.Networking.Forums.Auth;

/// <summary>
/// The user pressed Deny on the forum's consent page, or the forum answered the sign-in with an error.
/// </summary>
public sealed class SignInDeclinedException(string siteName) : UserFacingException($"Sign-in to {MarkdownText.Inline(siteName)} was declined")
{
    public override string Title => "Sign-in was declined";
}

/// <summary>
/// No sign-in came back before the wait ran out.
/// </summary>
public sealed class SignInTimedOutException(string siteName) : UserFacingException($"Sign-in to {MarkdownText.Inline(siteName)} timed out")
{
    public override string Title => "Sign-in timed out";
}

/// <summary>
/// The site has no OAuth client id yet, so nothing is sent to it. The feature stays dark until an admin issues one.
/// </summary>
public sealed class SignInNotSetUpException(string siteName) : UserFacingException($"Sign-in for {MarkdownText.Inline(siteName)} isn't set up yet")
{
    public override string Title => "Sign-in isn't available";
}

/// <summary>
/// The forum answered the sign-in with a refusal or with a reply that holds no access token.
/// </summary>
public sealed class SignInRejectedException(string siteName) : UserFacingException($"{MarkdownText.Inline(siteName)} refused the sign-in")
{
    public override string Title => "Sign-in was refused";
}

/// <summary>
/// There is no stored token for the site, so the request cannot be made yet.
/// </summary>
public sealed class NotSignedInException(string siteName) : UserFacingException($"You're not signed in to {MarkdownText.Inline(siteName)}")
{
    public override string Title => "Not signed in";
}

/// <summary>
/// The stored token has lapsed and cannot be renewed, or the forum refused the renewal.
/// </summary>
public sealed class SignInAgainException(string siteName) : UserFacingException($"Your {MarkdownText.Inline(siteName)} session expired. Sign in again, then download again.")
{
    public override string Title => "Sign in again";
}

/// <summary>
/// The token endpoint did not give an answer about the token: it was down, busy, rate-limiting, or sent something
/// that is not a token reply. The stored token is untouched, so asking again later may work. Implements
/// <see cref="IRetryAfter"/> so a lookup that hits it is retried instead of failing for good.
/// </summary>
public sealed class ForumUnavailableException(string siteName, Exception? inner = null)
    : UserFacingException($"{MarkdownText.Inline(siteName)} isn't answering sign-in requests right now. Try again in a moment.", inner), IRetryAfter
{
    public override string Title => "Sign-in unavailable";

    /// <summary>
    /// Zero: the retry loop's own backoff decides how long to wait.
    /// </summary>
    public TimeSpan RetryAfter => TimeSpan.Zero;
}
