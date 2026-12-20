using SilverModManager.Sdk.Errors;

namespace SilverModManager.Abstractions.Diagnostics;

/// <summary>
/// A group was not moved in the load order because a stored rule forbids it or the group is gone, and the message
/// says which. The order is as it was when this is thrown.
/// </summary>
public sealed class GroupMoveRefusedException(string message) : UserFacingException(message)
{
    /// <inheritdoc />
    public override string Title => "The group was not moved";
}
