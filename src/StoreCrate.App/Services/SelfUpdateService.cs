using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using StoreCrate.Core.Logging;
using StoreCrate.Core.Services;

namespace StoreCrate.App.Services;

/// <summary>
/// Downloads a newer StoreCrate release from GitHub and prepares a small batch script
/// that swaps the application files after the running instance exits, then restarts it.
/// </summary>
public sealed class SelfUpdateService
{
    private readonly HttpClient _httpClient;

    public SelfUpdateService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>The directory the update is staged in.</summary>
    public string StagingDirectory { get; private set; } = string.Empty;

    private const long MaxDownloadBytes = 256L * 1024 * 1024;
    private const long MaxChecksumBytes = 1024L * 1024;
    private const long MaxExtractedBytes = 512L * 1024 * 1024;
    private const int MaxArchiveEntries = 2000;
    private const int MaxCopyRetries = 30;
    private const int MaxRedirects = 5;

    /// <summary>Downloads and extracts the release zip so it is ready to apply.</summary>
    public async Task DownloadAndStageAsync(AppUpdateInfo update, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            throw new InvalidOperationException("The release does not contain a downloadable package.");
        }

        if (!GitHubUpdateChecker.IsAllowedGitHubHttpsUrl(update.DownloadUrl))
        {
            throw new InvalidOperationException("Update download URL must be an HTTPS GitHub URL.");
        }

        if (string.IsNullOrWhiteSpace(update.ChecksumUrl) || string.IsNullOrWhiteSpace(update.AssetName))
        {
            throw new InvalidOperationException("The release does not include a SHA256SUMS.txt checksum for verification.");
        }

        if (!GitHubUpdateChecker.IsAllowedGitHubHttpsUrl(update.ChecksumUrl))
        {
            throw new InvalidOperationException("Update checksum URL must be an HTTPS GitHub URL.");
        }

        // Stage inside the per-user local cache directory rather than shared %TEMP%.
        var root = Path.Combine(AppPaths.CacheDirectory, "update");
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        Directory.CreateDirectory(root);
        StagingDirectory = root;

