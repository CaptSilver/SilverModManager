using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.HttpDownloads;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.DTOs;
using SilverModManager.Abstractions.NexusWebApi.DTOs.Interfaces;
using SilverModManager.Abstractions.NexusWebApi.DTOs.OAuth;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Sdk.NexusModsApi;

namespace SilverModManager.Networking.NexusWebApi;

/// <summary>
/// Provides an easy to use access point for the Nexus API; start your journey here.
/// </summary>
public class NexusApiClient : INexusApiClient
{
    private readonly ILogger<NexusApiClient> _logger;
    private readonly IHttpMessageFactory _factory;
    private readonly HttpClient _httpClient;
    private readonly IGraphQlClient _graphQlClient;
    private readonly NexusRateLimiter _rateLimiter;

    /// <summary>
    /// Constructor.
    /// </summary>
    public NexusApiClient(
        ILogger<NexusApiClient> logger,
        IHttpMessageFactory factory,
        HttpClient httpClient,
        IGraphQlClient graphQlClient,
        NexusRateLimiter rateLimiter)
    {
        _logger = logger;
        _factory = factory;
        _httpClient = httpClient;
        _graphQlClient = graphQlClient;
        _rateLimiter = rateLimiter;
    }

    /// <summary>
    /// Retrieves the current user information when logged in via APIKEY
    /// </summary>
    /// <param name="token">Can be used to cancel this task.</param>
    public async Task<Response<ValidateInfo>> Validate(CancellationToken token = default)
    {
        var msg = await _factory.Create(HttpMethod.Get, new Uri($"{ClientConfig.LegacyApiEndpoint}/users/validate.json"));
        return await SendAsync<ValidateInfo>(msg, token);
    }

    /// <inheritdoc />
    public async Task<Response<ValidateInfo>> Validate(string apiKey, CancellationToken token = default)
    {
        // Built without the injected factory, which would attach the stored credential.
        var msg = await new BaseHttpMessageFactory().Create(HttpMethod.Get, new Uri($"{ClientConfig.LegacyApiEndpoint}/users/validate.json"));
        msg.Headers.Add("apikey", apiKey);
        return await SendAsync<ValidateInfo>(msg, token);
    }

    /// <summary>
    /// Retrieves information about the current user when logged in via OAuth.
    /// </summary>
    public async Task<Response<OAuthUserInfo>> GetOAuthUserInfo(CancellationToken cancellationToken = default)
    {
        var msg = await _factory.Create(HttpMethod.Get, new Uri($"{ClientConfig.UsersUrl}/oauth/userinfo"));
        return await SendAsync<OAuthUserInfo>(msg, cancellationToken);
    }

    /// <summary>
    /// Generates download links for a given game.
    /// [Premium only endpoint, use other overload for free users].
    /// </summary>
    /// <param name="domain">
    ///     Unique, human friendly name for the game used in URLs. e.g. 'skyrim'
    ///     You can find this in <see cref="GameInfo.DomainName"/>.
    /// </param>
    /// <param name="modId">
    ///    An individual identifier for the mod. Unique per game.
    /// </param>
    /// <param name="fileId">
    ///    Unique ID for a game file hosted on a mod page; unique per game.
    /// </param>
    /// <param name="token">Token used to cancel the task.</param>
    /// <returns> List of available download links. </returns>
    /// <remarks>
    ///    Currently available for Premium users only; with some minor exceptions [nxm links].
    /// </remarks>
    public async Task<Response<DownloadLink[]>> DownloadLinksAsync(string domain, ModId modId, FileId fileId, CancellationToken token = default)
    {
        var msg = await _factory.Create(HttpMethod.Get, new Uri(
            $"{ClientConfig.LegacyApiEndpoint}/games/{domain}/mods/{modId}/files/{fileId}/download_link.json"));

        return await SendAsyncArray<DownloadLink>(msg, token);
    }

    /// <summary>
    /// Generates download links for a given game.
    /// </summary>
    /// <param name="domain">
    ///     Unique, human friendly name for the game used in URLs. e.g. 'skyrim'
    ///     You can find this in <see cref="GameInfo.DomainName"/>.
    /// </param>
    /// <param name="modId">
    ///    An individual identifier for the mod. Unique per game.
    /// </param>
    /// <param name="fileId">
    ///    Unique ID for a game file hosted on a mod page; unique per game.
    /// </param>
    /// <param name="expireTime">Time before key expires.</param>
    /// <param name="token">Token used to cancel the task.</param>
    /// <param name="key">Key required for free user to download from the site.</param>
    /// <returns> List of available download links. </returns>
    /// <remarks>
    ///    Currently available for Premium users only; with some minor exceptions [nxm links].
    /// </remarks>
    public async Task<Response<DownloadLink[]>> DownloadLinksAsync(string domain, ModId modId, FileId fileId, NXMKey key, DateTime expireTime, CancellationToken token = default)
    {
        var msg = await _factory.Create(HttpMethod.Get, new Uri($"{ClientConfig.LegacyApiEndpoint}/games/{domain}/mods/{modId}/files/{fileId}/download_link.json?key={key}&expires={new DateTimeOffset(expireTime).ToUnixTimeSeconds()}"));
        return await SendAsyncArray<DownloadLink>(msg, token);
    }

