namespace SilverModManager.Abstractions.HttpDownloads;

/// <summary>
/// Options a caller can set on an <see cref="HttpRequestMessage"/> to change how the shared download client treats it.
/// </summary>
public static class HttpRequestFlags
{
    /// <summary>
    /// The caller handles HTTP 429 itself, so the shared client's retry must not resend the request: two retry layers
    /// would turn one rejected request into several sent straight back into the limit.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> NoRetryOnTooManyRequests = new(nameof(NoRetryOnTooManyRequests));
}
