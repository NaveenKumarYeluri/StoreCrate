using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using StoreCrate.Core.Services;

namespace StoreCrate.App.Services;

/// <summary>Loads and caches product artwork from the Store image CDN.</summary>
public sealed class ImageCache
{
    private const int MaxConcurrentDownloads = 6;

    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _tasks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloadGate = new(MaxConcurrentDownloads, MaxConcurrentDownloads);
    private readonly string _cacheDirectory;

    public ImageCache(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _cacheDirectory = Path.Combine(AppPaths.CacheDirectory, "images");
        Directory.CreateDirectory(_cacheDirectory);
    }

    public Task<Bitmap?> GetAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult<Bitmap?>(null);
        }

        return _tasks.GetOrAdd(url, LoadAsync);
    }

    private async Task<Bitmap?> LoadAsync(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                _tasks.TryRemove(url, out _);
                return null;
            }

            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
            var path = Path.Combine(_cacheDirectory, key + ".img");

            if (!File.Exists(path))
            {
                await _downloadGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!File.Exists(path))
                    {
                        var bytes = await _httpClient.GetByteArrayAsync(uri).ConfigureAwait(false);
                        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                        await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
                        File.Move(temp, path, overwrite: true);
                    }
                }
                finally
                {
                    _downloadGate.Release();
                }
            }

            await using var stream = File.OpenRead(path);
            return new Bitmap(stream);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // Evict failed entries so a transient network error can retry later.
            _tasks.TryRemove(url, out _);
            return null;
        }
    }
}
