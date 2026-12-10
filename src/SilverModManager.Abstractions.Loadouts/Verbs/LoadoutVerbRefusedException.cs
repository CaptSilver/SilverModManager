using SilverModManager.Sdk.Errors;

namespace SilverModManager.Abstractions.Loadouts.Verbs;

/// <summary>A verb refused its input; the message says what to change and the exit code is 1.</summary>
public sealed class LoadoutVerbRefusedException(string message, string? title = null) : UserFacingException(message)
{
    /// <inheritdoc />
    /// <remarks>A refusal that dialogs show as well as the command line passes a title that fits both.</remarks>
    public override string Title => title ?? "The command was not run";
}
