using Pankin.Core.Selection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Pankin.Core.Abstractions;
using Pankin.Core.Modules.Hosting;
using Pankin.Core.Updates;
using Pankin.Platform.Linux;
using Pankin.Desktop.Services;
using Pankin.Desktop.ViewModels;
using Pankin.Desktop.Views;
using SharpHook;
using SharpHook.Native;

namespace Pankin.Desktop;

public partial class App : Application
{
    public static bool IsShuttingDown { get; private set; }

    private static LaunchCommand _startupCommand = LaunchCommand.Show;

    public static void SetStartupCommand(LaunchCommand command) => _startupCommand = command;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private CancellationTokenSource? _ipcCts;

    private MainWindow? _mainWindow;
    private ClipboardWindow? _clipboardWindow;
    private SuperPanelWindow? _superPanelWindow;
    private SettingsWindow? _settingsWindow;

    private MainViewModel? _mainVm;
    private ClipboardViewModel? _clipboardVm;
    private SuperPanelViewModel? _superPanelVm;
    private SettingsViewModel? _settingsVm;

    private long _lastMainToggleMs;
    private long _lastClipboardToggleMs;
    private long _lastSuperPanelShowMs;
    private long _lastSettingsShowMs;
    private long _panelActivationGeneration;
    private long _mainWindowShownMs;
    private long _clipboardWindowShownMs;
    private long _superPanelWindowShownMs;
    private readonly object _updateNotifyLock = new();
    private string? _notifiedUpdateVersion;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += (_, _) =>
            {
                IsShuttingDown = true;
                try
                {
                    _ipcCts?.Cancel();
                }
                catch
                {
                    // Ignore cancellation race during exit
                }
                DesktopAppContext.Instance.Dispose();
                SingleInstanceCoordinator.Release();
            };

            var appIcon = CreateAppIcon();

            _mainVm = new MainViewModel();
            _mainWindow = new MainWindow
            {
                DataContext = _mainVm,
                Icon = appIcon
            };

            _clipboardVm = new ClipboardViewModel();
            _clipboardWindow = new ClipboardWindow
            {
                DataContext = _clipboardVm,
                Icon = appIcon
            };

            _superPanelVm = new SuperPanelViewModel();
            _superPanelWindow = new SuperPanelWindow
            {
                DataContext = _superPanelVm,
                Icon = appIcon
            };

            _settingsVm = new SettingsViewModel();
            _settingsWindow = new SettingsWindow
            {
                DataContext = _settingsVm,
                Icon = appIcon
            };

            bool shouldShowMain = _startupCommand is LaunchCommand.Show or LaunchCommand.Toggle;
            // The lifetime automatically shows MainWindow. Leave it unset for background/sub-window launches.
            if (shouldShowMain) desktop.MainWindow = _mainWindow;