        try
        {
            var zipPath = Path.Combine(root, "update.zip");
            using (var response = await GetAllowedResponseAsync(update.DownloadUrl, cancellationToken).ConfigureAwait(false))
            {
                if (response.Content.Headers.ContentLength > MaxDownloadBytes)
                {
                    throw new InvalidOperationException("Update package exceeds the maximum allowed download size.");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var file = File.Create(zipPath);
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    downloaded += read;
                    if (downloaded > MaxDownloadBytes)
                    {
                        throw new InvalidOperationException("Update package exceeds the maximum allowed download size.");
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            // Verify SHA-256 against the release's published SHA256SUMS.txt before extracting.
            string checksums;
            using (var checksumResponse = await GetAllowedResponseAsync(update.ChecksumUrl, cancellationToken).ConfigureAwait(false))
            {
                if (checksumResponse.Content.Headers.ContentLength > MaxChecksumBytes)
                {
                    throw new InvalidOperationException("Update checksum file exceeds the maximum allowed size.");
                }

                await using var checksumStream = await checksumResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var memory = new MemoryStream();
                var buffer = new byte[4096];
                long total = 0;
                int read;
                while ((read = await checksumStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxChecksumBytes)
                    {
                        throw new InvalidOperationException("Update checksum file exceeds the maximum allowed size.");
                    }

                    memory.Write(buffer, 0, read);
                }

                checksums = System.Text.Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
            }
            var expectedHex = GitHubUpdateChecker.ParseChecksumForAsset(checksums, update.AssetName);
            if (string.IsNullOrEmpty(expectedHex))
            {
                throw new InvalidOperationException($"Checksum for '{update.AssetName}' was not found in SHA256SUMS.txt.");
            }

            byte[] actualHash;
            await using (var zipStream = File.OpenRead(zipPath))
            {
                actualHash = await SHA256.HashDataAsync(zipStream, cancellationToken).ConfigureAwait(false);
            }

            var expectedHash = Convert.FromHexString(expectedHex);
            if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            {
                throw new InvalidOperationException("Downloaded update failed SHA-256 integrity verification.");
            }

            AppLog.Info($"[SelfUpdate] Verified {update.AssetName} SHA-256: {Convert.ToHexString(actualHash)}");

            var extracted = Path.Combine(root, "new");

            // Manual extraction with Zip Slip and real-byte-count Zip bomb protection.
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                if (archive.Entries.Count > MaxArchiveEntries)
                {
                    throw new InvalidOperationException("Update archive contains too many entries.");
                }

                long totalExtracted = 0;
                var buffer = new byte[81920];
                var extractedFull = Path.GetFullPath(extracted) + Path.DirectorySeparatorChar;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    {
                        continue;
                    }

                    var normalizedName = entry.FullName.Replace('\\', '/');
                    if (Path.IsPathRooted(entry.FullName) || normalizedName.StartsWith('/'))
                    {
                        throw new InvalidOperationException($"Zip entry '{entry.FullName}' uses a rooted path.");
                    }

                    var dest = Path.GetFullPath(Path.Combine(extracted, entry.FullName));
                    if (!dest.StartsWith(extractedFull, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Zip entry '{entry.FullName}' would extract outside the target directory.");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await using var entryStream = entry.Open();
                    await using var destStream = File.Create(dest);
                    int read;
                    while ((read = await entryStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        totalExtracted += read;
                        if (totalExtracted > MaxExtractedBytes)
                        {
                            throw new InvalidOperationException("Update archive exceeds the maximum allowed extracted size.");
                        }

                        await destStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // Some archives wrap everything in a single top-level folder.
            if (!File.Exists(Path.Combine(extracted, ExeName)))
            {
                var children = Directory.EnumerateDirectories(extracted).ToList();
                if (children.Count == 1 && File.Exists(Path.Combine(children[0], ExeName)))
                {
                    extracted = children[0];
                }
            }

            if (!File.Exists(Path.Combine(extracted, ExeName)))
            {
                throw new InvalidOperationException("The downloaded update does not contain the StoreCrate executable.");
            }

            ExtractedDirectory = extracted;
        }
        catch
        {
            // Never leave an unverified, tampered, or partial update staged on disk.
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup.
            }

            ExtractedDirectory = string.Empty;
            throw;
        }
    }

    public string ExtractedDirectory { get; private set; } = string.Empty;

    /// <summary>
    /// Starts the helper script that retries copying the staged files until the running
    /// instance releases them, then relaunches StoreCrate.
    /// </summary>
    public void ApplyOnExit()
    {
        var source = ExtractedDirectory;
        var target = AppContext.BaseDirectory;
        var script = Path.Combine(StagingDirectory, "update-storecrate.bat");
        var exeName = Path.GetFileName(Environment.ProcessPath) is { Length: > 0 } name ? name : ExeName;

        // Validate paths/filename before embedding in a cmd.exe batch script.
        var safeTarget = ValidateBatchPath(target.TrimEnd('\\'));
        var safeSource = ValidateBatchPath(source.TrimEnd('\\'));
        var safeStaging = ValidateBatchPath(StagingDirectory.TrimEnd('\\'));
        var safeExe = ValidateBatchPath(exeName);
        var safeScript = ValidateBatchPath(script);

        var lines = new[]
        {
            "@echo off",
            "setlocal",
            $"set \"TARGET={safeTarget}\"",
            $"set \"SOURCE={safeSource}\"",
            $"set \"STAGING={safeStaging}\"",
            "set /a TRIES=0",
            "ping -n 3 127.0.0.1 >nul",
            ":copyloop",
            "set /a TRIES+=1",
            "xcopy /Y /E /I \"%SOURCE%\\*\" \"%TARGET%\\\" >nul 2>&1",
            "if errorlevel 1 (",
            $"  if %TRIES% GEQ {MaxCopyRetries} goto cleanup",
            "  ping -n 2 127.0.0.1 >nul",
            "  goto copyloop",
            ")",
            $"start \"\" \"%TARGET%\\{safeExe}\"",
            ":cleanup",
            "rd /S /Q \"%STAGING%\"",
        };

        File.WriteAllText(safeScript, string.Join(Environment.NewLine, lines));

        var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var startInfo = new ProcessStartInfo(File.Exists(cmdPath) ? cmdPath : "cmd.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add(safeScript);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
    }

    private async Task<HttpResponseMessage> GetAllowedResponseAsync(string initialUrl, CancellationToken cancellationToken)
    {
        var currentUrl = initialUrl;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!GitHubUpdateChecker.IsAllowedGitHubHttpsUrl(currentUrl))
            {
                throw new InvalidOperationException("Update redirect target is not an allowed HTTPS GitHub URL.");
            }

            var response = await _httpClient
                .GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri
                    ? location
                    : new Uri(new Uri(currentUrl), location);
                response.Dispose();
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"Update server returned {(int)statusCode} ({statusCode}).");
            }

            return response;
        }

        throw new InvalidOperationException("Too many redirects while downloading the update.");
    }

    /// <summary>
    /// Validates a value for safe embedding in a batch file double-quoted variable assignment.
    /// Rejects metacharacters that can break out of quotes or expand environment variables in cmd.exe.
    /// </summary>
    private static string ValidateBatchPath(string value)
    {
        if (string.IsNullOrEmpty(value) ||
            value.IndexOfAny(['\r', '\n', '"', '%', '^', '&', '|', '<', '>']) >= 0)
        {
            throw new InvalidOperationException("Update path contains illegal characters.");
        }

        return value;
    }

    private static string ExeName => "StoreCrate.exe";
}
