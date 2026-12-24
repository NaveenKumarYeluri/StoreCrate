using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using StoreCrate.App.ViewModels;
using StoreCrate.Core.Logging;
using StoreCrate.Core.Models;
using StoreCrate.Core.Services;

namespace StoreCrate.App.Services;

/// <summary>Runs the download → install pipeline for queued products.</summary>
public sealed partial class DownloadManager : ObservableObject
{
    private readonly IServiceProvider _services;
    private readonly ISettingsService _settings;
    private readonly SemaphoreSlim _gate;
    private readonly ConcurrentDictionary<DownloadItem, CancellationTokenSource> _cancellations = new();

    public DownloadManager(IServiceProvider services, ISettingsService settings)
    {
        _services = services;
        _settings = settings;
        // Note: The semaphore capacity is fixed at startup. Changes to MaxConcurrentDownloads require an app restart to take effect.
        _gate = new SemaphoreSlim(
            Math.Clamp(settings.Current.MaxConcurrentDownloads, 1, 4),
            Math.Clamp(settings.Current.MaxConcurrentDownloads, 1, 4));
    }

    public ObservableCollection<DownloadItem> Items { get; } = new();

    public event EventHandler<StoreProduct>? InstallCompleted;

    [ObservableProperty]
    private int _activeCount;

    [ObservableProperty]
    private int _readyToInstallCount;

    public bool HasItems => Items.Count > 0;

    public bool HasActive => ActiveCount > 0;

    public bool HasReadyToInstall => ReadyToInstallCount > 0;

    public bool HasCompleted => Items.Any(i => i.State is DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled);

