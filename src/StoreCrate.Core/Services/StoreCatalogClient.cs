using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using StoreCrate.Core.Models;

namespace StoreCrate.Core.Services;

public sealed class StoreCatalogClient : IStoreCatalogClient
{
    private const long MaxResponseBytes = 16L * 1024 * 1024;
    private static readonly ProductInfoHeaderValue UserAgentHeader =
        new("StoreCrate", AppInfo.VersionString);
    private static readonly MediaTypeWithQualityHeaderValue JsonAcceptHeader =
        new("application/json");
    private readonly HttpClient _httpClient;
    private readonly ISettingsService _settings;
    private readonly ILogger<StoreCatalogClient>? _logger;

    public StoreCatalogClient(
        HttpClient httpClient,
        ISettingsService settings,
        ILogger<StoreCatalogClient>? logger = null)
    {
        _httpClient = httpClient;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<StoreSearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var settings = _settings.Current;
        var uri = StoreEndpoints.Search(query, settings.Market, settings.Locale);
        var json = await GetStringAsync(uri, allowNotFound: false, cancellationToken).ConfigureAwait(false);
        return json is null ? Array.Empty<StoreSearchResult>() : StoreJsonParser.ParseSearch(json);
    }

    public async Task<StoreProduct?> GetProductAsync(
        string productId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productId))
        {
            return null;
        }

        var settings = _settings.Current;
        var uri = StoreEndpoints.Product(productId.Trim(), settings.Market, settings.Locale);
        var json = await GetStringAsync(uri, allowNotFound: true, cancellationToken).ConfigureAwait(false);
        return json is null ? null : StoreJsonParser.ParseProduct(json);
    }

    public async Task<string?> GetProductIdByPackageFamilyAsync(
        string packageFamilyName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
        {
            return null;
        }

        var settings = _settings.Current;
        var uri = StoreEndpoints.LookupByPackageFamilyName(
            packageFamilyName.Trim(),
            settings.Market,
            settings.Locale);
        var json = await GetStringAsync(uri, allowNotFound: true, cancellationToken).ConfigureAwait(false);
        return json is null ? null : StoreJsonParser.ParseLookupProductId(json);
    }

    private async Task<string?> GetStringAsync(Uri uri, bool allowNotFound, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.UserAgent.Add(UserAgentHeader);
                request.Headers.Accept.Add(JsonAcceptHeader);

                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                {
                    _logger?.LogInformation("Store {Uri} -> 404 (not listed) in {Elapsed} ms.", uri, stopwatch.ElapsedMilliseconds);
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    _logger?.LogWarning("Store request to {Uri} returned {Status} (attempt {Attempt}, {Elapsed} ms).", uri, response.StatusCode, attempt, stopwatch.ElapsedMilliseconds);
                    if (attempt == maxAttempts)
                    {
                        response.EnsureSuccessStatusCode();
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxResponseBytes)
                {
                    throw new StoreApiException($"Store catalog response from {uri} exceeded the maximum allowed size.");
                }

                _logger?.LogInformation("Store {Uri} -> {Status} in {Elapsed} ms.", uri, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var memory = new MemoryStream();
                var buffer = new byte[16384];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxResponseBytes)
                    {
                        throw new StoreApiException($"Store catalog response from {uri} exceeded the maximum allowed size.");
                    }

                    memory.Write(buffer, 0, read);
                }

                return System.Text.Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
            }
            catch (HttpRequestException ex) when (attempt < maxAttempts)
            {
                _logger?.LogWarning(ex, "Store request to {Uri} failed (attempt {Attempt}, {Elapsed} ms).", uri, attempt, stopwatch.ElapsedMilliseconds);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw new StoreApiException($"Unable to reach the Microsoft Store catalog at {uri}.");
    }
}
