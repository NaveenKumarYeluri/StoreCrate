using StoreCrate.Core.Models;
using StoreCrate.Core.Services;

namespace StoreCrate.Core.Tests;

public class AppUpdateServiceTests
{
    [Fact]
    public async Task CheckForUpdatesAsync_DetectsNewerCatalogVersion()
    {
        var catalog = new FakeCatalog
        {
            Lookups = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["AppA_1_pub"] = "PRODUCT1",
            },
            Products = new Dictionary<string, StoreProduct>
            {
                ["PRODUCT1"] = MakeProduct("PRODUCT1", "AppA_1_pub", "2.0.0.0", "1.5.0.0"),
            },
        };
        var service = new AppUpdateService(catalog);

        var updates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("App A", "AppA_1_pub", "1.0.0.0", storeSigned: true),
        });

        var update = Assert.Single(updates);
        Assert.Equal(new Version(2, 0, 0, 0), update.LatestVersion);
        Assert.Equal("App A", update.App.DisplayName);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_SkipsNonStoreAndUnparseableApps()
    {
        var catalog = new FakeCatalog { Lookups = new(), Products = new() };
        var service = new AppUpdateService(catalog);

        var updates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("Sideloaded", "Sideload_1_pub", "1.0.0.0", storeSigned: false),
            MakeInstalled("NoVersion", "NoVersion_1_pub", null, storeSigned: true),
        });

        Assert.Empty(updates);
        // The catalog must not have been queried for these apps at all.
        Assert.Empty(catalog.LookupCalls);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_IgnoresAppsWithNoCatalogEntry()
    {
        var catalog = new FakeCatalog
        {
            Lookups = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Delisted_1_pub"] = null,
            },
            Products = new(),
        };
        var service = new AppUpdateService(catalog);

        var updates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("Delisted", "Delisted_1_pub", "1.0.0.0", storeSigned: true),
        });

        Assert.Empty(updates);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_IgnoresSameOrOlderCatalogVersions()
    {
        var catalog = new FakeCatalog
        {
            Lookups = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["AppA_1_pub"] = "PRODUCT1",
            },
            Products = new Dictionary<string, StoreProduct>
            {
                ["PRODUCT1"] = MakeProduct("PRODUCT1", "AppA_1_pub", "1.0.0.0"),
            },
        };
        var service = new AppUpdateService(catalog);

        var updates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("App A", "AppA_1_pub", "1.0.0.0", storeSigned: true),
        });

        Assert.Empty(updates);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_IgnoresNonDesktopHigherVersions()
    {
        // Regression test for Bluetooth Audio Receiver (9N9WCLWDQS5J):
        // Xbox package 1.1.5.70 must not trigger an update over installed desktop 1.1.5.0.
        const string family = "55746MarkSmirnov.BluetoothAudioReveicer_xwrbx6997tsfc";
        var catalog = new FakeCatalog
        {
            Lookups = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [family] = "9N9WCLWDQS5J",
            },
            Products = new Dictionary<string, StoreProduct>
            {
                ["9N9WCLWDQS5J"] = new StoreProduct
                {
                    ProductId = "9N9WCLWDQS5J",
                    Title = "Bluetooth Audio Receiver",
                    PackageFamilyName = family,
                    Packages =
                    [
                        new CatalogPackage
                        {
                            PackageFamilyName = family,
                            PackageFullName = "55746MarkSmirnov.BluetoothAudioReveicer_1.1.5.70_neutral_~_xwrbx6997tsfc",
                            Version = "1.1.5.70",
                            Platforms = ["Windows.Xbox"],
                        },
                        new CatalogPackage
                        {
                            PackageFamilyName = family,
                            PackageFullName = "55746MarkSmirnov.BluetoothAudioReveicer_1.1.5.0_neutral_~_xwrbx6997tsfc",
                            Version = "1.1.5.0",
                            Platforms = ["Windows.Universal"],
                        },
                    ],
                },
            },
        };
        var service = new AppUpdateService(catalog);

        var updates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("Bluetooth Audio Receiver", family, "1.1.5.0", storeSigned: true),
        });

        Assert.Empty(updates);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_NormalizesMsixBundleVersionOffset()
    {
        // Regression test for Windows Terminal (9N0DX20HK701):
        // Store bundle 3001.25.3551.0 corresponds to installed package 1.25.3551.0.
        const string family = "Microsoft.WindowsTerminal_8wekyb3d8bbwe";
        var catalog = new FakeCatalog
        {
            Lookups = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [family] = "9N0DX20HK701",
            },
            Products = new Dictionary<string, StoreProduct>
            {
                ["9N0DX20HK701"] = new StoreProduct
                {
                    ProductId = "9N0DX20HK701",
                    Title = "Windows Terminal",
                    PackageFamilyName = family,
                    Packages =
                    [
                        new CatalogPackage
                        {
                            PackageFamilyName = family,
                            PackageFullName = "Microsoft.WindowsTerminal_3001.25.3551.0_neutral_~_8wekyb3d8bbwe",
                            PackageFormat = "MsixBundle",
                            Version = "3001.25.3551.0",
                            Platforms = ["Windows.Desktop"],
                        },
                    ],
                },
            },
        };
        var service = new AppUpdateService(catalog);

        var sameUpdates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("Windows Terminal", family, "1.25.3551.0", storeSigned: true),
        });
        Assert.Empty(sameUpdates);

        var newerUpdates = await service.CheckForUpdatesAsync(new[]
        {
            MakeInstalled("Windows Terminal", family, "1.25.3131.0", storeSigned: true),
        });
        var update = Assert.Single(newerUpdates);
        Assert.Equal(new Version(1, 25, 3551, 0), update.LatestVersion);
    }

    private static InstalledApp MakeInstalled(string name, string familyName, string? version, bool storeSigned) =>
        new()
        {
            DisplayName = name,
            PackageFullName = $"{familyName.Replace("_1_pub", "_1.0.0.0_x64__pub")}",
            PackageFamilyName = familyName,
            Version = version,
            Publisher = "Test",
            IsNonStore = !storeSigned,
        };

    private static StoreProduct MakeProduct(string productId, string familyName, params string[] versions) =>
        new()
        {
            ProductId = productId,
            Title = "Product",
            PackageFamilyName = familyName,
            Packages = versions
                .Select(version => new CatalogPackage
                {
                    PackageFamilyName = familyName,
                    Version = version,
                })
                .ToArray(),
        };

    private sealed class FakeCatalog : IStoreCatalogClient
    {
        public required Dictionary<string, string?> Lookups { get; init; }

        public required Dictionary<string, StoreProduct> Products { get; init; }

        public List<string> LookupCalls { get; } = new();

        public Task<IReadOnlyList<StoreSearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StoreSearchResult>>(Array.Empty<StoreSearchResult>());

        public Task<StoreProduct?> GetProductAsync(string productId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Products.TryGetValue(productId, out var product) ? product : null);

        public Task<string?> GetProductIdByPackageFamilyAsync(string packageFamilyName, CancellationToken cancellationToken = default)
        {
            LookupCalls.Add(packageFamilyName);
            return Task.FromResult(
                Lookups.TryGetValue(packageFamilyName, out var productId) ? productId : null);
        }
    }
}
