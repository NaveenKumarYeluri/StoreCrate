using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StoreCrate.Core.Models;

namespace StoreCrate.App.ViewModels;

public enum DownloadState
{
    Queued,
    Downloading,
    ReadyToInstall,
    Installing,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>
/// One queued install: download progress, install state and user actions.
/// Each item owns its own commands so that running an action for one app
/// never disables or highlights the buttons of every other app.
/// </summary>
public sealed partial class DownloadItem : ObservableObject
{
    public DownloadItem(InstallPlan plan, bool autoInstall = true)
    {
        Plan = plan;
        AutoInstall = autoInstall;
        State = DownloadState.Queued;
        StatusText = "Queued";
        DetailText = $"{plan.AllPackages.Count} package(s)";
    }

    public InstallPlan Plan { get; }

    /// <summary>
    /// When true, installation begins automatically after download finishes.
    /// Background automatic app updates set this to false so running apps are never restarted unexpectedly.
    /// </summary>
    public bool AutoInstall { get; }

    internal IReadOnlyList<DownloadedPackage>? DownloadedPackages { get; set; }

    internal string? StagingDirectory { get; set; }

    public string ProductId => Plan.Product.ProductId;

    public string Title => Plan.Product.Title;

    public string PublisherText => Plan.Product.PublisherText;

    public string? LogoUrl => Plan.Product.LogoUrl;

    public string PackageCountText => Plan.Dependencies.Count == 0
        ? "Main package only"
        : $"Main package + {Plan.Dependencies.Count} dependenc{(Plan.Dependencies.Count == 1 ? "y" : "ies")}";

    [ObservableProperty]
    private DownloadState _state;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _detailText = string.Empty;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private string? _errorMessage;

    public bool IsCompleted => State == DownloadState.Completed;

    public bool IsReadyToInstall => State == DownloadState.ReadyToInstall;

    public bool IsFailed => State == DownloadState.Failed;

    public bool IsQueued => State == DownloadState.Queued;

    public bool CanInstall => State == DownloadState.ReadyToInstall;

    public bool CanDismiss => State == DownloadState.ReadyToInstall;

    public bool CanCancel => State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Installing;

    public bool CanRetry => State is DownloadState.Failed or DownloadState.Cancelled;

    public bool CanOpen => State is DownloadState.Completed;

    public bool CanLaunch => CanOpen;

    public string PercentText => $"{Math.Clamp(Progress, 0, 100):0}%";

    public Func<DownloadItem, Task>? InstallHandler { get; set; }

    public Action<DownloadItem>? DismissHandler { get; set; }

    public Func<DownloadItem, Task>? OpenHandler { get; set; }

    public Action<DownloadItem>? CancelHandler { get; set; }

    public Action<DownloadItem>? RetryHandler { get; set; }

    [RelayCommand]
    private async Task InstallAsync()
    {
        if (!CanInstall || InstallHandler is null)
        {
            return;
        }

        await InstallHandler(this);
    }

    [RelayCommand]
    private void Dismiss() => DismissHandler?.Invoke(this);

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (!CanOpen)
        {
            return;
        }

        if (OpenHandler is not null)
        {
            await OpenHandler(this);
        }
    }

    public IAsyncRelayCommand LaunchCommand => OpenCommand;

    [RelayCommand]
    private void Cancel() => CancelHandler?.Invoke(this);

    [RelayCommand]
    private void Retry() => RetryHandler?.Invoke(this);

    partial void OnStateChanged(DownloadState value)
    {
        IsActive = value is DownloadState.Queued or DownloadState.Downloading or DownloadState.Installing;
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsReadyToInstall));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsQueued));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanDismiss));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanOpen));
        OnPropertyChanged(nameof(CanLaunch));
    }

    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(PercentText));
}
