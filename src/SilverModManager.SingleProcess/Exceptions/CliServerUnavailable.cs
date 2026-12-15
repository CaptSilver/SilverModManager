using SilverModManager.Sdk.Errors;

namespace SilverModManager.SingleProcess.Exceptions;

/// <summary>
/// Thrown when the main process cannot open the socket and write the access token its commands need, so the window
/// does not start.
/// </summary>
public class CliServerUnavailable(string message, Exception inner) : UserFacingException(message, inner)
{
    /// <inheritdoc />
    public override string Title => "SilverModManager could not start";
}
