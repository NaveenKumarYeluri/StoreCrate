using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace StoreCrate.Core.Services;

public sealed class GitHubUpdateChecker : IUpdateChecker
{
    private const long MaxResponseBytes = 4L * 1024 * 1024;
    private static readonly ProductInfoHeaderValue UserAgentHeader =
        new("StoreCrate", AppInfo.VersionString);
    private static readonly MediaTypeWithQualityHeaderValue GitHubAcceptHeader =
        new("application/vnd.github+json");
    private readonly HttpClient _httpClient;
    private readonly ILogger<GitHubUpdateChecker>? _logger;

    public GitHubUpdateChecker(HttpClient httpClient, ILogger<GitHubUpdateChecker>? logger = null)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<AppUpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var uri = new Uri(
            $"https://api.github.com/repos/{AppInfo.RepositoryOwner}/{AppInfo.RepositoryName}/releases/latest");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Add(UserAgentHeader);
            request.Headers.Accept.Add(GitHubAcceptHeader);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxResponseBytes)
                {
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            memory.Position = 0;
            using var document = await JsonDocument.ParseAsync(memory, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var root = document.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return null;
            }

            var versionText = tag.TrimStart('v', 'V');
            if (!Version.TryParse(versionText, out var version))
            {
                return null;
            }

            if (version <= AppInfo.Version)
            {
                return null;
            }

            string? downloadUrl = null;
            string? assetName = null;
            string? checksumUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                var architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
                {
                    System.Runtime.InteropServices.Architecture.X86 => "x86",
                    System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
                    _ => "x64",
                };

                string? fallback = null;
                string? fallbackName = null;
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                    if (name is null)
                    {
                        continue;
                    }

                    var candidateUrl = asset.TryGetProperty("browser_download_url", out var urlElement)
                        ? urlElement.GetString()
                        : null;

                    if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsAllowedGitHubHttpsUrl(candidateUrl))
                        {
                            checksumUrl = candidateUrl;
                        }

                        continue;
                    }

                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Skip the framework-dependent build; prefer the self-contained zip for
                    // this architecture so the self-update works without a .NET runtime.
                    if (name.Contains("framework-dependent", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!IsAllowedGitHubHttpsUrl(candidateUrl))
                    {
                        continue;
                    }

                    if (fallback is null)
                    {
                        fallback = candidateUrl;
                        fallbackName = name;
                    }

                    if (name.Contains($"win-{architecture}", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = candidateUrl;
                        assetName = name;
                        break;
                    }
                }

                if (downloadUrl is null)
                {
                    downloadUrl = fallback;
                    assetName = fallbackName;
                }
            }

            var rawHtmlUrl = root.TryGetProperty("html_url", out var htmlUrl) ? htmlUrl.GetString() : null;
            var releaseUrl = IsAllowedGitHubHttpsUrl(rawHtmlUrl) ? rawHtmlUrl : null;

            return new AppUpdateInfo(
                version,
                tag,
                releaseUrl,
                root.TryGetProperty("body", out var body) ? body.GetString() : null,
                downloadUrl,
                assetName,
                checksumUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            _logger?.LogInformation(ex, "Update check failed.");
            return null;
        }
    }

    public static bool IsAllowedGitHubHttpsUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort)
        {
            return false;
        }

        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ParseChecksumForAsset(string checksumFileContent, string assetName)
    {
        if (string.IsNullOrWhiteSpace(checksumFileContent) || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        foreach (var rawLine in checksumFileContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 66)
            {
                continue;
            }

            var separator = line.IndexOfAny([' ', '\t']);
            if (separator != 64)
            {
                continue;
            }

            var hash = line[..64];
            if (!IsValidHex(hash))
            {
                continue;
            }

            var file = line[(separator + 1)..].Trim().TrimStart('*');
            if (string.Equals(file, assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
        }

        return null;
    }

    private static bool IsValidHex(string value)
    {
        foreach (var ch in value)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}
