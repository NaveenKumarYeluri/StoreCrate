using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using StoreCrate.Core.Models;

namespace StoreCrate.Core.Services;

public sealed class AppUpdateService : IAppUpdateService
{
    private const int MaxConcurrency = 4;

    private readonly IStoreCatalogClient _catalog;
    private readonly ILogger<AppUpdateService>? _logger;

    public AppUpdateService(IStoreCatalogClient catalog, ILogger<AppUpdateService>? logger = null)
    {
        _catalog = catalog;
        _logger = logger;
    }

    public async Task<IReadOnlyList<AppUpdate>> CheckForUpdatesAsync(
        IEnumerable<InstalledApp> apps,
        CancellationToken cancellationToken = default)
    {
        // Only Store-signed packages can appear in the catalog; everything else would
        // never match. The package-family lookup resolves the exact product, so there is
        // no risk of picking a similarly named app from search results.
        var candidates = new List<(InstalledApp App, Version Installed)>();
        foreach (var app in apps)
        {
            if (app.IsNonStore)
            {
                continue;
            }

            if (Version.TryParse(app.Version, out var installed))
            {
                candidates.Add((app, installed));
            }
        }

        var updates = new ConcurrentBag<AppUpdate>();

        _logger?.LogInformation("Update check: {Count} eligible app(s).", candidates.Count);

        using var gate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var tasks = new List<Task>(candidates.Count);

        foreach (var item in candidates)
        {
            tasks.Add(CheckCandidateAsync(item.App, item.Installed, gate, updates, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var found = updates
            .OrderBy(u => u.App.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _logger?.LogInformation("Update check finished: {Count} update(s) found.", found.Count);
        return found;
    }

    private async Task CheckCandidateAsync(
        InstalledApp app,
        Version installedVersion,
        SemaphoreSlim gate,
        ConcurrentBag<AppUpdate> updates,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var update = await CheckAppAsync(app, installedVersion, cancellationToken)
                .ConfigureAwait(false);
            if (update is not null)
            {
                updates.Add(update);
            }
        }
        catch (Exception ex) when (ex is StoreApiException or HttpRequestException or TaskCanceledException)
        {
            _logger?.LogInformation(ex, "Update check failed for {App}.", app.DisplayName);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AppUpdate?> CheckAppAsync(
        InstalledApp app,
        Version installedVersion,
        CancellationToken cancellationToken)
    {
        var productId = await _catalog
            .GetProductIdByPackageFamilyAsync(app.PackageFamilyName, cancellationToken)
            .ConfigureAwait(false);
        if (productId is null)
        {
            return null;
        }

        var product = await _catalog.GetProductAsync(productId, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return null;
        }

        var hostArch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture;
        var versions = new List<Version>();
        foreach (var package in product.Packages)
        {
            if (!PackageResolver.IsPlatformCompatible(package))
            {
                continue;
            }

            if (package.Architectures.Count > 0 &&
                !package.Architectures.Any(arch => PackageResolver.ArchitectureScore(arch, hostArch) >= 0))
            {
                continue;
            }

            if (Version.TryParse(package.Version, out var parsed))
            {
                versions.Add(NormalizeBundleVersion(parsed, installedVersion, package));
            }
        }

        var latest = versions.Count == 0 ? installedVersion : versions.Max() ?? installedVersion;
        if (latest <= installedVersion)
        {
            return null;
        }

        return new AppUpdate(app, product, latest);
    }

    /// <summary>
    /// Microsoft Store MSIX bundles sometimes add a +2000 / +3000 major-version offset
    /// (for example Windows Terminal ships as bundle 3001.25.3551.0 for installed app 1.25.3551.0).
    /// Normalize that offset when comparing against a non-offset installed package version.
    /// </summary>
    internal static Version NormalizeBundleVersion(Version catalogVersion, Version installedVersion, CatalogPackage package)
    {
        var isBundle =
            (package.PackageFormat?.Contains("bundle", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (package.PackageFullName?.Contains("_~_", StringComparison.Ordinal) ?? false);

        if (isBundle && catalogVersion.Major >= 2000 && installedVersion.Major < 1000)
        {
            return new Version(
                catalogVersion.Major % 1000,
                catalogVersion.Minor,
                catalogVersion.Build,
                catalogVersion.Revision);
        }

        return catalogVersion;
    }
}
