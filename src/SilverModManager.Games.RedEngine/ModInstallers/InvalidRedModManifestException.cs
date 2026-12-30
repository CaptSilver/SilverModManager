using NexusMods.Paths;
using SilverModManager.Sdk.Errors;

namespace SilverModManager.Games.RedEngine.ModInstallers;

/// <summary>Raised when a REDmod archive contains an unreadable or empty <c>info.json</c> manifest.</summary>
public sealed class InvalidRedModManifestException(string archiveName, RelativePath manifestPath, Exception? innerException = null)
    : UserFacingException(
        $"REDmod archive {MarkdownText.Code(archiveName)} has an invalid manifest at {MarkdownText.Code(manifestPath.ToString())}.",
        innerException)
{
    public override string Title => "Invalid REDmod manifest";
}
