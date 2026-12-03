using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Dispatching;
using VirtualKey = Windows.System.VirtualKey;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;
using LinxLauncher.Services;
using LinxLauncher.Views;
using LinxLauncher.Controls;
using Windows.Graphics;

namespace LinxLauncher;

public sealed partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }
    internal LinxLauncher.Controls.SeedMapWorkbench? CurrentSeedMap => (ContentFrame.Content as SeedMapPage)?.Workbench;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT Reserved;
        public POINT MaxSize;
        public POINT MaxPosition;
        public POINT MinTrackSize;
        public POINT MaxTrackSize;
    }

    private delegate IntPtr WindowSubclassProc(
        IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr subclassId, UIntPtr referenceData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hwnd, WindowSubclassProc callback, UIntPtr subclassId, UIntPtr referenceData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, WindowSubclassProc callback, UIntPtr subclassId);

    [System.Runtime.InteropServices.DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private bool _sized;
    private const double MinimumClientWidth = 560;
    private const double MinimumClientHeight = 640;
    private const uint WmGetMinMaxInfo = 0x0024;
    private static readonly UIntPtr WindowSubclassId = new(1);
    private readonly WindowSubclassProc _windowSubclassProc;
    private readonly IntPtr _mainHwnd;
    private FeatureCard? _hoveredCard;
    private DispatcherQueueTimer? _cardMouseTimer;
    private XamlRoot? _sizeRoot;
    private bool _updatingMinimumSize;
    private int _minimumWindowWidth;
    private int _minimumWindowHeight;

    private double WindowScale()
    {
        if (Content?.XamlRoot is { RasterizationScale: > 0 } root)
            return root.RasterizationScale;
        uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void ApplyWindowMinimumSize()
    {
        if (_updatingMinimumSize || AppWindow.Presenter is not OverlappedPresenter presenter ||
            presenter.State == OverlappedPresenterState.Minimized) return;

        var (width, height) = GetMinimumWindowSize();
        _minimumWindowWidth = width;
        _minimumWindowHeight = height;

        _updatingMinimumSize = true;
        try
        {
            if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
            if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
        }
        finally { _updatingMinimumSize = false; }
    }

    private (int Width, int Height) GetMinimumWindowSize()
    {
        double scale = WindowScale();
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int frameWidth = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        int frameHeight = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        // Presenter 限制整个窗口的物理像素尺寸；逻辑客户区下限需计入缩放及非客户区。
        // 小屏/高缩放时，以工作区为限，保证窗口仍能放进屏幕。
        int width = Math.Min((int)Math.Ceiling(MinimumClientWidth * scale) + frameWidth, Math.Max(1, area.Width - 40));
        int height = Math.Min((int)Math.Ceiling(MinimumClientHeight * scale) + frameHeight, Math.Max(1, area.Height - 40));
        return (width, height);
    }

    // 卡片之间共用一个检查。直接跳出窗口时，WinUI 偶尔仍报告上次的卡内坐标。
    internal void TrackCardMouse(FeatureCard card)
    {
        if (_hoveredCard == card) return;
        _hoveredCard?.WindowMouseLeft();
        _hoveredCard = card;
        if (_cardMouseTimer is null)
        {
            _cardMouseTimer = DispatcherQueue.CreateTimer();
            _cardMouseTimer.Interval = TimeSpan.FromMilliseconds(80);
            _cardMouseTimer.Tick += CheckCardMouse;
        }
        _cardMouseTimer.Start();
    }

    private void CheckCardMouse(DispatcherQueueTimer sender, object args)
    {
        if (_hoveredCard is not { } card || !GetCursorPos(out var point)) return;
        var hit = WindowFromPoint(point);
        if (hit != _mainHwnd && !IsChild(_mainHwnd, hit))
        {
            card.WindowMouseLeft();
            return;
        }
        if (card.XamlRoot is { } root && ScreenToClient(_mainHwnd, ref point))
        {
            double scale = root.RasterizationScale;
            var local = root.Content.TransformToVisual(card).TransformPoint(new Windows.Foundation.Point(point.X / scale, point.Y / scale));
            if (local.X < 0 || local.Y < 0 || local.X >= card.ActualWidth || local.Y >= card.ActualHeight)
                card.WindowMouseLeft();
        }
    }

    internal void ForgetCardMouse(FeatureCard card)
    {
        if (_hoveredCard != card) return;
        _hoveredCard = null;
        _cardMouseTimer?.Stop();
    }

    private IntPtr WindowSubclassProcHandler(
        IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr subclassId, UIntPtr referenceData)
    {
        if (message == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var (width, height) = _minimumWindowWidth > 0 && _minimumWindowHeight > 0
                ? (_minimumWindowWidth, _minimumWindowHeight)
                : GetMinimumWindowSize();
            info.MinTrackSize.X = width;
            info.MinTrackSize.Y = height;
            System.Runtime.InteropServices.Marshal.StructureToPtr(info, lParam, false);
        }

        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void SizeRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        ApplyWindowMinimumSize();
        SyncTitleBarHeight();
        QueueTitleBarLayout();
    }

    private void Window_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidPresenterChange) ApplyWindowMinimumSize();
        if (args.DidSizeChange || args.DidPresenterChange || args.DidPositionChange) QueueTitleBarLayout();
    }

    /// <summary>
    /// 客户区宽度刚好放下概览页的六个卡片：48 图标栏 + 左右各 40 内边距 + 3×232 卡片 + 2×8 间距 = 840，
    /// 再留 ~20 余量给滚动条和取整。高度 780。
    /// ResizeClient 收物理像素，按 DPI 放大；再按显示器工作区夹一次，小屏也不会超出。
    /// </summary>
    private void ApplyWindowSize()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        // 缩放必须取 XamlRoot 的 RasterizationScale：窗口刚创建时 GetDpiForWindow 可能还是 96，
        // 拿它算会把 860 DIP 当成 860 物理像素，125% 屏上窗口就窄了一圈，右边那列卡片被裁。
        double scale = WindowScale();
        ApplyWindowMinimumSize();

        int wantW = (int)Math.Round((_newTitleBarActive == true ? 1100 : 860) * scale);
        int wantH = (int)Math.Round(780 * scale);

        Log.Info($"窗口尺寸 scale={scale} dpi={GetDpiForWindow(hwnd)} root={(Content?.XamlRoot is not null)} → {wantW}x{wantH}");

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int frameWidth = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        int frameHeight = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        int w = Math.Min(wantW, Math.Max(1, area.Width - 40 - frameWidth));
        int h = Math.Min(wantH, Math.Max(1, area.Height - 40 - frameHeight));

        AppWindow.ResizeClient(new SizeInt32(w, h));
        AppWindow.Move(new PointInt32(
            area.X + (area.Width - AppWindow.Size.Width) / 2,
            area.Y + (area.Height - AppWindow.Size.Height) / 2));

        SyncTitleBarHeight();

        GetClientRect(hwnd, out var rc);
        Log.Info($"ResizeClient({w}x{h}) → 实际客户区 {rc.Right - rc.Left}x{rc.Bottom - rc.Top}");
    }


    /// <summary>
    /// 把内容延伸到标题栏：材料（云母 / 亚克力）才能一路铺到窗口最顶上，
    /// 不再有「系统标题栏一块实色 + 下面一块材质」的接缝。
    /// TitleBarStrip 就是拖拽区，按钮由系统按 AppWindowTitleBar 的配色画在它右边。
    /// 很老的系统不支持定制标题栏时直接放弃，退回系统标题栏。
    /// </summary>
    private bool? _newTitleBarActive;
    private bool _titleBarLayoutQueued;
    private readonly NavigationPaneInteraction _pane;
    private readonly CancellationTokenSource _windowLifetime = new();

    private void TitleBarLayout_SizeChanged(object sender, SizeChangedEventArgs e) => QueueTitleBarLayout();

    private void QueueTitleBarLayout()
    {
        if (_titleBarLayoutQueued || _newTitleBarActive != true || !RootGrid.IsLoaded) return;
        _titleBarLayoutQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (_newTitleBarActive != true || !RootGrid.IsLoaded || RootGrid.XamlRoot is null) return;
                SyncTitleBarHeight();
                RootGrid.UpdateLayout();
                NativeTitleBar.Title = RootGrid.ActualWidth < 760 ? "XML" : "XML Minecraft Launcher";
                double available = TitleBarSearchHost.ActualWidth;
                if (available <= 0 || RootGrid.ActualWidth <= 0) return;

                // Canvas 的定位不参与内容期望宽度，避免旧窗口尺寸留下的外边距挤掉原生标题。
                double width = Math.Min(300, Math.Max(0, available - 16));
                double origin = TitleBarSearchHost.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point()).X;
                double left = Math.Clamp((RootGrid.ActualWidth - width) / 2 - origin, 0, available - width);
                TitleBarSearchBox.Width = width;
                Canvas.SetLeft(TitleBarSearchBox, left);
                TitleBarSearchHost.UpdateLayout();
                NativeTitleBar.RecomputeDragRegions();
            }
            finally { _titleBarLayoutQueued = false; }
        })) _titleBarLayoutQueued = false;
    }

    private void SetupTitleBar()
    {
        try
        {
            bool supported = AppWindowTitleBar.IsCustomizationSupported();
            bool useNew = supported && AppState.Settings.UseNewTitleBar;
            if (_newTitleBarActive == useNew) return;
            ApplyShell(useNew);
            if (!supported)
            {
                TitleBarStrip.Visibility = NativeTitleBar.Visibility = Visibility.Collapsed;
                return;
            }

            SetTitleBar(null);
            NativeTitleBar.Visibility = useNew ? Visibility.Visible : Visibility.Collapsed;
            TitleBarStrip.Visibility = useNew ? Visibility.Collapsed : Visibility.Visible;

            ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = useNew ? TitleBarHeightOption.Tall : TitleBarHeightOption.Standard;
            SetTitleBar(useNew ? NativeTitleBar : TitleBarStrip);
            AppWindow.TitleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
            SyncTitleBarHeight();
            QueueTitleBarLayout();
        }
        catch (Exception ex)
        {
            Log.Warn("内容延伸标题栏失败：" + ex.Message);
            TitleBarStrip.Visibility = NativeTitleBar.Visibility = Visibility.Collapsed;
            try
            {
                SetTitleBar(null);
                ExtendsContentIntoTitleBar = false;
            }
            catch (Exception reset) { Log.Warn("恢复系统标题栏失败：" + reset.Message); }
            if (_newTitleBarActive != false) ApplyShell(false);
        }
    }

    /// <summary>拖拽条高度 = 系统标题栏实际高度换算成 DIP（125% 缩放下是 40 而不是 32）。</summary>
    private void SyncTitleBarHeight()
    {
        try
        {
            double scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0.1) scale = 1.0;

            if (_newTitleBarActive == true)
            {
                // 原生窗口右侧保留三个系统按钮的位置，按实际 DPI 换算每个按钮的宽度。
                double width = AppWindow.TitleBar.RightInset / (3 * scale);
                if (width >= 24 && width <= 96)
                {
                    TitleBarAccountButton.Width = width;
                    TitleBarThemeButton.Width = width;
                }
                TitleBarAccountButton.Height = NativeTitleBar.Height;
                TitleBarThemeButton.Height = NativeTitleBar.Height;
                return;
            }

            double height = AppWindow.TitleBar.Height / scale;
            if (height >= 16 && height <= 96) TitleBarStrip.Height = height;
        }
        catch { }
    }

    public MainWindow()
    {
        InitializeComponent();
        Instance = this;
        _pane = new NavigationPaneInteraction(NavView, PinPaneButton);
        var shellTips = new ShellToolTips(DispatcherQueue);
        _themeTip = shellTips.Attach(TitleBarThemeButton, "切换主题");
        shellTips.Attach(TitleBarAccountButton, "账户菜单");
        shellTips.Attach(AccountButton, "账户菜单");
        shellTips.Attach(PinPaneButton, "固定导航栏");
        shellTips.Attach(TitleBarSearchBox, "搜索页面和设置 (Ctrl+K)");
        shellTips.Attach(CompactSearchBox, "搜索页面和设置 (Ctrl+K)");
        NavView.Loaded += (_, _) =>
        {
            NavView.ApplyTemplate();
            if (NavigationPaneBackground.FindElement(NavView, "NavigationViewBackButton") is { } back)
            {
                shellTips.Attach(back, "返回 (Alt+Left)");
                AutomationProperties.SetAcceleratorKey(back, "Alt+Left");
            }
        };
        RootGrid.KeyDown += Root_KeyDown;
        RootGrid.GotFocus += (_, args) =>
        {
            if (args.OriginalSource is Control control && ContentFrame.Content is Page page && BelongsTo(control, page))
                _pageFocus = new(control);
        };
        _windowSubclassProc = WindowSubclassProcHandler;
        _mainHwnd = WindowNative.GetWindowHandle(this);
        _ = SetWindowSubclass(_mainHwnd, _windowSubclassProc, WindowSubclassId, UIntPtr.Zero);

        // 任务栏 / Alt-Tab 的图标走 WM_SETICON：AppWindow.SetIcon 只改标题栏，
        // 任务栏那个窗口按钮会一直是系统默认的白纸图标。
        WindowIcon.Apply(this);

        // 主题引擎：窗口材质（云母 / 亚克力 / 高透）、主题色、深浅模式。
        // 设置页每次改动都会调 ThemeService.Apply()，这里只负责首次应用。
        ThemeService.Initialize(this, RootGrid, NavView);
        _paneBackground = NavigationPaneBackground.Attach(NavView);
        InitializeWallpaper();
        UpdateThemeButton();

        // 标题栏：内容延伸到标题栏，材质才铺得到最顶上。
        // 以前用系统标题栏，它由系统单独画一条实色，云母 / 亚克力下会和窗口之间出现一道缝。
        SetupTitleBar();
        ThemeService.AppearanceChanged += SetupTitleBar;
        ThemeService.AppearanceChanged += UpdateThemeButton;
        ApplyWindowMinimumSize();
        RootGrid.Loaded += (_, _) =>
        {
            _sizeRoot = RootGrid.XamlRoot;
            _sizeRoot.Changed += SizeRoot_Changed;
            ApplyWindowMinimumSize();
            QueueTitleBarLayout();
        };
        AppWindow.Changed += Window_Changed;
        Closed += (_, _) =>
        {
            shellTips.DismissMouseTip();
            _hoveredCard?.WindowMouseLeft();
            _windowLifetime.Cancel();
            AppWindow.Changed -= Window_Changed;
            _ = RemoveWindowSubclass(_mainHwnd, _windowSubclassProc, WindowSubclassId);
            ThemeService.AppearanceChanged -= SetupTitleBar;
            ThemeService.AppearanceChanged -= UpdateThemeButton;
            if (_sizeRoot is not null) _sizeRoot.Changed -= SizeRoot_Changed;
        };
        // 尺寸必须等窗口真正激活后再设，否则会被 WinUI 的默认 1024×768 覆盖掉。
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                shellTips.DismissMouseTip();
                _hoveredCard?.WindowMouseLeft();
            }
            if (_sized) return;
            _sized = true;
            ApplyWindowSize();

            // 第一次算尺寸时 XamlRoot 可能还没挂上缩放比例，200ms 后按真实 DPI 再校一次
            var fix = DispatcherQueue.CreateTimer();
            fix.Interval = TimeSpan.FromMilliseconds(220);
            fix.IsRepeating = false;
            fix.Tick += (_, _) => { fix.Stop(); ApplyWindowSize(); };

            fix.Start();

            // 主题要在窗口真正激活后再刷一次：RequestedTheme 在 Activate 之前设的
            // 深浅色会被 XamlRoot 初始化时覆盖掉，表现就是「明明存的是深色，开出来还是浅色」。
            ThemeService.Apply();

            // 联网检查（公告 + 强制更新）放后台，连不上服务器不影响正常使用
            if (AppState.Settings.OnboardingDone) _ = RunStartupChecksAsync();
        };

        WardrobeService.DisplayChanged += DisplayAvatarChanged;
        AccountStore.Instance.Changed += AccountChanged;
        LinxAccountService.PrincipalChanged += AccountChanged;
        Closed += (_, _) =>
        {
            WardrobeService.DisplayChanged -= DisplayAvatarChanged;
            AccountStore.Instance.Changed -= AccountChanged;
            LinxAccountService.PrincipalChanged -= AccountChanged;
        };

        RefreshAccountUi();
        UpdateAccountLayout();

        // 上次自动更新留下的 .old 文件，能删就删
        UpdateService.CleanupOldFiles();
        NavView.PaneOpened += (_, _) =>
        {
            if (_expandOnOpen && _resources is not null) _resources.IsExpanded = true;
            _expandOnOpen = false;
        };
        NavView.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdateAccountLayout());
        NavView.DisplayModeChanged += (_, _) => UpdateAccountLayout();

        // 页面内容（卡片、列表项）是布局阶段才生成的，所以导航后补刷两次：
        // 一次 Low 优先级排队，一次 350ms 后兜底，否则模板里的文字会漏掉。
        var fontTimer = DispatcherQueue.CreateTimer();
        fontTimer.Interval = TimeSpan.FromMilliseconds(350);
        fontTimer.IsRepeating = false;
        fontTimer.Tick += (_, _) => FontService.RefreshAll();
        ContentFrame.Navigating += (_, args) =>
        {
            if (args.NavigationMode == NavigationMode.New && ContentFrame.Content is Page)
                _pendingSource = CaptureSource();
        };
        ContentFrame.Navigated += (_, args) =>
        {
            if (args.NavigationMode == NavigationMode.New && _pendingSource is { } source) _sources.Push(source);
            _pendingSource = null;
            _parameter = args.Parameter;
            var page = (Page)args.Content;
            ApplySettingsCategory(page, args.Parameter as string);
            SelectNavItem(CurrentLeaf());
            UpdateBackButton();
            if (args.NavigationMode == NavigationMode.Back && _sources.TryPop(out var previous))
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => RestoreSource(page, previous));
            FontService.RefreshAll();
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                FontService.RefreshAll);

            // 窗口内复用补刷计时器，快速切页时只为当前页面保留最后一次补刷。
            fontTimer.Stop();
            fontTimer.Start();
        };
        ContentFrame.NavigationFailed += (_, e) => Log.Fatal("Frame", e.Exception);
        ContentFrame.Navigate(typeof(OverviewPage));

        // 首次启动：直接把向导盖在页面上（不进任何页面），
        // 等这一帧布局完再铺，否则遮罩会在窗口第一次绘制时闪一下。
        if (!AppState.Settings.OnboardingDone)
        {
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => ShowOnboarding());
        }

        // 关窗时清掉托盘图标，别在通知区留一个点不动的幽灵
        Closed += (_, _) =>
        {
            fontTimer.Stop();
            TrayService.Dispose();
            SeedMapWindow.Current?.Close();
        };
    }

    // 一个目录同时提供叶项、搜索与正反向路由。没有可用页面的类型暂不登记。
    private sealed record Route(string Tag, string Label, Type Page, string? Glyph = null,
        bool Resource = false, string? Leaf = null, string? Argument = null, string Terms = "");

    private static readonly Route[] Routes =
    [
        new("overview", "概览", typeof(OverviewPage), "\uE80F", Terms: "首页 home"),
        new("resource-library", "资源库概览", typeof(ResourceLibraryPage), "\uE8F1", true, Terms: "资源中心 资源下载"),
        new("versions", "版本库", typeof(VersionsPage), "\uE8B7", true, Terms: "资源库 获取版本 安装 下载版本"),
        new("mods", "Mod 下载", typeof(ModsPage), "\uEA86", true, Argument: "mods", Terms: "模组 资源库"),
        new("shaders", "光影包", typeof(ModsPage), "\uE706", true, Argument: "shaders"),
        new("resourcepacks", "资源包", typeof(ModsPage), "\uE8B9", true, Argument: "resourcepacks"),
        new("modpacks", "整合包", typeof(ModsPage), "\uE7B8", true, Argument: "modpacks"),
        new("datapacks", "数据包", typeof(ModsPage), "\uE943", true, Argument: "datapacks"),
        new("maps", "地图", typeof(ModsPage), "\uE707", true, Argument: "maps"),
        new("worlds", "本地世界", typeof(LocalWorldsPage), "\uE909"),
        new("screenshots", "截图", typeof(ScreenshotsPage), "\uE91B"),
        new("history", "游玩记录", typeof(PlayHistoryPage), "\uE81C"),
        new("servers", "游戏服务器", typeof(ServersPage), "\uE968"),
        new("downloads", "下载管理", typeof(DownloadsPage), "\uE896", Terms: "任务 历史"),
        new("relay", "联机", typeof(RelayPage), "\uE704", Terms: "房间"),
        new("community", "社区", typeof(CommunityPage), "\uE8BD"),
        new("tools", "工具箱", typeof(ToolsPage), "\uE90F"),
        new("cloud", "云存档", typeof(CloudSavesPage), "\uE753"),
        new("settings", "设置", typeof(SettingsPage), "\uE713"),
        new("installed", "已安装实例", typeof(VersionsPage), Leaf: "versions", Argument: "installed", Terms: "我的实例 已安装版本"),
        new("seedmap", "种子地图", typeof(SeedMapPage), Leaf: "tools"),
        new("projection", "3D 投影预览", typeof(ProjectionPage), Leaf: "tools", Terms: "结构"),
        new("accounts", "游戏账户", typeof(AccountsPage), Terms: "角色 游戏账号 Microsoft 离线"),
        new("skins", "游戏皮肤", typeof(AccountsPage), Argument: "", Terms: "外观 skin"),
        new("xml-account", "XML 账户", typeof(SettingsPage), Leaf: "settings", Argument: "xml-account", Terms: "云账号 登录 注册"),
        new("appearance", "外观设置", typeof(SettingsPage), Leaf: "settings", Argument: "appearance", Terms: "新版布局 主题 标题栏 导航 字体"),
        new("general", "常规设置", typeof(SettingsPage), Leaf: "settings", Argument: "general", Terms: "游戏目录 Java 内存 Minecraft 启动后 在启动器窗口内游玩 内嵌 嵌入 后台等待 退出启动器 独立窗口"),
        new("advanced", "高级设置", typeof(SettingsPage), Leaf: "settings", Argument: "advanced"),
    ];

    private readonly Dictionary<string, NavigationViewItem> _items = new();
    private NavigationViewItem? _resources;
    private bool _expandOnOpen;
    private object? _parameter;
    private PageBreadcrumb? _breadcrumb;
    private WeakReference<Control>? _pageFocus;
    private sealed record ReturnPoint(WeakReference<Control>? Focus, string? Name, string? SettingsCategory,
        ResourceLibraryPage.CardPosition? LibraryPosition);

    private static bool BelongsTo(DependencyObject? node, Page page)
    {
        for (; node != null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, page)) return true;
        return false;
    }
    private readonly Stack<ReturnPoint> _sources = new();
    private ReturnPoint? _pendingSource;

    private void ApplyShell(bool modern)
    {
        string? focusedTag = null;
        bool avatarFocused = false;
        if (RootGrid.XamlRoot is { } root)
        {
            var focus = FocusManager.GetFocusedElement(root);
            avatarFocused = Equals(focus, AccountButton) || Equals(focus, TitleBarAccountButton);
            focusedTag = (focus as NavigationViewItem)?.Tag as string;
        }
        _newTitleBarActive = modern;
        AccountHost.Visibility = modern ? Visibility.Collapsed : Visibility.Visible;
        _pane.SetMode(modern);
        NavView.MenuItems.Clear();
        NavView.FooterMenuItems.Clear();
        _items.Clear();
        _resources = modern ? new NavigationViewItem
        {
            Content = "资源库", Tag = "resources", SelectsOnInvoked = false, Icon = new SymbolIcon(Symbol.Library)
        } : null;
        foreach (var route in Routes.Where(entry => entry.Glyph is not null))
        {
            var item = new NavigationViewItem { Content = route.Label, Tag = route.Tag, Icon = new FontIcon { Glyph = route.Glyph } };
            _items.Add(route.Tag, item);
            if (route.Resource && _resources is not null)
            {
                if (_resources.MenuItems.Count == 0) NavView.MenuItems.Add(_resources);
                _resources.MenuItems.Add(item);
            }
            else if (route.Tag == "settings") NavView.FooterMenuItems.Add(item);
            else NavView.MenuItems.Add(item);
        }
        SelectNavItem(CurrentLeaf());
        if (avatarFocused || focusedTag is not null)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (avatarFocused) (modern ? TitleBarAccountButton : AccountButton).Focus(FocusState.Programmatic);
                else (GetNavItemAnchor(focusedTag!) as Control)?.Focus(FocusState.Programmatic);
            });
    }

    private string? CurrentLeaf()
    {
        var pageType = ContentFrame.CurrentSourcePageType;
        var argument = _parameter is ResourcePageTarget resource && pageType == typeof(ModsPage) ? resource.Route : _parameter;
        var route = Routes.FirstOrDefault(entry => entry.Page == pageType && Equals(entry.Argument, argument))
            ?? Routes.FirstOrDefault(entry => entry.Page == pageType);
        return route?.Leaf ?? route?.Tag;
    }

    public static bool IsRouteAvailable(string tag) => Routes.Any(route => route.Tag == tag);

    public void NavigateTo(string tag, object? parameter = null)
    {
        var route = Routes.FirstOrDefault(entry => entry.Tag == tag);
        if (route is null) return;
        if (route.Page == typeof(VersionsPage) && parameter is Guid versionInstanceId)
            parameter = versionInstanceId.ToString("D");
        parameter ??= route.Argument;
        if (ContentFrame.CurrentSourcePageType == route.Page)
        {
            if (ContentFrame.Content is AccountsPage accounts)
            {
                if (tag == "skins") accounts.ShowSkin(parameter as string);
                else accounts.ShowAccounts();
                return;
            }
            // 同类资源或设置换参数时也要经过 Frame，返回栈保留原入口。
            if (Equals(parameter, _parameter) && (route.Page != typeof(SettingsPage) ||
                parameter is null || SettingsCategory(ContentFrame.Content as Page) == parameter as string))
            {
                if (ContentFrame.Content is VersionsPage versions) versions.ReselectRoute(parameter);
                SelectNavItem(CurrentLeaf());
                return;
            }
        }
        if (tag == "tools" && CurrentLeaf() == "tools" && ContentFrame.BackStack.LastOrDefault()?.SourcePageType == route.Page)
        {
            ContentFrame.GoBack();
            return;
        }
        NavigationTransitionInfo transition = WindowAppearance.NavigateWithMotion
            ? new EntranceNavigationTransitionInfo() : new SuppressNavigationTransitionInfo();
        try { ContentFrame.Navigate(route.Page, parameter, transition); }
        catch (Exception ex) { Log.Fatal("Navigate", ex); }
    }

    // SettingsPage 的原生分类选择器拥有子 Frame；沿用它自己的 SelectionChanged、缓存和页面生命周期。
    private static readonly string[] SettingsCategories = ["general", "appearance", "xml-account", "advanced"];
    private static NavigationView? CategoryNavigation(Page? page) => page is SettingsPage
        ? page.FindName("CategoryNavigation") as NavigationView : null;
    private static string? SettingsCategory(Page? page)
    {
        var category = CategoryNavigation(page);
        int index = category?.SelectedItem is { } item ? category.MenuItems.IndexOf(item) : -1;
        return index >= 0 && index < SettingsCategories.Length ? SettingsCategories[index] : null;
    }

    private void ApplySettingsCategory(Page page, string? key)
    {
        int index = Array.IndexOf(SettingsCategories, key);
        if (index < 0 || CategoryNavigation(page) is not { } category) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(ContentFrame.Content, page) && Equals(_parameter, key)) category.SelectedItem = category.MenuItems[index];
        });
    }

    private ReturnPoint CaptureSource()
    {
        Control? focus = RootGrid.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        if (focus is MenuFlyoutItem || focus == TitleBarAccountButton || focus == AccountButton)
            focus = _newTitleBarActive == true ? TitleBarAccountButton : AccountButton;
        else if (ContentFrame.Content is Page page && !BelongsTo(focus, page) && _pageFocus?.TryGetTarget(out var previous) == true && BelongsTo(previous, page))
            focus = previous;
        var position = (ContentFrame.Content as ResourceLibraryPage)?.CapturePosition(focus);
        return new(focus is null ? null : new(focus), focus?.Name, SettingsCategory(ContentFrame.Content as Page), position);
    }

    private void RestoreSource(Page page, ReturnPoint source)
    {
        if (!ReferenceEquals(ContentFrame.Content, page)) return;
        if (page is ResourceLibraryPage library && source.LibraryPosition is { } position && library.RestorePosition(position)) return;
        if (page is VersionsPage versions && versions.RestoresVisitFocus()) return;
        if (source.SettingsCategory is { } key && CategoryNavigation(page) is { } category)
            category.SelectedItem = category.MenuItems[Array.IndexOf(SettingsCategories, key)];
        if (source.Focus?.TryGetTarget(out var focus) == true && focus.IsLoaded && focus.Visibility == Visibility.Visible &&
            focus is not NavigationViewItem && focus.Focus(FocusState.Programmatic)) return;
        if (!string.IsNullOrEmpty(source.Name) && page.FindName(source.Name) is Control { IsLoaded: true, IsEnabled: true } named && named.Focus(FocusState.Programmatic)) return;
        if (RootGrid.XamlRoot is { } root && BelongsTo(FocusManager.GetFocusedElement(root) as DependencyObject, page)) return;
        if (NavView.SelectedItem is NavigationViewItem { IsLoaded: true } item && item.Focus(FocusState.Programmatic)) return;
        (FocusManager.FindFirstFocusableElement(page) as Control)?.Focus(FocusState.Programmatic);
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem { Tag: string tag } && tag != "resources") NavigateTo(tag);
    }

    private void SelectNavItem(string? tag)
    {
        NavigationViewItem? item = tag is not null ? _items.GetValueOrDefault(tag) : null;
        bool nested = item is not null && _resources?.MenuItems.Contains(item) == true;
        _expandOnOpen = nested && !NavView.IsPaneOpen;
        if (nested && NavView.IsPaneOpen) _resources!.IsExpanded = true;
        NavView.SelectedItem = item;
    }

    private void PinPane_Click(object sender, RoutedEventArgs args) => _pane.Pin();

    internal void BreadcrumbChanged(PageBreadcrumb breadcrumb)
    {
        if (breadcrumb.IsLoaded && ReferenceEquals(breadcrumb.TryGetOwner(), ContentFrame.Content)) _breadcrumb = breadcrumb;
        else if (_breadcrumb == breadcrumb) _breadcrumb = null;
        UpdateBackButton();
    }

    private bool HasDetailParent => _breadcrumb is { CanReturn: true } && ReferenceEquals(_breadcrumb.TryGetOwner(), ContentFrame.Content);
    private void UpdateBackButton() => NavView.IsBackEnabled = HasDetailParent || ContentFrame.CanGoBack;

    private MenuFlyout? _accountMenu;

    private bool CloseShellPopup()
    {
        if (CompactSearchBox.IsSuggestionListOpen) CompactSearchBox.IsSuggestionListOpen = false;
        else if (TitleBarSearchBox.IsSuggestionListOpen) TitleBarSearchBox.IsSuggestionListOpen = false;
        else if (CompactSearchFlyout.IsOpen) CompactSearchFlyout.Hide();
        else if (_accountMenu?.IsOpen == true) _accountMenu.Hide();
        else return false;
        return true;
    }

    private bool GoBack()
    {
        if (CloseShellPopup()) return true;
        if (RootGrid.XamlRoot is null || _pane.HasPopup(RootGrid.XamlRoot)) return false;
        _pane.DismissTemporary();
        try
        {
            if (HasDetailParent && ContentFrame.Content is not SeedMapPage) _breadcrumb!.ReturnToParent();
            else if (ContentFrame.CanGoBack)
            {
                ContentFrame.GoBack();
                if (ContentFrame.Content is VersionsPage versions) versions.FocusAfterShellBack();
            }
            else if (HasDetailParent) _breadcrumb!.ReturnToParent();
            else return false;
            return true;
        }
        catch (Exception ex) { Log.Warn("导航返回失败：" + ex.Message); return false; }
    }

    private void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => GoBack();
    private void BackShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = GoBack();

    private void Root_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || args.Handled) return;
        if (CloseShellPopup()) { args.Handled = true; return; }
        if (!_pane.HasPopup(RootGrid.XamlRoot)) args.Handled = _pane.DismissTemporary() || GoBack();
    }

    private void SearchShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_pane.HasPopup(RootGrid.XamlRoot)) return;
        args.Handled = true;
        if (_newTitleBarActive == true) TitleBarSearchBox.Focus(FocusState.Keyboard);
        else CompactSearchFlyout.ShowAt(_items["overview"]);
    }

    private void CompactSearch_Opened(object sender, object args) => CompactSearchBox.Focus(FocusState.Keyboard);

    private static IEnumerable<Route> SearchRoutes(string text)
    {
        string query = text.Trim();
        return Routes.Where(route => (route.Label + " " + route.Terms + " " + route.Tag).Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void ShellSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        UiList.Fill(sender, SearchRoutes(sender.Text).Select(route => route.Label));
        sender.IsSuggestionListOpen = sender.Items.Count > 0;
    }

    private void ShellSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.QueryText) && args.ChosenSuggestion is null) return;
        var route = Routes.FirstOrDefault(entry => entry.Label == (args.ChosenSuggestion as string ?? args.QueryText.Trim()))
            ?? SearchRoutes(args.QueryText).FirstOrDefault();
        if (route is null) { Toast("没有找到匹配的页面或设置。"); return; }
        if (sender == CompactSearchBox) CompactSearchFlyout.Hide();
        sender.IsSuggestionListOpen = false;
        sender.Text = string.Empty;
        OpenCommand(route.Tag);
    }

    private void OpenCommand(string tag)
    {
        NavigateTo(tag);
        if (ContentFrame.Content is not Page page) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(ContentFrame.Content, page) || !page.IsLoaded) return;
            var target = CategoryNavigation(page)?.SelectedItem as Control ?? FocusManager.FindFirstFocusableElement(page) as Control;
            target?.Focus(FocusState.Programmatic);
        });
    }

    private readonly ToolTip _themeTip;

    private void UpdateThemeButton()
    {
        if (TitleBarThemeIcon is null || TitleBarThemeButton is null) return;

        bool dark = ThemeService.IsDark;
        TitleBarThemeIcon.Glyph = dark ? "\uE708" : "\uE706";
        string target = dark ? "浅色" : "深色";
        _themeTip.Content = $"切换到{target}主题";
        AutomationProperties.SetName(TitleBarThemeButton, $"切换到{target}主题");
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        AppState.Settings.ThemeMode = ThemeService.IsDark ? "Light" : "Dark";
        SettingsService.Save();
        ThemeService.Apply();
    }

    // ================= 新手向导 =================

    private OnboardingFlow? _wizard;

    /// <summary>
    /// 打开新手向导。首次启动自动调用，设置页里的「重新观看」也走这里。
    /// 向导自己不动手画对话框：每一步是 WinUI 的 ContentDialog，
    /// 页面介绍是 TeachingTip 气泡，所以和其它对话框、系统弹窗观感一致。
    /// </summary>
    public void ShowOnboarding(bool fromSettings = false)
    {
        if (_wizard is not null) return;

        _wizard = new OnboardingFlow(this);
        Log.Info(fromSettings ? "从设置页重新打开新手向导" : "首次启动，打开新手向导");
        _ = RunOnboardingAsync();
    }

    private async Task RunOnboardingAsync()
    {
        try
        {
            await _wizard!.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Onboarding", ex);
        }
        finally
        {
            // 走完 / 跳过都算完成，下次启动不再弹
            AppState.Settings.OnboardingDone = true;
            SettingsService.Save();

            _wizard = null;
            RefreshAccountUi();

            // 向导期间不弹公告/更新（对话框会被压在后面），结束后补跑一次
            _ = RunStartupChecksAsync();
        }
    }

    /// <summary>TeachingTip 这类浮层需要挂在窗口根节点上，向导结束后再摘掉。</summary>
    public void AddTransientLayer(FrameworkElement element) => RootGrid.Children.Add(element);

    public void RemoveTransientLayer(FrameworkElement element) => RootGrid.Children.Remove(element);

    /// <summary>巡览与键盘定位都使用真实叶项；嵌套项在定位前打开所属面板和分组。</summary>
    public FrameworkElement? GetNavItemAnchor(string tag)
    {
        if (tag == "resources") return _resources ?? _items.GetValueOrDefault("resource-library");
        var route = Routes.FirstOrDefault(entry => entry.Tag == tag);
        if (route?.Page == typeof(AccountsPage)) return _newTitleBarActive == true ? TitleBarAccountButton : AccountButton;
        if (route is null || !_items.TryGetValue(route.Leaf ?? tag, out var item)) return null;
        if (_resources?.MenuItems.Contains(item) == true)
        {
            NavView.IsPaneOpen = true;
            _resources.IsExpanded = true;
            NavView.UpdateLayout();
        }
        return item;
    }

    // ================= 服务器：公告 / 强制更新 =================

    private bool _startupChecked;

    /// <summary>
    /// 启动检查。顺序很重要：
    /// 1) 先读本地 update-state.json —— 上次已经知道"必须更新"的话，
    ///    这次就算断网也要拦住（防止拔网线逃避强制更新）；
    /// 2) 再联网查一次，拿到最新状态；
    /// 3) 都不需要更新，才去拉公告。
    /// </summary>
    private async Task RunStartupChecksAsync()
    {
        // 本地开发也跳过旧的强制更新缓存，保留缓存文件供正常模式继续使用。
        if (_startupChecked || RemoteService.IsLocalDevelopment) return;
        _startupChecked = true;

        try
        {
            await RunStartupChecksCoreAsync();
        }
        catch (Exception ex)
        {
            // 这条曾经的坑：从 Activated 里 _ = 丢出去的 Task，异常没人接，
            // 于是「更新对话框没弹出来」在日志里连个影都没有。现在至少留痕。
            Log.Error("StartupChecks", ex);
        }
    }

    /// <summary>等窗口的 XamlRoot 就绪再弹对话框，否则 ShowAsync 会直接抛。</summary>
    private async Task<bool> WaitForXamlRootAsync(int timeoutMs = 5000)
    {
        var waited = 0;
        while (Content?.XamlRoot is null && waited < timeoutMs)
        {
            await Task.Delay(100);
            waited += 100;
        }
        return Content?.XamlRoot is not null;
    }

    private async Task RunStartupChecksCoreAsync()
    {
        var cached = RemoteService.LoadState();
        var online = await RemoteService.CheckUpdateAsync();
        var info = online ?? cached;

        if (info is not null && info.Mandatory && RemoteService.IsNewer(info.Latest, RemoteService.ClientVersion))
        {
            if (!await WaitForXamlRootAsync())
            {
                Log.Warn("窗口还没就绪，这次不弹强制更新提示");
                return;
            }
            await ShowForcedUpdateAsync(info, offline: online is null);
            return;
        }

        // 非强制更新也要提示 —— 以前这条分支是漏的，服务器发了可选版本，
        // 客户端启动什么都不弹，等于白发布。同一版本只提醒一次。
        if (info is not null
            && RemoteService.IsNewer(info.Latest, RemoteService.ClientVersion)
            && !RemoteService.HasPrompted(info.Latest))
        {
            Log.Info($"发现新版本 {info.Latest}（当前 {RemoteService.ClientVersion}），弹出更新提示");
            if (!await WaitForXamlRootAsync())
            {
                Log.Warn("窗口还没就绪，这次不弹更新提示");
                return;
            }
            await ShowOptionalUpdateAsync(info);

            // 两个 ContentDialog 不能同时开，隔一下再弹公告
            await Task.Delay(250);
        }

        AppState.Announcement = await RemoteService.GetAnnouncementAsync();

        var ann = AppState.Announcement;
        if (ann is not null &&
            (!string.IsNullOrWhiteSpace(ann.Title) || !string.IsNullOrWhiteSpace(ann.Content)))
        {
            await ShowAnnouncementAsync(ann);
        }
    }

    /// <summary>
    /// 可选更新（非强制）：给用户一个「立即更新 / 稍后再说」的选择。
    /// 不更新也能继续用启动器，只是每次有新版本才提示一次。
    /// </summary>
    private async Task ShowOptionalUpdateAsync(UpdateInfo info)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 430 };

        panel.Children.Add(new TextBlock
        {
            Text = $"发现新版本 {info.Latest}（当前 {RemoteService.ClientVersion}）。",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        });

        if (!string.IsNullOrWhiteSpace(info.Changelog))
        {
            panel.Children.Add(new TextBlock
            {
                Text = info.Changelog,
                FontSize = 13,
                LineHeight = 21,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("SecondaryTextBrush")
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = "这次不是强制更新，不更新也能继续用。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("SecondaryTextBrush")
        });

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "有新版本",
            Content = panel,
            PrimaryButtonText = "立即更新",
            CloseButtonText = "稍后再说",
            DefaultButton = ContentDialogButton.Close
        };
        FontService.ApplyToDialog(dialog);

        // 无论用户选哪个，这个版本都算"已提示"，避免每次启动都弹
        RemoteService.MarkPrompted(info.Latest);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (await DownloadAndInstallAsync(info))
        {
            Application.Current.Exit();
            return;
        }

        OpenDownloadPage(info.DownloadUrl);
        Toast("下载失败，已打开下载页，装好后重新打开启动器即可");
    }

    /// <summary>
    /// 服务器公告：每次启动弹一次，不占主界面布局。
    /// 「重要」级别的公告用红色提示行，普通公告只做标题 + 正文。
    /// </summary>
    private async Task ShowAnnouncementAsync(Announcement ann)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };

        if (!string.IsNullOrWhiteSpace(ann.Content))
        {
            panel.Children.Add(new TextBlock
            {
                Text = ann.Content,
                FontSize = 13.5,
                LineHeight = 21,
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (string.Equals(ann.Level, "critical", StringComparison.OrdinalIgnoreCase))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "这是一条重要公告，请留意。",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("NoticeTextBrush")
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = string.IsNullOrWhiteSpace(ann.Title) ? "公告" : ann.Title,
            Content = panel,
            PrimaryButtonText = "知道了",
            DefaultButton = ContentDialogButton.Primary
        };
        FontService.ApplyToDialog(dialog);

        await dialog.ShowAsync();
    }

    /// <summary>
    /// 强制更新对话框：没有"取消"，Esc 和点击空白都关不掉。
    /// 只有「立即更新」（在线）或「重试」（离线）两个出口。
    /// </summary>
    private async Task ShowForcedUpdateAsync(UpdateInfo info, bool offline)
    {
        while (true)
        {
            var panel = new StackPanel { Spacing = 10, MinWidth = 430 };

            panel.Children.Add(new TextBlock
            {
                Text = offline
                    ? "检测到必须完成的更新，但现在连不上服务器。"
                    : $"发现新版本 {info.Latest}（当前 {RemoteService.ClientVersion}）。",
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap
            });

            if (!string.IsNullOrWhiteSpace(info.Changelog))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = info.Changelog,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeService.Brush("SecondaryTextBrush")
                });
            }

            panel.Children.Add(new TextBlock
            {
                Text = offline
                    ? "请连上网络后点「重试」。这个提示会一直保留，断网也不会绕过。"
                    : "这一版必须更新后才能继续使用启动器。",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("NoticeTextBrush")
            });

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "需要更新",
                Content = panel,
                PrimaryButtonText = offline ? "重试" : "立即更新"
            };
            FontService.ApplyToDialog(dialog);

            // 强制更新：不允许用 Esc / 点空白关掉
            dialog.Closing += (_, e) =>
            {
                if (e.Result == ContentDialogResult.None) e.Cancel = true;
            };

            var result = await dialog.ShowAsync();

            if (result == ContentDialogResult.Primary && !offline)
            {
                // 直接把安装包下下来并拉起安装程序；下不动才退回"打开下载页"
                if (await DownloadAndInstallAsync(info))
                {
                    Application.Current.Exit();
                    return;
                }

                OpenDownloadPage(info.DownloadUrl);
                Toast("下载失败，已打开下载页，装好后重新打开启动器即可");
                continue;
            }

            // 「重试」或「重新检查」：再问一次服务器
            var retry = await RemoteService.CheckUpdateAsync();

            if (retry is not null && retry.Mandatory && RemoteService.IsNewer(retry.Latest, RemoteService.ClientVersion))
            {
                info = retry;
                offline = false;
                continue;
            }

            if (retry is null)
            {
                // 还是连不上：保持拦截，让用户继续重试
                continue;
            }

            // 服务器说不用强制更新了
            Toast("已经是最新版本了");
            return;
        }
    }

    /// <summary>
    /// 下载新版本并在退出后自动替换自己。
    /// 成功返回 true —— 调用方负责把程序退掉，替换脚本这时候已经在等了。
    /// </summary>
    private async Task<bool> DownloadAndInstallAsync(UpdateInfo info)
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Width = 400, IsIndeterminate = true };
        var head = new TextBlock
        {
            Text = $"正在下载 {info.Latest}…",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        };
        var detail = new TextBlock
        {
            Text = "正在连接服务器…",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.Brush("SecondaryTextBrush")
        };

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "正在更新",
            Content = new StackPanel { Spacing = 12, Children = { head, bar, detail } }
        };
        FontService.ApplyToDialog(dialog);
        bool finished = false;
        dialog.Closing += (_, e) => e.Cancel = !finished;

        _ = dialog.ShowAsync();

        try
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                if (p.Total > 0)
                {
                    bar.IsIndeterminate = false;
                    bar.Value = Math.Min(100, p.Done * 100.0 / p.Total);
                    var speed = p.BytesPerSecond > 0 ? " · " + FormatSpeed(p.BytesPerSecond) : "";
                    detail.Text = $"{GameInstaller.FormatSize(p.Done)} / {GameInstaller.FormatSize(p.Total)}{speed}";
                }
                else
                {
                    bar.IsIndeterminate = true;
                    detail.Text = GameInstaller.FormatSize(p.Done);
                }
            });

            var file = await UpdateService.DownloadAsync(info, progress, default);

            detail.Text = "正在校验文件…";
            var problem = UpdateService.Verify(file, info);
            if (problem is not null)
            {
                finished = true;
                try { dialog.Hide(); } catch { }
                Toast(problem, true);
                return false;
            }

            bar.IsIndeterminate = false;
            bar.Value = 100;
            detail.Text = "正在等待下载、房间与游戏记录完成…";
            head.Text = "文件校验通过";

            // 给界面一帧时间把「正在重启」显示出来
            await Task.Delay(300);

            var (applied, message) = await UpdateService.ApplyWhenSafeAsync(file, _windowLifetime.Token);
            if (!applied)
            {
                finished = true;
                try { dialog.Hide(); } catch { }
                Toast("自动更新没成功：" + message, true);
                return false;
            }

            finished = true;
            try { dialog.Hide(); } catch { }

            // 新版本已经拉起来了，这里直接走人（WinUI 的 Exit 偶尔退不干净，加一层兜底）
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                Environment.Exit(0);
            });

            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Update", ex);
            finished = true;
            try { dialog.Hide(); } catch { }
            var firstLine = ex.Message.Split(Environment.NewLine)[0];
            Toast("下载更新失败：" + firstLine, true);
            return false;
        }
    }

    /// <summary>把字节/秒说成人话。</summary>
    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
            return (bytesPerSecond / 1024 / 1024).ToString("0.0") + " MB/s";
        if (bytesPerSecond >= 1024)
            return (bytesPerSecond / 1024).ToString("0") + " KB/s";
        return bytesPerSecond.ToString("0") + " B/s";
    }

    /// <summary>
    /// XML 账号登录。服务端开了邮箱二次验证（LINX_LOGIN_EMAIL）时，会再弹一个验证码框。
    /// allowPrompt=false 用于「已经有对话框开着」的场景（比如新手向导），只做提示不弹框。
    /// </summary>
    public async Task<bool> ServerLoginAsync(string user, string pass, TextBlock? status = null, bool allowPrompt = true)
    {
        var result = await LinxAccountService.LoginAsync(user, pass, null, default);
        if (!result.NeedCode) return true;

        if (!allowPrompt)
        {
            if (status is not null)
                status.Text = "这个账号开了邮箱二次验证，请先跳过向导，到「设置 → XML 账号」里登录。";
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var box = new TextBox { PlaceholderText = "邮件里的 6 位验证码", MaxLength = 6 };
            var tip = new TextBlock
            {
                Text = result.Hint,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("SecondaryTextBrush")
            };

            var dlg = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "邮箱验证",
                Content = new StackPanel { Spacing = 10, Children = { tip, box } },
                PrimaryButtonText = "确认",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            FontService.ApplyToDialog(dlg);

            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return false;

            var code = box.Text.Trim();
            if (code.Length < 4) return false;

            var again = await LinxAccountService.LoginAsync(user, pass, code, default);
            if (!again.NeedCode) return true;
            result = again;
        }

        return false;
    }

    /// <summary>打开官方服务器的网页端（账号管理、公告、版本发布都在那）。</summary>
    public void OpenServerWeb()
    {
        try
        {
            Process.Start(new ProcessStartInfo(RemoteService.BaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("打开服务器网页失败：" + ex.Message);
            Toast("打开浏览器失败，请手动访问 " + RemoteService.BaseUrl, true);
        }
    }

    private void OpenDownloadPage(string url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) url = RemoteService.BaseUrl;
            if (url.StartsWith('/')) url = RemoteService.BaseUrl + url;

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("打开下载页失败：" + ex.Message);
        }
    }

    // ================= 账号 =================
    private void DisplayAvatarChanged(string accountId) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_windowLifetime.IsCancellationRequested && AccountService.CaptureCurrent()?.AccountId == accountId) RefreshAccountUi();
    });

    private void AccountChanged() => DispatcherQueue.TryEnqueue(RefreshAccountUi);

    public void RefreshAccountUi()
    {
        var xml = LinxAccountService.CapturePrincipal();
        var game = AccountService.CaptureCurrent();
        string name = game?.Name ?? xml?.UserName ?? "未选择游戏角色";
        AccountName.Text = name;
        AccountSubtitle.Text = game?.IsMicrosoft == true ? "正版账号"
            : game is not null ? "离线账号" : xml is not null ? "XML 账户" : "游戏账户";
        AvatarText.Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
        ApplyAvatar(xml, game);
    }

    private long _avatarGeneration;

    private async void ApplyAvatar(XmlPrincipal? xml, GameIdentity? game)
    {
        long generation = ++_avatarGeneration;
        AvatarBrush.ImageSource = null;
        AvatarImage.Visibility = Visibility.Collapsed;
        AvatarText.Visibility = Visibility.Visible;
        try
        {
            if (game is null && xml is not null)
            {
                var path = AppState.Settings.ServerAvatarPath;
                if (File.Exists(path) && LinxAccountService.IsCurrent(xml)) ApplyAvatarFile(path!);
                return;
            }
            if (game is null) return;
            var skin = await SkinService.GetDisplayAvatarAsync(game.AccountId, 60);
            if (skin is null || generation != _avatarGeneration || _windowLifetime.IsCancellationRequested ||
                AccountService.CaptureCurrent() != game) return;
            AvatarBrush.ImageSource = skin;
            AvatarImage.Visibility = Visibility.Visible;
            AvatarText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { Log.Error("Avatar", ex); }
    }

    private void ApplyAvatarFile(string path)
    {
        try
        {
            var bmp = new BitmapImage
            {
                // 头像只有 30 DIP，直接喂原图缩小会有明显锯齿；按 2 倍逻辑尺寸解码
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = 60,
                DecodePixelHeight = 60,
                UriSource = new Uri(path)
            };

            AvatarBrush.ImageSource = bmp;
            AvatarImage.Visibility = Visibility.Visible;
            AvatarText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Error("Avatar", ex);
        }
    }

    /// <summary>账号管理与向导的交互授权入口。业务操作自行持有并复核其目标身份。</summary>
    public async Task<bool> MicrosoftLoginAsync() =>
        await GameAccountDialog.SignInAsync(RootGrid.XamlRoot, null, _windowLifetime.Token) is not null;

    // ================= 账号对话框 =================

    /// <summary>外部（联机页等）也可以直接调起账号面板。</summary>
    public Task ShowAccountDialogAsync()
    {
        NavigateTo("accounts");
        return Task.CompletedTask;
    }

    public void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = new MenuFlyout();
        _accountMenu = menu;
        menu.Closed += (_, _) => { if (_accountMenu == menu) _accountMenu = null; };
        foreach (string tag in new[] { "accounts", "xml-account" })
        {
            var route = Routes.First(entry => entry.Tag == tag);
            string name = tag == "accounts" ? AccountService.DisplayName
                : LinxAccountService.CapturePrincipal()?.UserName ?? "未登录";
            var item = new MenuFlyoutItem { Text = $"{route.Label} · {name}" };
            item.Click += (_, _) => OpenCommand(tag);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    /// <summary>选一张图片复制到配置目录，返回新路径；取消返回 null。</summary>
    public async Task<string?> PickImageAsync(string fileNamePrefix)
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" })
                picker.FileTypeFilter.Add(ext);

            var file = await picker.PickSingleFileAsync();
            if (file is null) return null;

            Directory.CreateDirectory(Paths.AppData);
            var dest = Path.Combine(Paths.AppData,
                fileNamePrefix + Path.GetExtension(file.Name).ToLowerInvariant());
            File.Copy(file.Path, dest, true);
            return dest;
        }
        catch (Exception ex)
        {
            Log.Error("PickImage", ex);
            Toast("选择图片失败：" + ex.Message, true);
            return null;
        }
    }

    /// <summary>
    /// 侧边栏收起时只有 48 DIP 宽，名字文字会被裁得只剩半截。
    /// 收起 → 只留居中头像；展开 → 头像 + 名字齐全。
    /// </summary>
    private void UpdateAccountLayout()
    {
        bool compact = !NavView.IsPaneOpen;

        // 收起时右边那列文字要真正让出宽度：* 列会把头像挤到左边，看着就是「圆没居中」
        AccountTexts.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        AccountTextColumn.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

        AccountGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
        AvatarHost.HorizontalAlignment = HorizontalAlignment.Left;
        AccountButton.HorizontalAlignment = HorizontalAlignment.Stretch;

        // 展开、收起时头像始终位于同一坐标，只切换右侧文字。
        AccountHost.Margin = new Thickness(0, 6, 0, 12);
        AccountButton.Padding = new Thickness(9, 7, 9, 7);
        AccountButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AccountButton.MinHeight = 44;
    }

    // ================= 轻提示 =================
    private InfoBar? _toast;

    public void Toast(string message, bool error = false)
    {
        try
        {
            if (Content is not Grid host) return;
            if (_toast != null) host.Children.Remove(_toast);
            double amount = WindowAppearance.MotionAmount;
            var drift = new TranslateTransform { Y = 24 * amount };
            var notice = new InfoBar
            {
                Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                Message = message, IsOpen = true, IsClosable = false,
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 28, 24), RenderTransform = drift,
                FontFamily = FontService.BodyFont
            };
            _toast = notice;
            Grid.SetRowSpan(notice, 2);
            host.Children.Add(notice);
            FontService.Apply(notice);
            if (amount > 0)
            {
                var motion = new Storyboard();
                var slide = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(250 * amount),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                Storyboard.SetTarget(slide, drift);
                Storyboard.SetTargetProperty(slide, "Y");
                motion.Children.Add(slide);
                motion.Begin();
            }
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2.6);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                if (_toast != notice) return;
                host.Children.Remove(notice);
                _toast = null;
            };
            timer.Start();
        }
        catch (Exception ex) { Log.Warn("显示提示失败：" + ex.Message); }
    }
}
