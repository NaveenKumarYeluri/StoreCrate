using StoreCrate.Core.Models;
using StoreCrate.Core.Services;

namespace StoreCrate.Core.Tests;

public class SecurityTests
{
    [Theory]
    [InlineData("..\\..\\evil.exe", "evil.exe")]
    [InlineData("../../evil.appx", "evil.appx")]
    [InlineData("..", "package.appx")]
    [InlineData(".", "package.appx")]
    [InlineData("CON.appx", "_CON.appx")]
    [InlineData("nul", "_nul")]
    [InlineData("pkg.appx...", "pkg.appx")]
    public void SanitizeFileName_NeutralizesTraversalAndReservedNames(string input, string expected)
    {
        Assert.Equal(expected, DownloadService.SanitizeFileName(input));
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://example.com/pkg.appx")]
    [InlineData("javascript:alert(1)")]
    public async Task DownloadAsync_RejectsNonHttpSchemes(string url)
    {
        var service = new DownloadService(new HttpClient());
        var package = new Fe3Package
        {
            UpdateId = "u1",
            Revision = "1",
            Moniker = "Contoso.App_1.0.0.0_x64__abc",
            PackageType = "App",
            Url = url,
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "storecrate-sec-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Assert.ThrowsAsync<StoreApiException>(() => service.DownloadAsync(package, tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("https://github.com/NaveenKumarYeluri/StoreCrate/releases/download/v0.2.1/StoreCrate-0.2.1-win-x64.zip", true)]
    [InlineData("https://objects.githubusercontent.com/some/path", true)]
    [InlineData("http://github.com/NaveenKumarYeluri/StoreCrate/releases/download/v0.2.1/app.zip", false)]
    [InlineData("https://evil.example.com/github.com/app.zip", false)]
    [InlineData("https://user:pass@github.com/app.zip", false)]
    [InlineData("https://github.com:8443/app.zip", false)]
    [InlineData("file:///C:/update.zip", false)]
    public void IsAllowedGitHubHttpsUrl_EnforcesHttpsAndAllowlist(string url, bool expected)
    {
        Assert.Equal(expected, GitHubUpdateChecker.IsAllowedGitHubHttpsUrl(url));
    }

    [Fact]
    public void ParseChecksumForAsset_FindsMatchingSha256()
    {
        const string hash1 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string hash2 = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        var content = $"""
            {hash1}  StoreCrate-0.2.1-win-x64.zip
            {hash2} *StoreCrate-0.2.1-win-x64-framework-dependent.zip
            """;

        Assert.Equal(hash1, GitHubUpdateChecker.ParseChecksumForAsset(content, "StoreCrate-0.2.1-win-x64.zip"));
        Assert.Equal(hash2, GitHubUpdateChecker.ParseChecksumForAsset(content, "StoreCrate-0.2.1-win-x64-framework-dependent.zip"));
        Assert.Null(GitHubUpdateChecker.ParseChecksumForAsset(content, "missing.zip"));

        var badHash = new string('z', 64) + "  StoreCrate-0.2.1-win-x64.zip";
        Assert.Null(GitHubUpdateChecker.ParseChecksumForAsset(badHash, "StoreCrate-0.2.1-win-x64.zip"));
    }

    [Fact]
    public void Fe3ResponseParser_ProhibitsDtdAndXxe()
    {
        const string xxeXml = """
            <?xml version="1.0"?>
            <!DOCTYPE foo [
              <!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini">
            ]>
            <UpdateInfo>&xxe;</UpdateInfo>
            """;

        Assert.Throws<System.Xml.XmlException>(() => Fe3ResponseParser.Parse(xxeXml));
    }

    [Theory]
    [InlineData("//store-images.s-microsoft.com/logo.png", "https://store-images.s-microsoft.com/logo.png")]
    [InlineData("https://store-images.s-microsoft.com/logo.png", "https://store-images.s-microsoft.com/logo.png")]
    [InlineData("file:///C:/Windows/System32/cmd.exe", "")]
    [InlineData("javascript:alert(1)", "")]
    [InlineData("https://user:pass@example.com/a.png", "")]
    public void StoreImageNormalizeUrl_AllowsOnlyHttpAndHttps(string input, string expected)
    {
        Assert.Equal(expected, StoreImage.NormalizeUrl(input));
    }

    [Fact]
    public void SanitizeFileName_StripsBidiAndControlChars()
    {
        var result = DownloadService.SanitizeFileName("app\u202Egpj.exe");
        Assert.DoesNotContain('\u202E', result);
    }
}
