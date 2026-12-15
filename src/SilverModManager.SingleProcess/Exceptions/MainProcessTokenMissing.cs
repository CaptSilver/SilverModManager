using SilverModManager.Sdk.Errors;

namespace SilverModManager.SingleProcess.Exceptions;

/// <summary>
/// Thrown when the running SilverModManager has left no access token to read. Every request has to present one, so
/// nothing is sent. A main that is closing deletes its token before its socket is gone, but a token deleted under a
/// healthy window gives the same sign, so the message covers both.
/// </summary>
public class MainProcessTokenMissing() : UserFacingException(
    "The running SilverModManager left no access token for this command. It may be closing. If it stays open, close it, start it again and run the command again.")
{
    /// <inheritdoc />
    public override string Title => "SilverModManager did not answer";
}