    public DownloadItem Enqueue(InstallPlan plan, bool autoInstall = true)
    {
        var existing = Items.FirstOrDefault(i =>
            (i.IsActive || i.IsReadyToInstall) &&
            string.Equals(i.ProductId, plan.Product.ProductId, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            // If a user explicitly requests install on an already-staged auto-update, start installing it now.
            if (autoInstall && existing.IsReadyToInstall)
            {
                _ = InstallAsync(existing);
            }

            return existing;
        }

        var item = new DownloadItem(plan, autoInstall)
        {
            InstallHandler = InstallAsync,
            DismissHandler = Dismiss,
            CancelHandler = Cancel,
            RetryHandler = Retry,
            OpenHandler = LaunchAsync,
        };
        Items.Insert(0, item);
        OnPropertyChanged(nameof(HasItems));
        _ = ProcessAsync(item);
        return item;
    }

    public void Dismiss(DownloadItem item)
    {
        if (item.IsActive)
        {
            return;
        }

        Items.Remove(item);
        if (!_settings.Current.KeepDownloadedPackages && !string.IsNullOrEmpty(item.StagingDirectory))
        {
            TryDelete(item.StagingDirectory);
        }

        Recalculate();
    }

    public void InstallAllReady()
    {
        foreach (var item in Items.Where(i => i.IsReadyToInstall).ToList())
        {
            _ = InstallAsync(item);
        }
    }

    public void Cancel(DownloadItem item)
    {
        if (_cancellations.TryGetValue(item, out var cancellation))
        {
            cancellation.Cancel();
        }
    }

    public void Retry(DownloadItem item)
    {
        if (item.IsActive)
        {
            return;
        }

        // Reuse already-downloaded packages if they are still on disk.
        if (item.DownloadedPackages is { Count: > 0 } cached && cached.All(p => File.Exists(p.FilePath)))
        {
            _ = InstallAsync(item);
            return;
        }

        item.DownloadedPackages = null;
        item.Progress = 0;
        item.ErrorMessage = null;
        item.State = DownloadState.Queued;
        item.StatusText = "Queued";
        item.DetailText = "Waiting for a download slot";
        _ = ProcessAsync(item);
    }

    public void ClearCompleted()
    {
        foreach (var item in Items.Where(i => !i.IsActive && !i.IsReadyToInstall).ToList())
        {
            Items.Remove(item);
        }

        Recalculate();
    }

    public void OpenDownloadsFolder() =>
        _services.GetRequiredService<DialogService>().OpenInExplorer(_settings.DownloadDirectory);

    public async Task LaunchAsync(DownloadItem item)
    {
        if (item is null || !item.IsCompleted)
        {
            return;
        }

        var familyName = item.Plan.Product.PackageFamilyName;
        InstalledApp? app = null;
        var installedApps = _services.GetRequiredService<IInstalledAppService>();

        if (!string.IsNullOrWhiteSpace(familyName))
        {
            app = await installedApps.FindInstalledAsync(familyName).ConfigureAwait(true);
        }

        if (app is null && item.Plan.MainPackage is not null)
        {
            app = await installedApps.FindInstalledAsync(item.Plan.MainPackage.Moniker).ConfigureAwait(true);
        }

        if (app is not null)
        {
            var launched = await installedApps.LaunchAsync(app).ConfigureAwait(true);
            if (!launched)
            {
                item.DetailText = "Windows could not launch this app.";
            }
        }
        else
        {
            item.DetailText = "App is not registered with Windows.";
        }
    }

    public async Task InstallAsync(DownloadItem item)
    {
        if (item is null || item.IsActive || item.IsCompleted)
        {
            return;
        }

        if (item.DownloadedPackages is not { Count: > 0 } downloaded ||
            !downloaded.All(p => File.Exists(p.FilePath)))
        {
            item.DownloadedPackages = null;
            Retry(item);
            return;
        }

        var cancellation = new CancellationTokenSource();
        _cancellations[item] = cancellation;
        item.ErrorMessage = null;
        Recalculate();

        try
        {
            await _gate.WaitAsync(cancellation.Token).ConfigureAwait(true);

            try
            {
                await RunInstallStepAsync(item, downloaded, item.StagingDirectory, cancellation.Token)
                    .ConfigureAwait(true);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            item.State = DownloadState.ReadyToInstall;
            item.StatusText = "Ready to install";
            item.DetailText = "Update cancelled. Files are still staged — click Install when ready.";
        }
        catch (Exception ex)
        {
            var message = ErrorDetails.Describe(ex);
            AppLog.Error($"Install for {item.ProductId} failed: {message}", ex);
            item.State = DownloadState.Failed;
            item.StatusText = "Install failed";
            item.DetailText = message;
            item.ErrorMessage = message;
        }
        finally
        {
            _cancellations.TryRemove(item, out _);
            cancellation.Dispose();
            Recalculate();
        }
    }

    private async Task ProcessAsync(DownloadItem item)
    {
        var cancellation = new CancellationTokenSource();
        _cancellations[item] = cancellation;
        Recalculate();

        try
        {
            await _gate.WaitAsync(cancellation.Token).ConfigureAwait(true);

            try
            {
                item.State = DownloadState.Downloading;
                item.StatusText = "Downloading";
                item.DetailText = "Preparing download";

                var directory = ResolveProductStagingDirectory(item.ProductId);
                Directory.CreateDirectory(directory);
                item.StagingDirectory = directory;

                var downloadService = _services.GetRequiredService<IDownloadService>();
                var packages = item.Plan.AllPackages;
                var downloaded = new List<DownloadedPackage>(packages.Count);

                for (var index = 0; index < packages.Count; index++)
                {
                    cancellation.Token.ThrowIfCancellationRequested();

                    var package = packages[index];
                    var slot = index;
                    item.DetailText = $"Package {index + 1} of {packages.Count} · {package.Name}";

                    var progress = new DispatcherProgress<DownloadProgress>(value =>
                    {
                        var fraction = (slot + value.Fraction) / packages.Count;
                        item.Progress = Math.Clamp(fraction * 100, 0, 100);
                        item.DetailText = $"{value.FileName} · {value.SizeText}";
                    });

                    downloaded.Add(await downloadService
                        .DownloadAsync(package, directory, progress, cancellation.Token)
                        .ConfigureAwait(true));
                }

                item.Progress = 100;
                item.DownloadedPackages = downloaded;

                if (!item.AutoInstall)
                {
                    item.State = DownloadState.ReadyToInstall;
                    item.StatusText = "Ready to install";
                    item.DetailText = "Downloaded. Click Install when ready (close the app first if it is running).";
                    return;
                }

                await RunInstallStepAsync(item, downloaded, directory, cancellation.Token)
                    .ConfigureAwait(true);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            item.State = DownloadState.Cancelled;
            item.StatusText = "Cancelled";
            item.DetailText = "The download was cancelled.";
        }
        catch (Exception ex)
        {
            var message = ErrorDetails.Describe(ex);
            AppLog.Error($"Download for {item.ProductId} failed: {message}", ex);
            item.State = DownloadState.Failed;
            item.StatusText = "Failed";
            item.DetailText = message;
            item.ErrorMessage = message;
        }
        finally
        {
            _cancellations.TryRemove(item, out _);
            cancellation.Dispose();
            Recalculate();
        }
    }

    private async Task RunInstallStepAsync(
        DownloadItem item,
        IReadOnlyList<DownloadedPackage> downloaded,
        string? directory,
        CancellationToken cancellationToken)
    {
        item.State = DownloadState.Installing;
        item.StatusText = "Installing";
        item.DetailText = "Registering packages with Windows";

        var installer = _services.GetRequiredService<IAppInstaller>();
        var installProgress = new DispatcherProgress<double>(fraction =>
        {
            item.Progress = Math.Clamp(fraction * 100, 0, 100);
            item.DetailText = $"Installing · {fraction * 100:0}%";
        });

        var result = await installer
            .InstallAsync(item.Plan, downloaded, installProgress, cancellationToken, forceShutdown: false)
            .ConfigureAwait(true);

        if (result.IsSuccess)
        {
            item.Progress = 100;
            item.State = DownloadState.Completed;
            item.StatusText = "Installed";
            item.DetailText = result.Message;
            item.DownloadedPackages = null;

            if (!_settings.Current.KeepDownloadedPackages && !string.IsNullOrEmpty(directory))
            {
                TryDelete(directory);
            }

            InstallCompleted?.Invoke(this, item.Plan.Product);
        }
        else if (string.Equals(result.ErrorCode, "0x80073D02", StringComparison.OrdinalIgnoreCase))
        {
            // App is currently running — keep staged packages and let the user install once closed.
            item.Progress = 100;
            item.State = DownloadState.ReadyToInstall;
            item.StatusText = "App is running";
            item.DetailText = "Close this app, then click Install to apply the update.";
            item.ErrorMessage = null;
        }
        else
        {
            item.State = DownloadState.Failed;
            item.StatusText = result.Status == InstallStatus.NeedsAttention
                ? "Needs attention"
                : "Install failed";
            item.DetailText = result.Message;
            item.ErrorMessage = result.Message;
        }
    }

    private void Recalculate()
    {
        ActiveCount = Items.Count(i => i.IsActive);
        ReadyToInstallCount = Items.Count(i => i.IsReadyToInstall);
        OnPropertyChanged(nameof(HasActive));
        OnPropertyChanged(nameof(HasReadyToInstall));
        OnPropertyChanged(nameof(HasCompleted));
        OnPropertyChanged(nameof(HasItems));
    }

    private string ResolveProductStagingDirectory(string productId)
    {
        var root = Path.GetFullPath(_settings.DownloadDirectory);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        var safeSegment = DownloadService.SanitizeFileName(productId);
        var candidate = Path.GetFullPath(Path.Combine(root, safeSegment));

        if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Invalid product staging directory for '{productId}'.");
        }

        return candidate;
    }

    private void TryDelete(string directory)
    {
        try
        {
            var root = Path.GetFullPath(_settings.DownloadDirectory);
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            var target = Path.GetFullPath(directory);

            // Never delete outside the configured download staging root.
            if (!target.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
        catch
        {
            // Leftover packages can be cleaned up manually.
        }
    }

    private sealed class DispatcherProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public DispatcherProgress(Action<T> report) => _report = report;

        public void Report(T value) => Dispatcher.UIThread.Post(() => _report(value));
    }
}
