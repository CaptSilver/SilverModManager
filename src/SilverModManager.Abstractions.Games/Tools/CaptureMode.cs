namespace SilverModManager.Abstractions.Games.Tools;

/// <summary>How a tool run's files become the contents of its output group.</summary>
public enum CaptureMode
{
    /// <summary>
    /// The run adds to or updates what the group already holds; files the run did not write stay. For tools that
    /// patch incrementally, where a partial run must not discard earlier results.
    /// </summary>
    Merge,

    /// <summary>
    /// The group holds exactly what the latest run wrote; files from earlier runs that it did not write are
    /// dropped. For tools that regenerate their whole output, where a leftover file would be stale.
    /// </summary>
    Replace,
}
