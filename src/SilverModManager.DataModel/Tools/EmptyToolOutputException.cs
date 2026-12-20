using NexusMods.Paths;
using SilverModManager.Sdk.Errors;

namespace SilverModManager.DataModel;

/// <summary>
/// A tool run left nothing to keep once the ignored files were set aside. The group's previous output stays in
/// the loadout, because replacing it with an empty group would delete it from the game folder at the next sync.
/// </summary>
public sealed class EmptyToolOutputException(string groupName, AbsolutePath folder)
    : UserFacingException($"Nothing in {folder} is left to keep for '{groupName}'; the previous output was left as it was.")
{
    /// <summary>The group that was to receive the output.</summary>
    public string GroupName { get; } = groupName;

    /// <summary>The output folder that held nothing but ignored files.</summary>
    public AbsolutePath Folder { get; } = folder;

    /// <inheritdoc />
    public override string Title => "The tool wrote nothing to keep";
}
