namespace StoreCrate.Core.Models;

/// <summary>A single image associated with a Store product.</summary>
public sealed record StoreImage(string Purpose, string Url, int Width, int Height)
{
    public bool IsLogo => Purpose.Contains("Logo", StringComparison.OrdinalIgnoreCase);

    public bool IsScreenshot => Purpose.Contains("Screenshot", StringComparison.OrdinalIgnoreCase);

    public bool IsTile => Purpose.Contains("Tile", StringComparison.OrdinalIgnoreCase);

    /// <summary>Normalises protocol-relative image URLs returned by the Store and restricts to http/https.</summary>
    public static string NormalizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            url = "https:" + url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return string.Empty;
        }

        return uri.AbsoluteUri;
    }
}
