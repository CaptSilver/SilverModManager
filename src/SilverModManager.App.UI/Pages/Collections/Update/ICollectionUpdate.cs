namespace SilverModManager.App.UI.Pages.Collections.Update;

/// <summary>
/// A newer version of an installed collection, whatever it came from. The page's Update item and the header pill hold
/// one; the generic update flow drives it from the review to the toast. Nothing here knows Nexus or
/// Wabbajack types: each source answers with its own implementation.
/// </summary>
public interface ICollectionUpdate
{
    string Name { get; }
    string CurrentVersionText { get; }
    string NewVersionText { get; }

    /// <summary>A line the review shows under the header, such as "re-uploaded by the author". Null when there is nothing to add.</summary>
    string? Note { get; }

    /// <summary>What the update would do, without doing any of it.</summary>
    Task<CollectionUpdateReview> Review(IProgress<string>? progress, CancellationToken ct);

    /// <summary>Whether everything the update needs is already in the library.</summary>
    Task<bool> IsDownloaded(CancellationToken ct);

    /// <summary>
    /// Gets what the library lacks. The implementation owns the questions that come first (Nexus login and premium).
    /// </summary>
    Task<CollectionUpdateDownload> Download(CancellationToken ct);

    /// <summary>
    /// What <see cref="CollectionUpdateDownload.NotAllDownloaded"/> left out, read now. The result also holds whatever
    /// the source needs to keep so the user can fetch the files (see <see cref="IMissingArchives.OpenPages"/>); the
    /// caller disposes it when the user is done with the list. An empty list means the source cannot name them.
    /// </summary>
    Task<IMissingArchives> Missing(CancellationToken ct);

    /// <summary>Moves the installed collection to the new version. <paramref name="skipMissing"/> leaves out files whose archive is missing.</summary>
    Task<CollectionUpdateOutcome> Apply(bool skipMissing, CancellationToken ct);
}

public enum CollectionUpdateDownload
{
    Downloaded,

    /// <summary>The implementation could not start downloading (not logged in, no premium) and already said why.</summary>
    CantDownload,

    /// <summary>Some of what the update needs did not arrive, so applying it would install only part.</summary>
    NotAllDownloaded,
}

/// <summary>An archive the update still lacks. <paramref name="Reason"/> says why the app could not fetch it and what to do about it.</summary>
public sealed record MissingArchive(string Name, string Reason, bool CanOpenPage);

/// <summary>The archives an update still lacks and the way to open the pages the user fetches them from.</summary>
public interface IMissingArchives : IDisposable
{
    IReadOnlyList<MissingArchive> Archives { get; }

    /// <summary>Whether <see cref="OpenPages"/> still has pages to open: some archive has one that has not been opened yet.</summary>
    bool HasPagesToOpen { get; }

    /// <summary>
    /// Every archive that has a page has had it opened, and some still wait. <see cref="OpenPages"/> then opens them
    /// again, for a browser download that failed after its page was opened.
    /// </summary>
    bool HasPagesToReopen => false;

    /// <summary>
    /// Opens the next batch of download pages of the archives that have one, in the user's browser, and returns how many
    /// it opened. Press again while <see cref="HasPagesToOpen"/> is set.
    /// </summary>
    Task<int> OpenPages(CancellationToken ct);
}