    /// <summary>
    /// Get the download links for a collection.
    /// </summary>
    public async Task<Response<CollectionDownloadLinks>> CollectionDownloadLinksAsync(CollectionSlug slug, RevisionNumber revision, bool viewAdultContent = true, CancellationToken token = default)
    {
        var result = await _graphQlClient.QueryCollectionRevisionDownloadLink(slug, revision, cancellationToken: token);
        // TODO: handle errors
        var link = result.AssertHasData();

        var msg = await _factory.Create(HttpMethod.Get, new Uri($"{ClientConfig.ApiUrl}{link}"));
        return await SendAsync<CollectionDownloadLinks>(msg, token);
    }

    /// <summary>
    /// Retrieves a list of all recently updated mods within a specified time period.
    /// </summary>
    /// <param name="domain">
    ///     Unique, human friendly name for the game used in URLs. e.g. 'skyrim'
    ///     You can find this in <see cref="GameInfo.DomainName"/>.
    /// </param>
    /// <param name="time">Time-frame within which to search for updates.</param>
    /// <param name="token">Token used to cancel the task.</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public async Task<Response<ModUpdate[]>> ModUpdatesAsync(string domain, PastTime time, CancellationToken token = default)
    {
        var timeString = time switch
        {
            PastTime.Day => "1d",
            PastTime.Week => "1w",
            PastTime.Month => "1m",
            _ => throw new ArgumentOutOfRangeException(nameof(time), time, null)
        };

        var msg = await _factory.Create(HttpMethod.Get, new Uri($"{ClientConfig.LegacyApiEndpoint}/games/{domain}/mods/updated.json?period={timeString}"));
        return await SendAsyncArray<ModUpdate>(msg, token: token);
    }

    /// <inheritdoc />
    public async Task<Response<ModFiles>> ModFilesAsync(string domain, ModId modId, CancellationToken token = default)
    {
        var msg = await _factory.Create(HttpMethod.Get, new Uri($"{ClientConfig.LegacyApiEndpoint}/games/{Uri.EscapeDataString(domain)}/mods/{modId.Value}/files.json"));
        return await SendAsync<ModFiles>(msg, token);
    }

    private async Task<Response<T>> SendAsync<T>(HttpRequestMessage message,
        CancellationToken token = default) where T : IJsonSerializable<T>
    {
        return await SendAsync(message, T.GetTypeInfo(), token);
    }

    private async Task<Response<T[]>> SendAsyncArray<T>(HttpRequestMessage message,
        CancellationToken token = default) where T : IJsonArraySerializable<T>
    {
        return await SendAsync(message, T.GetArrayTypeInfo(), token);
    }

    private async Task<Response<T>> SendAsync<T>(HttpRequestMessage message, JsonTypeInfo<T> typeInfo,
        CancellationToken token = default)
    {
        // The limiter is the only place a Nexus 429 is retried.
        message.Options.Set(HttpRequestFlags.NoRetryOnTooManyRequests, true);

        var sent = false;
        using var response = await _rateLimiter.SendAsync(message, (original, ct) =>
        {
            // HttpClient refuses to send one message twice, so the limiter's second attempt goes out as a copy.
            var outgoing = sent ? CopyOf(original) : original;
            sent = true;
            return _httpClient.SendAsync(outgoing, ct);
        }, token);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new NexusRateLimitedException(_rateLimiter.RetryDelayOf(response));
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.ReasonPhrase, null, response.StatusCode);

        T? data;
        try
        {
            data = await response.Content.ReadFromJsonAsync(typeInfo, token);
        }
        catch (JsonException e)
        {
            throw new NexusApiResponseException(message.RequestUri, e);
        }

        if (data is null) throw new InvalidDataException($"{message.RequestUri} replied with the JSON literal null");
        return new Response<T>
        {
            Data = data,
            Metadata = ParseHeaders(response),
            StatusCode = response.StatusCode,
        };
    }

    internal static HttpRequestMessage CopyOf(HttpRequestMessage original)
    {
        var copy = new HttpRequestMessage(original.Method, original.RequestUri) { Version = original.Version, VersionPolicy = original.VersionPolicy };
        foreach (var header in original.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in original.Options)
            copy.Options.TryAdd(option.Key, option.Value);
        // Shared, not cloned: the first send is over before the copy goes out, and the body must not be dropped.
        copy.Content = original.Content;
        return copy;
    }

    private ResponseMetadata ParseHeaders(HttpResponseMessage result)
    {
        var metaData = ResponseMetadata.FromHttpHeaders(result);

        _logger.LogInformation("Nexus API call finished: {Runtime} - Remaining Limit: {RemainingLimit}",
            metaData.Runtime, Math.Max(metaData.DailyRemaining, metaData.HourlyRemaining));

        return metaData;
    }
}
