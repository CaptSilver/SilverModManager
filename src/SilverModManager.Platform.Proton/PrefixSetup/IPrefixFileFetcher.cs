using NexusMods.Paths;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.IO;

namespace SilverModManager.Platform.Proton.PrefixSetup;

/// <summary>
/// Downloads a file for a prefix component. It does not check the contents: the caller verifies the hash.
/// </summary>
public interface IPrefixFileFetcher
{
    /// <summary>
    /// Saves what <paramref name="url"/> returns at <paramref name="destination"/>, replacing any file there.
    /// </summary>
    /// <exception cref="IOException">The download failed.</exception>
    Task Fetch(string url, AbsolutePath destination, CancellationToken cancellationToken);
}

/// <inheritdoc/>
internal sealed class HttpPrefixFileFetcher(HttpClient client, TimeProvider? time = null) : IPrefixFileFetcher
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    internal TimeSpan IdleTimeout { get; init; } = IdleReads.DefaultTimeout;

    public async Task Fetch(string url, AbsolutePath destination, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var host = response.RequestMessage?.RequestUri?.Host is { Length: > 0 } requestHost
                ? requestHost
                : Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0
                    ? uri.Host
                    : url;

            destination.Parent.CreateDirectory();
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = destination.Create();
            var buffer = new byte[81920];
            int read;
            while ((read = await IdleReads.ReadAsync(source, buffer, host, IdleTimeout, _time, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        catch (HttpRequestException e)
        {
            throw new IOException($"Downloading {url} failed: {e.Message}", e);
        }
        catch (DownloadStalledException e)
        {
            throw new IOException($"Downloading {url} failed: {e.Message}", e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's own timeout; only the caller's token means the user cancelled.
            throw new IOException($"Downloading {url} failed: {e.Message}", e);
        }
    }
}
