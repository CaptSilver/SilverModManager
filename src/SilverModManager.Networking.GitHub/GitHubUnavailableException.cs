using JetBrains.Annotations;
using SilverModManager.Sdk.Errors;

namespace SilverModManager.Networking.GitHub;

/// <summary>
/// GitHub could not be reached or answered with an error while fetching release metadata.
/// </summary>
[PublicAPI]
public sealed class GitHubUnavailableException(string message, Exception? inner = null) : UserFacingException(message, inner)
{
    /// <inheritdoc />
    public override string Title => "GitHub did not answer";
}