            if (DesktopAppContext.Instance.ClipboardService is LinuxClipboardService clipboard)
            {
                clipboard.ConfigureDesktopClipboard(
                    async ct =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return await Dispatcher.UIThread.InvokeAsync(() =>
                            _mainWindow.Clipboard?.TryGetTextAsync() ?? Task.FromResult<string?>(null));
                    },
                    async (text, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            (_mainWindow.Clipboard ?? throw new InvalidOperationException("Native clipboard is unavailable"))
                                .SetTextAsync(text));
                    });
            }

            // 应用全局外观设置
            ApplyAppearance(DesktopAppContext.Instance.SettingsStore.Current.General);
            DesktopAppContext.Instance.SettingsStore.Changed += (_, s) =>
            {
                DesktopAppContext.Instance.SystemTray.SetVisible(s.General.ShowTrayIcon);
                Dispatcher.UIThread.Post(() => ApplyAppearance(s.General));
            };
            this.ActualThemeVariantChanged += (_, _) => ApplyAppearance(DesktopAppContext.Instance.SettingsStore.Current.General);

            // 联动窗口关闭/隐藏与跨窗口呼出事件
            _mainVm.RequestHideWindow += () => _mainWindow.Hide();
            _mainVm.RequestOpenClipboard += () => ToggleClipboardWindow(bypassThrottle: true);
            _mainVm.RequestOpenSettings += tabIndex => ShowSettings(tabIndex, bypassThrottle: true);
            _mainVm.RequestOpenSuperPanel += (text, mode) => ShowSuperPanel(text, mode: mode, bypassThrottle: true);
            _mainVm.OpenUpdateSettings = () => ShowSettings(10);
            _mainVm.RefreshUpdateStatus(DesktopAppContext.Instance.UpdateService.State, DesktopAppContext.Instance.UpdateService.Latest);
            DesktopAppContext.Instance.RequestShutdown = ExitApplication;

            _clipboardVm.RequestHideWindow += () => _clipboardWindow.Hide();
            _clipboardVm.RequestSendToLauncher += text =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_mainVm != null) _mainVm.SearchQuery = text;
                    if (_mainWindow != null && !_mainWindow.IsVisible)
                    {
                        ToggleMainWindow(bypassThrottle: true);
                    }
                    else if (_mainWindow != null)
                    {
                        Interlocked.Increment(ref _panelActivationGeneration);
                        SurfaceWindow(_mainWindow);
                        _mainWindow.FocusSearchInput();
                    }
                });
            };

            _superPanelVm.RequestHideWindow += () => _superPanelWindow.Hide();
            _superPanelVm.RequestOpenRename += files => ShowRenameWindow(files);

            // 拦截所有应用窗口内的全局热键
            RegisterGlobalWindowKeyHandlers();

            // 挂载托盘图标
            SetupTrayIcon();

            // 监听全局输入钩子事件
            WireGlobalInputHooks();

            // 异步初始化底层服务并展示主界面/首次向导
            _ = InitializeDesktopContextAsync();

            // 彻底移除首次运行向导，直接就绪常驻后台并唤起主启动器
            var context = DesktopAppContext.Instance;
            if (!context.SettingsStore.Current.General.SetupCompleted)
            {
                var updated = context.SettingsStore.Current with
                {
                    General = context.SettingsStore.Current.General with { SetupCompleted = true }
                };
                context.SettingsStore.Save(updated);
            }

            // 启动单实例 IPC 监听
            _ipcCts = new CancellationTokenSource();
            _ = Task.Run(() => SingleInstanceCoordinator.ListenAsync(OnIpcCommandReceived, _ipcCts.Token));

            ApplySavedMainWindowPosition();
            switch (_startupCommand)
            {
                case LaunchCommand.Show:
                case LaunchCommand.Toggle:
                    SurfaceWindow(_mainWindow);
                    _mainWindow.FocusSearchInput();
                    _mainWindowShownMs = Environment.TickCount64;
                    break;
                case LaunchCommand.Clipboard:
                    Dispatcher.UIThread.Post(() => ToggleClipboardWindow(bypassThrottle: true));
                    break;
                case LaunchCommand.SuperPanel:
                    Dispatcher.UIThread.Post(() => ShowSuperPanel(bypassThrottle: true));
                    break;
                case LaunchCommand.Settings:
                    Dispatcher.UIThread.Post(() => ShowSettings(bypassThrottle: true));
                    break;
                case LaunchCommand.Autostart:
                default:
                    break;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static void ApplyAppearance(Pankin.Core.Settings.GeneralSettings general)
    {
        if (Current == null) return;

        // 1. Theme Variant
        Current.RequestedThemeVariant = general.Theme switch
        {
            Pankin.Core.Settings.ThemeMode.Light => Avalonia.Styling.ThemeVariant.Light,
            Pankin.Core.Settings.ThemeMode.Dark => Avalonia.Styling.ThemeVariant.Dark,
            _ => Avalonia.Styling.ThemeVariant.Default
        };

        bool isLight = general.Theme == Pankin.Core.Settings.ThemeMode.Light || (general.Theme == Pankin.Core.Settings.ThemeMode.System && Current.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light);

        // 2. Opacity
        byte alpha = (byte)Math.Clamp((int)Math.Round(general.PanelOpacity * 255.0), 102, 255);
        byte r = isLight ? (byte)251 : (byte)20;
        byte g = isLight ? (byte)251 : (byte)20;
        byte b = isLight ? (byte)252 : (byte)23;
        var surfaceBrush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(alpha, r, g, b));
        Current.Resources["Pk.Surface"] = surfaceBrush;
        // Keep the saved opacity as the tint alpha. MainWindow adds a separate
        // readability shield only when the backend does not report background blur.
        Current.Resources["Pk.LauncherSurface"] = new Avalonia.Media.SolidColorBrush(
            Avalonia.Media.Color.FromArgb(alpha, isLight ? (byte)245 : (byte)48,
                isLight ? (byte)244 : (byte)49, isLight ? (byte)242 : (byte)53));

        // 3. Accent Color
        if (Avalonia.Media.Color.TryParse(general.AccentColor, out var accentColor))
        {
            var accentBrush = new Avalonia.Media.SolidColorBrush(accentColor);
            Current.Resources["Pk.Accent"] = accentBrush;

            byte strongR = (byte)Math.Max(0, accentColor.R * 0.85);
            byte strongG = (byte)Math.Max(0, accentColor.G * 0.85);
            byte strongB = (byte)Math.Max(0, accentColor.B * 0.85);
            Current.Resources["Pk.AccentStrong"] = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(255, strongR, strongG, strongB));

            Current.Resources["Pk.AccentSoft"] = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0x2B, accentColor.R, accentColor.G, accentColor.B));
            Current.Resources["Pk.AccentSofter"] = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0x17, accentColor.R, accentColor.G, accentColor.B));

            byte textR = isLight ? (byte)Math.Max(0, accentColor.R * 0.75) : (byte)Math.Min(255, accentColor.R * 1.3);
            byte textG = isLight ? (byte)Math.Max(0, accentColor.G * 0.75) : (byte)Math.Min(255, accentColor.G * 1.3);
            byte textB = isLight ? (byte)Math.Max(0, accentColor.B * 0.75) : (byte)Math.Min(255, accentColor.B * 1.3);
            Current.Resources["Pk.AccentText"] = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(255, textR, textG, textB));
        }

        // 4. Panel Radius
        Current.Resources["Pk.Radius.Window"] = new CornerRadius(Math.Max(0, general.PanelRadius));
    }

    private async Task InitializeDesktopContextAsync()
    {
        try
        {
            await DesktopAppContext.Instance.InitializeAsync().ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => _mainVm?.LoadDefaultApps());

            if (DesktopAppContext.Instance.SettingsStore.Current.Update.CheckOnStartup)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(3000).ConfigureAwait(false);
                        await DesktopAppContext.Instance.UpdateService.CheckAsync(userInitiated: false, System.Threading.CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Pankin] Failed to check updates on startup: {ex}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Pankin] Failed to initialize desktop context: {ex}");
        }
    }

    private void RegisterGlobalWindowKeyHandlers()
    {
        InputElement.KeyDownEvent.AddClassHandler<Window>(OnAnyWindowKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnAnyWindowKeyDown(Window window, KeyEventArgs e)
    {
        if (window is SettingsWindow && _settingsVm is { RecordingTarget: not null }) return;

        var s = DesktopAppContext.Instance.SettingsStore.Current;
        var modules = s.Modules;

        if (modules.Launcher && MatchesAvaloniaKey(e, s.Launcher.Hotkey))
        {
            ToggleMainWindow();
            e.Handled = true;
            return;
        }

        if (modules.Clipboard && MatchesAvaloniaKey(e, s.Clipboard.Hotkey))
        {
            ToggleClipboardWindow();
            e.Handled = true;
            return;
        }

        if (modules.SuperPanel && MatchesAvaloniaKey(e, s.SuperPanel.Hotkey))
        {
            ShowSuperPanel();
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.OemComma)
        {
            ShowSettings();
            e.Handled = true;
            return;
        }
    }

    private static bool MatchesAvaloniaKey(KeyEventArgs e, string? hotkey)
    {
        if (string.IsNullOrWhiteSpace(hotkey)) return false;
        var parts = hotkey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool reqCtrl = false, reqAlt = false, reqShift = false, reqMeta = false;
        string? mainKey = null;

        foreach (var p in parts)
        {
            var l = p.ToLowerInvariant();
            if (l is "ctrl" or "control") reqCtrl = true;
            else if (l is "alt" or "option") reqAlt = true;
            else if (l is "shift") reqShift = true;
            else if (l is "super" or "win" or "meta") reqMeta = true;
            else mainKey = p;
        }

        bool isCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool isAlt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool isMeta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);

        if (isCtrl != reqCtrl || isAlt != reqAlt || isShift != reqShift || isMeta != reqMeta)
            return false;

        if (string.IsNullOrEmpty(mainKey)) return false;

        if (string.Equals(mainKey, "space", StringComparison.OrdinalIgnoreCase))
            return e.Key == Key.Space;

        if (Enum.TryParse<Key>(mainKey, true, out var parsedKey))
            return e.Key == parsedKey;

        return false;
    }

    private const int TrayMenuLauncherId = 1;
    private const int TrayMenuClipboardId = 2;
    private const int TrayMenuSuperPanelId = 3;
    private const int TrayMenuSeparator1Id = 4;
    private const int TrayMenuSettingsId = 5;
    private const int TrayMenuCheckUpdateId = 6;
    private const int TrayMenuRescanAppsId = 7;
    private const int TrayMenuSeparator2Id = 8;
    private const int TrayMenuExitId = 9;

    private void SetupTrayIcon()
    {
        const string defaultTooltip = "Pankin - Linux 桌面效率工具";

        IReadOnlyList<SystemTrayMenuItem> menuItems =
        [
            new SystemTrayMenuItem(TrayMenuLauncherId, "打开启动器"),
            new SystemTrayMenuItem(TrayMenuClipboardId, "剪贴板历史"),
            new SystemTrayMenuItem(TrayMenuSuperPanelId, "超级面板 & AI 对话"),
            new SystemTrayMenuItem(TrayMenuSeparator1Id, string.Empty, IsSeparator: true),
            new SystemTrayMenuItem(TrayMenuSettingsId, "系统设置 (Alt+,)"),
            new SystemTrayMenuItem(TrayMenuCheckUpdateId, "检查更新"),
            new SystemTrayMenuItem(TrayMenuRescanAppsId, "重新扫描桌面应用"),
            new SystemTrayMenuItem(TrayMenuSeparator2Id, string.Empty, IsSeparator: true),
            new SystemTrayMenuItem(TrayMenuExitId, "退出 Pankin")
        ];

        var systemTray = DesktopAppContext.Instance.SystemTray;
        var pixmap = LoadTrayIconPixmap();
        var isVisible = DesktopAppContext.Instance.SettingsStore.Current.General.ShowTrayIcon;

        systemTray.Activated += (_, _) => ToggleMainWindow(bypassThrottle: true);
        systemTray.MenuItemClicked += (_, id) => Dispatcher.UIThread.Post(() => HandleTrayMenuClick(id));

        DesktopAppContext.Instance.UpdateService.Changed += (_, _) =>
        {
            var update = DesktopAppContext.Instance.UpdateService;
            var state = update.State;
            var latest = update.Latest;

            if (state is UpdateState.Available or UpdateState.Ready && latest != null)
            {
                var tooltip = $"Pankin - {string.Format(Pankin.Core.Localization.Strings.Get("Tray_UpdateReady"), latest.Version)}";
                systemTray.SetToolTip("Pankin", tooltip);

                bool shouldNotify = false;
                if (!string.IsNullOrWhiteSpace(latest.Version))
                {
                    lock (_updateNotifyLock)
                    {
                        if (!string.Equals(_notifiedUpdateVersion, latest.Version, StringComparison.OrdinalIgnoreCase))
                        {
                            _notifiedUpdateVersion = latest.Version;
                            shouldNotify = true;
                        }
                    }
                }

                if (shouldNotify)
                {
                    var ver = latest.Version.TrimStart('v', 'V');
                    var body = state == UpdateState.Ready
                        ? $"新版本 v{ver} 已准备就绪，打开设置即可更新。"
                        : $"发现新版本 v{ver}，点击托盘或启动器徽章查看详情。";
                    LinuxUpdateInstaller.SendDesktopNotification("Pankin 发现新版本", body);
                }
            }
            else if (state is UpdateState.UpToDate or UpdateState.Idle)
            {
                systemTray.SetToolTip("Pankin", defaultTooltip);
            }

            Dispatcher.UIThread.Post(() => _mainVm?.RefreshUpdateStatus(state, latest));
        };

        _ = StartSystemTrayAsync(systemTray, defaultTooltip, pixmap, menuItems, isVisible);
    }

    private static async Task StartSystemTrayAsync(
        ISystemTrayService systemTray,
        string tooltip,
        SystemTrayIconPixmap? pixmap,
        IReadOnlyList<SystemTrayMenuItem> menuItems,
        bool isVisible)
    {
        try
        {
            await systemTray.StartAsync(
                id: "pankin",
                title: "Pankin",
                tooltip: tooltip,
                iconPixmap: pixmap,
                menuItems: menuItems,
                isVisible: isVisible).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Pankin] Failed to start system tray service: {ex}");
        }
    }

    private void HandleTrayMenuClick(int id)
    {
        switch (id)
        {
            case TrayMenuLauncherId:
                ToggleMainWindow(bypassThrottle: true);
                break;
            case TrayMenuClipboardId:
                ToggleClipboardWindow(bypassThrottle: true);
                break;
            case TrayMenuSuperPanelId:
                ShowSuperPanel(bypassThrottle: true);
                break;
            case TrayMenuSettingsId:
                ShowSettings(bypassThrottle: true);
                break;
            case TrayMenuCheckUpdateId:
                ShowSettings(10, bypassThrottle: true);
                _ = CheckForUpdatesFromTrayAsync();
                break;
            case TrayMenuRescanAppsId:
                _ = RescanAppsFromTrayAsync();
                break;
            case TrayMenuExitId:
                ShutdownGracefully();
                break;
        }
    }

    private static async Task CheckForUpdatesFromTrayAsync()
    {
        try
        {
            await DesktopAppContext.Instance.UpdateService.CheckAsync(userInitiated: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Pankin] Failed to check updates from tray: {ex}");
        }
    }

    private async Task RescanAppsFromTrayAsync()
    {
        try
        {
            await DesktopAppContext.Instance.AppScanner.ScanAppsAsync().ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => _mainVm?.LoadDefaultApps());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Pankin] Failed to rescan desktop apps from tray: {ex}");
        }
    }

    private static SystemTrayIconPixmap? LoadTrayIconPixmap()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Pankin.Desktop/Assets/pankin-tray.png"));
            using var bitmap = new Bitmap(stream);
            int width = bitmap.PixelSize.Width;
            int height = bitmap.PixelSize.Height;
            if (width <= 0 || height <= 0) return null;

            using var wb = new WriteableBitmap(bitmap.PixelSize, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using var fb = wb.Lock();
            bitmap.CopyPixels(fb, AlphaFormat.Unpremul);

            bool isBgra = fb.Format == PixelFormat.Bgra8888;
            bool isRgba = fb.Format == PixelFormat.Rgba8888;
            if ((!isBgra && !isRgba) || fb.RowBytes < width * 4)
            {
                Console.Error.WriteLine($"[Pankin] Unsupported tray icon pixel format: {fb.Format}, rowBytes={fb.RowBytes}");
                return null;
            }

            byte[] src = new byte[fb.RowBytes * height];
            Marshal.Copy(fb.Address, src, 0, src.Length);

            byte[] argb32 = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int srcRow = y * fb.RowBytes;
                int dstRow = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int sIdx = srcRow + x * 4;
                    int dIdx = dstRow + x * 4;
                    byte b0 = src[sIdx];
                    byte b1 = src[sIdx + 1];
                    byte b2 = src[sIdx + 2];
                    byte b3 = src[sIdx + 3];

                    argb32[dIdx] = b3;
                    if (isBgra)
                    {
                        argb32[dIdx + 1] = b2;
                        argb32[dIdx + 2] = b1;
                        argb32[dIdx + 3] = b0;
                    }
                    else
                    {
                        argb32[dIdx + 1] = b0;
                        argb32[dIdx + 2] = b1;
                        argb32[dIdx + 3] = b2;
                    }
                }
            }

            return new SystemTrayIconPixmap(width, height, argb32);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Pankin] Failed to load tray icon pixmap: {ex}");
            return null;
        }
    }

    public void ShowRenameWindow(System.Collections.Generic.IEnumerable<string>? files = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var vm = new RenameViewModel(DesktopAppContext.Instance.BatchRenamer);
            if (files != null)
            {
                vm.AddFiles(files);
            }

            var win = new RenameWindow
            {
                DataContext = vm,
                Icon = CreateAppIcon()
            };
            win.Show();
        });
    }

    private void WireGlobalInputHooks()
    {
        var hook = DesktopAppContext.Instance.InputHook;

        hook.HotkeyTriggered += (_, e) =>
        {
            var modules = DesktopAppContext.Instance.SettingsStore.Current.Modules;
            switch (e.Action)
            {
                case GlobalHotkeyAction.ToggleLauncher:
                    if (modules.Launcher) ToggleMainWindow();
                    break;
                case GlobalHotkeyAction.ToggleClipboard:
                    if (modules.Clipboard) ToggleClipboardWindow();
                    break;
                case GlobalHotkeyAction.ToggleSuperPanel:
                    if (modules.SuperPanel) ShowSuperPanel();
                    break;
                case GlobalHotkeyAction.OpenSettings:
                    ShowSettings();
                    break;
            }
        };

        hook.GlobalPointerPressed += (_, pt) =>
        {
            if (!DesktopAppContext.Instance.SettingsStore.Current.General.HideOnDeactivate ||
                !PanelWindowBehavior.CanUseGlobalPointerCoordinates) return;

            Dispatcher.UIThread.Post(() =>
            {
                long now = Environment.TickCount64;

                void CheckAndHide(Window? win, long shownMs)
                {
                    if (win != null && win.IsVisible && (now - shownMs > 250))
                    {
                        if (!PanelWindowBehavior.ContainsScreenPointWithPopups(win, pt.X, pt.Y) && !win.IsPointerOver)
                        {
                            win.Hide();
                        }
                    }
                }

                CheckAndHide(_mainWindow, _mainWindowShownMs);
                CheckAndHide(_clipboardWindow, _clipboardWindowShownMs);
                CheckAndHide(_superPanelWindow, _superPanelWindowShownMs);
            }, DispatcherPriority.Background);
        };

        hook.SelectionTriggered += (_, e) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_mainWindow?.IsActive == true || _clipboardWindow?.IsActive == true ||
                    _superPanelWindow?.IsActive == true || _settingsWindow?.IsActive == true)
                {
                    return;
                }

                Window?[] openWindows = [_mainWindow, _clipboardWindow, _superPanelWindow, _settingsWindow];
                foreach (var win in openWindows)
                {
                    if (win != null && win.IsVisible)
                    {
                        if (PanelWindowBehavior.CanUseGlobalPointerCoordinates &&
                            PanelWindowBehavior.ContainsScreenPoint(win, e.MouseX, e.MouseY))
                        {
                            return;
                        }
                    }
                }

                var settings = DesktopAppContext.Instance.SettingsStore.Current;
                if (settings.Modules.SuperPanel && settings.SuperPanel.Enabled && settings.SuperPanel.TriggerOnSelection)
                {
                    // 黑名单过滤（基于前台应用进程名或窗口标题）
                    if (settings.SuperPanel.BlacklistedApps.Count > 0 &&
                        SelectionDebounceFilter.IsBlacklisted(e.SourceAppName, e.WindowTitle, settings.SuperPanel.BlacklistedApps))
                    {
                        return;
                    }

                    var ctx = new SelectionContext(
                        Text: e.SelectedText,
                        Files: e.Files,
                        SourceAppName: e.SourceAppName,
                        WindowTitle: e.WindowTitle,
                        PointerX: e.MouseX,
                        PointerY: e.MouseY,
                        Timestamp: DateTime.UtcNow,
                        Failure: SelectionFailure.None);

                    string mode = (!settings.Modules.Ai || !settings.Ai.Enabled || !settings.Ai.AutoTranslateSelection)
                        ? "action"
                        : "translate";
                    ShowSuperPanel(context: ctx, mode: mode);
                }
            });
        };
    }

    private void ApplySavedMainWindowPosition()
    {
        if (_mainWindow == null) return;
        var general = DesktopAppContext.Instance.SettingsStore.Current.General;
        if (general.RememberWindowPosition &&
            general.LauncherPositionX.HasValue &&
            general.LauncherPositionY.HasValue)
        {
            var posX = general.LauncherPositionX.Value;
            var posY = general.LauncherPositionY.Value;

            try
            {
                var screen = _mainWindow.Screens.ScreenFromPoint(new PixelPoint(posX, posY))
                             ?? _mainWindow.Screens.Primary;
                if (screen != null)
                {
                    var wa = screen.WorkingArea;
                    int winW = (int)(_mainWindow.Width > 0 ? _mainWindow.Width : 704);
                    int winH = (int)(_mainWindow.Height > 0 ? _mainWindow.Height : 544);

                    int clampedX = Math.Clamp(posX, wa.X, Math.Max(wa.X, wa.X + wa.Width - winW));
                    int clampedY = Math.Clamp(posY, wa.Y, Math.Max(wa.Y, wa.Y + wa.Height - winH));

                    _mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                    _mainWindow.Position = new PixelPoint(clampedX, clampedY);
                    return;
                }
            }
            catch
            {
                // 忽略多屏探测异常
            }

            _mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
            _mainWindow.Position = new PixelPoint(posX, posY);
        }
        else
        {
            _mainWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private static bool TryAcquireActionThrottle(ref long lastActionMs, int cooldownMs, bool bypassThrottle)
    {
        long now = Environment.TickCount64;
        if (bypassThrottle)
        {
            Interlocked.Exchange(ref lastActionMs, now);
            return true;
        }

        while (true)
        {
            long previous = Volatile.Read(ref lastActionMs);
            if (now - previous < cooldownMs) return false;
            if (Interlocked.CompareExchange(ref lastActionMs, now, previous) == previous) return true;
        }
    }

    public void ToggleMainWindow(bool bypassThrottle = false)
    {
        if (!TryAcquireActionThrottle(ref _lastMainToggleMs, 320, bypassThrottle)) return;
        Interlocked.Increment(ref _panelActivationGeneration);

        Dispatcher.UIThread.Post(() =>
        {
            if (_mainWindow == null) return;
            if (_mainWindow.IsVisible)
            {
                _mainWindow.Hide();
            }
            else
            {
                _clipboardWindow?.Hide();
                _superPanelWindow?.Hide();

                ApplySavedMainWindowPosition();

                SurfaceWindow(_mainWindow);
                _mainWindow.FocusSearchInput();
                _mainWindowShownMs = Environment.TickCount64;
            }
        });
    }

    public void ToggleClipboardWindow(bool bypassThrottle = false)
    {
        if (!TryAcquireActionThrottle(ref _lastClipboardToggleMs, 320, bypassThrottle)) return;
        Interlocked.Increment(ref _panelActivationGeneration);

        Dispatcher.UIThread.Post(() =>
        {
            if (_clipboardWindow == null) return;
            if (_clipboardWindow.IsVisible)
            {
                _clipboardWindow.Hide();
            }
            else
            {
                _mainWindow?.Hide();
                _superPanelWindow?.Hide();

                _clipboardVm?.ReloadItems();
                SurfaceWindow(_clipboardWindow);
                _clipboardWindow.FocusSearchInput();
                _clipboardWindowShownMs = Environment.TickCount64;
            }
        });
    }

    public void ShowSuperPanel(string? text = null, double? x = null, double? y = null, string mode = "translate", SelectionContext? context = null, bool bypassThrottle = false)
    {
        if (!TryAcquireActionThrottle(ref _lastSuperPanelShowMs, 280, bypassThrottle)) return;
        var generation = Interlocked.Increment(ref _panelActivationGeneration);

        _ = Task.Run(async () =>
        {
            string? resolvedText = text;
            if (context == null && string.IsNullOrWhiteSpace(resolvedText))
            {
                try
                {
                    var clipService = DesktopAppContext.Instance.ClipboardService;
                    resolvedText = await clipService.GetPrimarySelectionTextAsync().ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(resolvedText) &&
                        DesktopAppContext.Instance.SettingsStore.Current.SuperPanel.ClipboardFallback)
                    {
                        resolvedText = await clipService.GetTextAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Ignore
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != Volatile.Read(ref _panelActivationGeneration)) return;
                if (_superPanelWindow == null) return;
                _mainWindow?.Hide();
                _clipboardWindow?.Hide();

                var ctx = context ?? new SelectionContext(
                    Text: resolvedText,
                    Files: null,
                    SourceAppName: null,
                    WindowTitle: null,
                    PointerX: x ?? (_mainWindow != null ? _mainWindow.Position.X + 120 : 400),
                    PointerY: y ?? (_mainWindow != null ? _mainWindow.Position.Y + 80 : 300),
                    Timestamp: DateTime.UtcNow,
                    Failure: string.IsNullOrWhiteSpace(resolvedText) ? SelectionFailure.Empty : SelectionFailure.None);

                if (_superPanelWindow.WindowState == WindowState.Minimized)
                {
                    _superPanelWindow.WindowState = WindowState.Normal;
                }
                PanelWindowBehavior.NotifyWindowShown(_superPanelWindow);
                _superPanelWindow.ShowNearPointer(ctx, mode);
                PanelWindowBehavior.NotifyWindowShown(_superPanelWindow);
                _superPanelWindowShownMs = Environment.TickCount64;
            });
        });
    }

    public void ShowSettings(int tabIndex = 0, bool bypassThrottle = false)
    {
        if (!TryAcquireActionThrottle(ref _lastSettingsShowMs, 320, bypassThrottle)) return;
        Interlocked.Increment(ref _panelActivationGeneration);

        Dispatcher.UIThread.Post(() =>
        {
            if (_settingsWindow == null) return;
            _settingsWindow.SelectTab(tabIndex);
            SurfaceWindow(_settingsWindow);
        });
    }

    private static void SurfaceWindow(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }
        PanelWindowBehavior.NotifyWindowShown(window);
        window.Show();
        PanelWindowBehavior.NotifyWindowShown(window);
        if (!window.Topmost)
        {
            window.Topmost = true;
            window.Topmost = false;
        }
        window.Activate();
    }

    private void OnIpcCommandReceived(string wireCommand)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (wireCommand)
            {
                case "show-launcher":
                    if (_mainWindow != null && !_mainWindow.IsVisible)
                    {
                        ToggleMainWindow(bypassThrottle: true);
                    }
                    else if (_mainWindow != null)
                    {
                        Interlocked.Increment(ref _panelActivationGeneration);
                        SurfaceWindow(_mainWindow);
                        _mainWindow.FocusSearchInput();
                    }
                    break;
                case "toggle-launcher":
                    ToggleMainWindow(bypassThrottle: true);
                    break;
                case "toggle-clipboard":
                    ToggleClipboardWindow(bypassThrottle: true);
                    break;
                case "toggle-superpanel":
                    if (_superPanelWindow != null && _superPanelWindow.IsVisible)
                    {
                        Interlocked.Increment(ref _panelActivationGeneration);
                        _superPanelWindow.Hide();
                    }
                    else
                    {
                        ShowSuperPanel(bypassThrottle: true);
                    }
                    break;
                case "open-settings":
                    ShowSettings(bypassThrottle: true);
                    break;
                case "autostart":
                    break;
                case "exit":
                    ShutdownGracefully();
                    break;
            }
        });
    }

    private void ExitApplication() => Dispatcher.UIThread.Post(ShutdownGracefully);

    private void ShutdownGracefully()
    {
        IsShuttingDown = true;

        try
        {
            _ipcCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation race during exit
        }

        DesktopAppContext.Instance.Dispose();
        SingleInstanceCoordinator.Release();
        _desktop?.Shutdown();
    }

    private static WindowIcon CreateAppIcon() =>
        LoadWindowIcon("avares://Pankin.Desktop/Assets/pankin-logo.png");

    private static WindowIcon LoadWindowIcon(string assetUri, WindowIcon? fallback = null)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(assetUri));
            return new WindowIcon(stream);
        }
        catch
        {
            return fallback ?? CreateFallbackAppIcon();
        }
    }

    private static WindowIcon CreateFallbackAppIcon()
    {
        var pixelSize = new PixelSize(32, 32);
        var dpi = new Vector(96, 96);
        var bitmap = new WriteableBitmap(pixelSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bitmap.Lock())
        {
            int[] pixels = new int[32 * 32];
            for (int y = 0; y < 32; y++)
            {
                for (int x = 0; x < 32; x++)
                {
                    bool inCircle = (x - 16) * (x - 16) + (y - 16) * (y - 16) <= 14 * 14;
                    if (inCircle)
                    {
                        int color = unchecked((int)0xFFE5881E); // Blue badge background

                        bool isStem = x >= 10 && x <= 13 && y >= 8 && y <= 24;
                        bool isTop = x >= 13 && x <= 20 && y >= 8 && y <= 11;
                        bool isMid = x >= 13 && x <= 20 && y >= 14 && y <= 17;
                        bool isLoopRight = x >= 18 && x <= 21 && y >= 11 && y <= 14;

                        if (isStem || isTop || isMid || isLoopRight)
                        {
                            color = unchecked((int)0xFFFFFFFF); // White P letter
                        }

                        pixels[y * 32 + x] = color;
                    }
                    else
                    {
                        pixels[y * 32 + x] = 0; // Transparent
                    }
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        }
        return new WindowIcon(bitmap);
    }
}
