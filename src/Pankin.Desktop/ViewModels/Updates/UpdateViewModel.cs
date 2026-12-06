using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pankin.Core.Settings;
using Pankin.Core.Updates;
using Pankin.Desktop.Services;

namespace Pankin.Desktop.ViewModels.Updates;

/// <summary>
/// 软件更新 ViewModel：负责驱动“关于”页更新状态、设置开关、下载控制、版本忽略与安装重启闭环
/// </summary>
public sealed partial class UpdateViewModel : ObservableObject
{
    private const string DefaultReleasesUrl = "https://github.com/demgkp1/Pankin/releases/latest";

    private readonly IUpdateService _updateService;
    private readonly SettingsStore? _settingsStore;

    public string CurrentVersion => _updateService.CurrentVersion;
    public string CurrentVersionDisplay => $"Pankin v{CurrentVersion.TrimStart('v', 'V')} (Ubuntu Linux)";

    public string RuntimeModeText => _updateService.RuntimeKind switch
    {
        UpdateRuntimeKind.AppImage => "AppImage 便携版",
        UpdateRuntimeKind.DebianPackage => "DEB 系统包",
        UpdateRuntimeKind.Development => "开发模式",
        _ => "未知形态"
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LatestVersionDisplay))]
    [NotifyPropertyChangedFor(nameof(CanIgnore))]
    private string? _latestVersion;

    public string LatestVersionDisplay => string.IsNullOrWhiteSpace(LatestVersion)
        ? string.Empty
        : $"v{LatestVersion.TrimStart('v', 'V')}";

    [ObservableProperty]
    private UpdateState _state;

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    private string _lastCheckedText = "尚未检查";

    [ObservableProperty]
    private string _publishedDateText = string.Empty;

    [ObservableProperty]
    private string _packageSizeText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorMessage))]
    private string? _error;

    public string? ErrorMessage => Error;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReleaseNotes))]
    private string? _releaseNotes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadPercentText))]
    private double _downloadProgress;

    public string DownloadPercentText => $"{Math.Clamp((int)Math.Round(DownloadProgress * 100), 0, 100)}%";

    public UpdateStep? FailedStep => _updateService.FailedStep;

    public bool IsChecking => State == UpdateState.Checking;
    public bool IsUpToDate => State == UpdateState.UpToDate;
    public bool IsAvailable => State == UpdateState.Available;
    public bool IsDownloading => State == UpdateState.Downloading;
    public bool IsReady => State == UpdateState.Ready;
    public bool HasFailed => State == UpdateState.Failed;
    public bool HasUpdate => IsAvailable || IsDownloading || IsReady;
    public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(ReleaseNotes);

    public bool CanCheck => !IsChecking && !IsDownloading;
    public bool CanDownload => IsAvailable || (HasFailed && FailedStep == UpdateStep.Download);
    public bool CanCancelDownload => IsDownloading;
    public bool CanInstall => IsReady;
    public bool CanIgnore => HasUpdate && !string.IsNullOrWhiteSpace(LatestVersion);
    public bool HasReleasePage => _updateService.Latest != null || HasFailed;

    public string InstallButtonText =>
        (_updateService.HasDownloadablePackage || !string.IsNullOrWhiteSpace(_updateService.ReadyPackagePath)) &&
        _updateService.RuntimeKind != UpdateRuntimeKind.Development
            ? "立即更新并重启"
            : "前往 Release 页面";

    public bool CheckOnStartup
    {
        get => _settingsStore?.Current.Update.CheckOnStartup ?? true;
        set
        {
            if (_settingsStore == null) return;
            if (_settingsStore.Current.Update.CheckOnStartup == value) return;
            _settingsStore.Update(s => s with { Update = s.Update with { CheckOnStartup = value } });
            OnPropertyChanged();
        }
    }

    public bool AutoUpdate
    {
        get => _settingsStore?.Current.Update.AutoUpdate ?? true;
        set
        {
            if (_settingsStore == null) return;
            if (_settingsStore.Current.Update.AutoUpdate == value) return;
            _settingsStore.Update(s => s with { Update = s.Update with { AutoUpdate = value } });
            OnPropertyChanged();
        }
    }

    public IRelayCommand CheckUpdateCommand { get; }
    public IRelayCommand DownloadUpdateCommand { get; }
    public IRelayCommand CancelDownloadCommand { get; }
    public IRelayCommand InstallAndRestartCommand { get; }
    public IRelayCommand IgnoreVersionCommand { get; }
    public IRelayCommand OpenReleasePageCommand { get; }

    public UpdateViewModel(IUpdateService updateService, SettingsStore? settingsStore = null)
    {
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _settingsStore = settingsStore;

        CheckUpdateCommand = new AsyncRelayCommand(OnCheckUpdateAsync);
        DownloadUpdateCommand = new AsyncRelayCommand(OnDownloadUpdateAsync);
        CancelDownloadCommand = new RelayCommand(OnCancelDownload);
        InstallAndRestartCommand = new RelayCommand(OnInstallAndRestart);
        IgnoreVersionCommand = new RelayCommand(OnIgnoreVersion);
        OpenReleasePageCommand = new RelayCommand(OnOpenReleasePage);

        SyncProperties();
        _updateService.Changed += OnServiceChanged;
        if (_settingsStore != null)
        {
            _settingsStore.Changed += OnSettingsChanged;
        }
    }

    private void SyncProperties()
    {
        var latest = _updateService.Latest;

        State = _updateService.State;
        LatestVersion = latest?.Version;
        Error = _updateService.Error;
        ReleaseNotes = latest?.Notes;
        DownloadProgress = _updateService.DownloadProgress;

        LastCheckedText = _updateService.LastChecked is { } lastChecked
            ? $"上次检查：{lastChecked.ToLocalTime():yyyy-MM-dd HH:mm}"
            : "尚未检查";

        PublishedDateText = latest != null
            ? latest.PublishedAt.ToLocalTime().ToString("yyyy-MM-dd")
            : string.Empty;

        PackageSizeText = latest is { SizeBytes: > 0 }
            ? (latest.SizeBytes >= 1024 * 1024
                ? $"{latest.SizeBytes / (1024.0 * 1024.0):F1} MB"
                : $"{Math.Max(1, latest.SizeBytes / 1024.0):F0} KB")
            : string.Empty;

        bool canInPlaceInstall =
            (_updateService.HasDownloadablePackage || !string.IsNullOrWhiteSpace(_updateService.ReadyPackagePath)) &&
            _updateService.RuntimeKind != UpdateRuntimeKind.Development;

        StatusText = State switch
        {
            UpdateState.Idle => "尚未检查更新",
            UpdateState.Checking => "正在连接 GitHub 检查新版本...",
            UpdateState.UpToDate => $"当前已是最新版本 (v{CurrentVersion.TrimStart('v', 'V')})",
            UpdateState.Available => $"发现新版本 {LatestVersionDisplay}，可立即下载或查看发布说明",
            UpdateState.Downloading => $"正在下载更新包 ({DownloadPercentText})",
            UpdateState.Ready => canInPlaceInstall
                ? $"新版本 {LatestVersionDisplay} 已下载就绪，点击即可更新并重启"
                : $"新版本 {LatestVersionDisplay} 已就绪，可前往 Release 页面获取更新",
            UpdateState.Failed => Error ?? "检查更新失败",
            _ => string.Empty
        };

        OnPropertyChanged(nameof(CurrentVersion));
        OnPropertyChanged(nameof(CurrentVersionDisplay));
        OnPropertyChanged(nameof(RuntimeModeText));
        OnPropertyChanged(nameof(LatestVersionDisplay));
        OnPropertyChanged(nameof(DownloadPercentText));
        OnPropertyChanged(nameof(FailedStep));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(IsUpToDate));
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(HasReleaseNotes));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanCancelDownload));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanIgnore));
        OnPropertyChanged(nameof(HasReleasePage));
        OnPropertyChanged(nameof(InstallButtonText));
    }

    private void OnServiceChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(SyncProperties);
    }

    private void OnSettingsChanged(object? sender, PankinSettings e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(CheckOnStartup));
            OnPropertyChanged(nameof(AutoUpdate));
        });
    }

    private async Task OnCheckUpdateAsync()
    {
        try
        {
            await _updateService.CheckAsync(userInitiated: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = $"检查更新出错: {ex.Message}";
        }
    }

    private async Task OnDownloadUpdateAsync()
    {
        try
        {
            await _updateService.DownloadAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = $"下载出错: {ex.Message}";
        }
    }

    private void OnCancelDownload()
    {
        _updateService.CancelDownload();
    }

    private void OnInstallAndRestart()
    {
        _updateService.InstallAndRestart();
    }

    private void OnIgnoreVersion()
    {
        _updateService.IgnoreCurrentRelease();
    }

    private void OnOpenReleasePage()
    {
        var url = !string.IsNullOrWhiteSpace(_updateService.Latest?.PageUrl)
            ? _updateService.Latest!.PageUrl
            : DefaultReleasesUrl;
        _ = DesktopAppContext.Instance.ActionHost.OpenAsync(url);
    }
}
