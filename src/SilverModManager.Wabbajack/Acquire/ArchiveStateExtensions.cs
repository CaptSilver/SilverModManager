namespace SilverModManager.Wabbajack.Acquire;

public static class ArchiveStateExtensions
{
    /// <summary>
    /// The row waits for the user to fetch the file in a browser. Watching the inbox and the Downloads folder only
    /// makes sense while at least one row is in such a state.
    /// </summary>
    public static bool WaitsForUser(this ArchiveState state) => state is ArchiveState.Browser or ArchiveState.SignIn or ArchiveState.Manual;

    /// <summary>The row sends the user to a page: browser, sign-in, manual or unsupported.</summary>
    public static bool SendsToPage(this ArchiveState state) => state.WaitsForUser() || state == ArchiveState.Unsupported;

    /// <summary>The row cannot be fetched without the user: anything sent to a page, plus a game file version mismatch.</summary>
    public static bool NeedsUser(this ArchiveState state) => state.SendsToPage() || state == ArchiveState.GameFileVersion;
}
