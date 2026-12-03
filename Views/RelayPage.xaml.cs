using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace LinxLauncher.Views;

/// <summary>
/// 联机页：创建房间与大厅使用原生子页面导航，加入房间保留输入对话框。
/// </summary>
public sealed partial class RelayPage : Page
{
    private P2PSession? _host;
    private int _hostPort;
    private P2PSession? _guest;
    private NatInfo _nat = new(NatKind.Unknown, null, "");
    private DispatcherQueueTimer? _tick;
    private bool _busy;
    private CancellationTokenSource? _lobbyCts;
    private bool _detectingNat;
    private readonly ViewTransition _viewTransition;

    public RelayPage()
    {
        InitializeComponent();
        HostGame.SelectionChanged += HostGame_SelectionChanged;
        _viewTransition = new ViewTransition(this, ViewNavigationHost, MainView, LobbyView, CreateRoomView);
        Unloaded += (_, _) => _viewTransition.Stop();
        NavigationCacheMode = NavigationCacheMode.Required;
        SizeChanged += (_, _) => UpdateContentPadding();
    }

    private CancellationTokenSource? _operation;
    private string _lastRoom = "";
    private bool _visited;

    /// <summary>
    /// 联机前的前置检查：
    /// 1. EasyTier 要建虚拟网卡，没有管理员权限起不来 —— 提示一键提权重启；
    /// 2. 第一次联机要下载 32 MB 组件，之后就一直复用。
    /// </summary>
    private async Task<bool> EnsureLinkReadyAsync(Action<string> status, CancellationToken ct)
    {
        if (!EasyTierLink.IsElevated)
        {
            var dialog = new ContentDialog
            {
                Title = "联机需要管理员权限",
                Content = "联机要创建一块虚拟网卡，Windows 只允许管理员做这件事。\n" +
                          "点「以管理员身份重启」后就能正常联机，平时不联机不受影响。",
                PrimaryButtonText = "以管理员身份重启",
                CloseButtonText = "算了",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            FontService.ApplyToDialog(dialog);

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                if (GameSession.CanClose() && EasyTierLink.RelaunchAsAdmin())
                {
                    Application.Current.Exit();
                }
                else
                {
                    Toast("提权失败，可以右键启动器选「以管理员身份运行」。");
                }
            }

            return false;
        }

        if (!EasyTierLink.IsInstalled)
        {
            status("正在下载联机组件（约 32 MB，只有第一次需要）…");

            try
            {
                await EasyTierLink.EnsureInstalledAsync(
                    new Progress<string>(msg => DispatcherQueue.TryEnqueue(() => status(msg))),
                    ct);
            }
            catch (Exception ex)
            {
                status("下载联机组件失败：" + ex.Message.Split('\n')[0]);
                Toast("联机组件下载失败，检查一下网络再试。");
                return false;
            }
        }

        return true;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_visited)
        {
            ShowMain(restoreFocus: false);
            if (Environment.GetEnvironmentVariable("XML_TEST_JOIN")?.Trim().ToUpperInvariant() is { Length: 6 } invite &&
                invite.All(char.IsAsciiLetterOrDigit) && e.Parameter is not PlayingRoute { RoomId: not null })
            {
                _lastRoom = invite;
                DispatcherQueue.TryEnqueue(async () =>
                {
                    if (ReferenceEquals(Frame?.Content, this) && !_busy && _guest == null) await JoinFlowAsync(invite);
                });
            }
        }
        _visited = true;
        if (e.NavigationMode != NavigationMode.Back && e.Parameter is PlayingRoute { RoomId: { } code })
        { _lastRoom = code; JoinCard.Status = "已选择房间 " + code; }

        // 字体要等布局生成完再扫，直接在 OnNavigatedTo 里扫会漏掉整棵子树
        DispatcherQueue.TryEnqueue(() => FontService.Apply(this));

        UpdateContentPadding();

        RefreshHostCard();

        _tick ??= CreateTick();
        _tick.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _tick?.Stop();
        _operation?.Cancel();
        _viewTransition.Stop();
        CancelLobbyRequest();
        HostPasswordBox.Password = string.Empty;
    }

    private void UpdateContentPadding()
    {
        double side = ActualWidth < 720 ? 16 : 32;
        RelayHeader.Padding = new Thickness(side, ActualWidth < 720 ? 20 : 28, side, 0);
        MainContent.Padding = LobbyContent.Padding = CreateRoomContent.Padding = new Thickness(side, 4, side, 24);
    }

    private void CancelLobbyRequest()
    {
        var pending = _lobbyCts;
        _lobbyCts = null;
        pending?.Cancel();
        LobbyLoadingRing.IsActive = false;
        LobbyRefreshButton.IsEnabled = true;
    }

    private DispatcherQueueTimer CreateTick()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.IsRepeating = true;
        timer.Tick += (_, _) => RefreshHostCard();
        return timer;
    }

    // ==================== 网络 ====================

    private async void Redetect_Click(object sender, RoutedEventArgs e)
    {
        _nat = new NatInfo(NatKind.Unknown, null, "");
        await DetectNatAsync();
    }

    private async Task DetectNatAsync()
    {
        if (_detectingNat) return;
        _detectingNat = true;
        RedetectButton.IsEnabled = false;
        NatText.Text = "网络检测中…";
        PublicAddrText.Text = "";

        try
        {
            var nat = await P2P.ProbeAsync(CancellationToken.None);
            _nat = nat;
            ApplyNat(nat);
        }
        catch (Exception ex)
        {
            NatText.Text = "检测失败：" + ex.Message;
        }
        finally
        {
            _detectingNat = false;
            RedetectButton.IsEnabled = true;
        }
    }

    private void ApplyNat(NatInfo nat)
    {
        // EasyTier 兜底会走中转，所以这里不再说「打不通」，只说快慢
        NatText.Text = nat.Kind switch
        {
            NatKind.Symmetric => "对称型网络 · 会走中转，能连但慢一些",
            NatKind.Cone => "锥形网络 · 可以直连",
            _ => nat.Public is null ? "网络检测失败（不影响联机）" : "网络就绪"
        };
        PublicAddrText.Text = nat.Public is null ? "" : "公网 " + nat.Public;
    }

    // ==================== 卡片 1：开启新世界 ====================

    private async void HostGame_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        HostPortBox.Text = "";
        if (HostGame.SelectedItem is not ComboBoxItem { Tag: SessionRecord selected }) return;
        try
        {
            var ports = await Task.Run(() =>
            {
                using var process = SessionHistory.OpenProcess(selected.JavaPid, selected.JavaCreatedUtc);
                return process == null ? [] : MultiplayerService.ListeningPorts(process);
            });
            if (_busy || HostGame.SelectedItem is not ComboBoxItem { Tag: SessionRecord current } ||
                current.SessionId != selected.SessionId || HostPortBox.Text.Length != 0) return;
            if (ports.Count == 1) HostPortBox.Text = ports[0].ToString();
            CreateRoomTip.Text = ports.Count > 1 ? "此实例监听多个端口，请填写游戏里显示的局域网端口。" : "请核对游戏里显示的局域网端口，再创建房间。";
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { /* The player can still type the LAN port. HostAsync verifies it at confirmation. */ }
    }

    private async void Host_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        if (_host is not null)
        {
            await StopHostAsync();
            return;
        }

        HostGame.Items.Clear();
        foreach (var r in SessionHistory.Recent().Where(r => r.Target != null && PlayHistoryService.IsRunning(r)))
            HostGame.Items.Add(new ComboBoxItem { Content = $"{r.Target!.DisplayName} · {r.Identity?.Name} · PID {r.JavaPid}", Tag = r });
        HostGame.SelectedIndex = HostGame.Items.Count == 1 ? 0 : -1;
        HostWorldName.Text = HostPortBox.Text = HostPasswordBox.Password = string.Empty;
        CreateRoomStatus.Visibility = Visibility.Collapsed;
        CreateAccountHint.Visibility = LinxAccountService.IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;
        CreateRoomTip.Text = "选择已运行的实例，并填写该游戏对局域网开放时显示的端口。";
        RelayBreadcrumb.ParentTitle = "联机";
        RelayBreadcrumb.CurrentTitle = "创建房间";
        _viewTransition.Show(CreateRoomView, forward: true, RelayBreadcrumb.FocusParent);
        DispatcherQueue.TryEnqueue(() => FontService.Apply(CreateRoomView));
    }

    private async void CreateRoom_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _host is not null) return;
        if (!LinxAccountService.IsLoggedIn)
        {
            CreateAccountHint.Visibility = Visibility.Visible;
            Toast("先在左下角登录 XML 账号，联机要用它认人。");
            return;
        }
        CreateAccountHint.Visibility = Visibility.Collapsed;
        if (!int.TryParse(HostPortBox.Text.Trim(), out var lanPort) || lanPort <= 0 || lanPort > 65535)
        {
            CreateRoomStatus.Text = "端口要填 1-65535 之间的数字。";
            CreateRoomStatus.Visibility = Visibility.Visible;
            HostPortBox.Focus(FocusState.Programmatic);
            HostPortBox.SelectAll();
            return;
        }

        if (HostGame.SelectedItem is not ComboBoxItem { Tag: SessionRecord game } || LinxAccountService.CapturePrincipal() is not { } principal)
        { Toast("请先选择运行中的实例并登录 XML 账号。"); return; }
        using var operation = new CancellationTokenSource();
        _operation = operation;
        string world = HostWorldName.Text.Trim();
        string password = HostPasswordBox.Password;
        _busy = true;
        HostButton.IsEnabled = false;
        CreateRoomButton.IsEnabled = false;
        HostWorldName.IsEnabled = HostPortBox.IsEnabled = HostPasswordBox.IsEnabled = false;

        void PutStatus(string message)
        {
            HostCard.Status = message;
            CreateRoomStatus.Text = message;
            CreateRoomStatus.Visibility = Visibility.Visible;
        }

        try
        {
            PutStatus("正在开房…");
            if (!await EnsureLinkReadyAsync(PutStatus, operation.Token))
            {
                PutStatus("尚未创建房间，可准备好联机组件后重试。");
                return;
            }
            PutStatus("正在开房…");
            _host = await P2P.HostAsync(principal, world, game, lanPort, password, operation.Token, _nat.Kind);
            _hostPort = lanPort;
            RefreshHostCard();
            HostPasswordBox.Password = string.Empty;
            if (IsLoaded && _viewTransition.IsShowing(CreateRoomView)) ShowMain();
            Toast($"房间已开：{_host.Code}");
        }
        catch (Exception ex)
        {
            PutStatus(ex.Message);
        }
        finally
        {
            _operation = null;
            _busy = false;
            HostButton.IsEnabled = true;
            CreateRoomButton.IsEnabled = true;
            HostWorldName.IsEnabled = HostPortBox.IsEnabled = HostPasswordBox.IsEnabled = true;
        }
    }

    private async Task StopHostAsync()
    {
        if (_host is null) return;

        var room = _host;
        _host = null;
        try { await room.CloseAsync(); } catch (Exception ex) { Toast(ex.Message); }
        HostCard.Status = "把你的局域网世界挂到大厅，朋友点进来就能连。";
        HostButton.Content = "开房间";
        HostButton.IsEnabled = true;

        Toast("房间已关闭。");
    }

    private void RefreshHostCard()
    {
        if (_guest is { } guest)
        {
            if (guest.Token.IsCancellationRequested) { _guest = null; JoinButton.Content = "输入房间号"; JoinCard.Status = "房间转发已结束。"; }
            else JoinCard.Status = $"隧道已连接 · {guest.Address} · " + (guest.Ping >= 0 ? $"{guest.Ping} ms" : "延迟未知");
        }
        if (_host?.Token.IsCancellationRequested == true) { _host = null; HostCard.Status = "房间已结束。"; HostButton.Content = "开房间"; }
        if (_host is null) return;
        HostCard.Status = $"房间 {_host.Code} · {_host.GuestCount} 人在线\n端口 {_hostPort} · 游戏里记得点「对局域网开放」";
        HostButton.Content = "关闭房间";
        HostButton.IsEnabled = true;   // 开房过程中禁用过，这里要恢复，否则按钮一直是灰的
    }

    // ==================== 卡片 2：公开房间 ====================

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        ShowLobby();
        await LoadLobbyAsync();
    }

    /// <summary>切到大厅视图（整页切换，不是弹窗）。</summary>
    private void ShowLobby()
    {
        RelayBreadcrumb.ParentTitle = "联机";
        RelayBreadcrumb.CurrentTitle = "联机大厅";
        _viewTransition.Show(LobbyView, forward: true, RelayBreadcrumb.FocusParent);

        // 直接点名设字体：Style 里是 StaticResource，遍历扫不到 Collapsed 时就会漏
        LobbyHint.FontFamily = FontService.BodyFont;

        DispatcherQueue.TryEnqueue(() => FontService.Apply(LobbyView));
    }

    private void ShowMain(bool restoreFocus = true)
    {
        CancelLobbyRequest();
        bool wasCreating = _viewTransition.IsShowing(CreateRoomView);
        HostPasswordBox.Password = string.Empty;
        RelayBreadcrumb.ParentTitle = string.Empty;
        RelayBreadcrumb.CurrentTitle = "联机";
        if (restoreFocus)
            _viewTransition.Show(MainView, forward: false,
                () => (wasCreating ? HostButton : BrowseButton).Focus(FocusState.Programmatic));
        else
            _viewTransition.Reset(MainView);
    }

    private void Back_Click(object sender, RoutedEventArgs e) { _operation?.Cancel(); ShowMain(); }

    private async void RefreshLobby_Click(object sender, RoutedEventArgs e) => await LoadLobbyAsync();

    /// <summary>读一遍大厅，把房间排成卡片墙（和主页三张卡片一个样式）。</summary>
    private async Task LoadLobbyAsync()
    {
        CancelLobbyRequest();
        var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _lobbyCts = request;
        LobbyList.Children.Clear();
        LobbyHint.Text = "公开的世界会显示在这里，点「加入」连接房间。";
        LobbyState.Visibility = Visibility.Visible;
        LobbyStateText.Text = "正在读取大厅…";
        LobbyLoadingRing.Visibility = Visibility.Visible;
        LobbyLoadingRing.IsActive = true;
        LobbyRetryButton.Visibility = Visibility.Collapsed;
        LobbyRefreshButton.IsEnabled = false;

        try
        {
            var rooms = await P2P.ListLobbyAsync(Http.Client, RemoteService.BaseUrl, request.Token);
            if (_lobbyCts != request) return;

            LobbyHint.Text = $"{rooms.Count} 个房间 · 点「加入」直接进";
            LobbyCard.Status = $"大厅里有 {rooms.Count} 个房间。";
            if (rooms.Count == 0)
            {
                LobbyStateText.Text = "现在还没人开房。返回联机开一个，朋友就能在这里看到。";
                return;
            }

            LobbyState.Visibility = Visibility.Collapsed;
            foreach (var room in rooms)
            {
                LobbyList.Children.Add(BuildRoomCard(room));
            }
        }
        catch (OperationCanceledException) when (_lobbyCts != request)
        {
            // 离页、返回或后续刷新已经接管 UI。
        }
        catch (Exception ex)
        {
            if (_lobbyCts != request) return;
            Log.Error("Lobby", ex);
            LobbyState.Visibility = Visibility.Visible;
            LobbyStateText.Text = ex is OperationCanceledException
                ? "大厅读取超时，请重试。"
                : "暂时无法读取大厅，请检查网络后重试。";
            LobbyRetryButton.Visibility = Visibility.Visible;
        }
        finally
        {
            if (_lobbyCts == request)
            {
                _lobbyCts = null;
                LobbyLoadingRing.IsActive = false;
                LobbyLoadingRing.Visibility = Visibility.Collapsed;
                LobbyRefreshButton.IsEnabled = true;
            }
            request.Dispose();
        }
    }

    /// <summary>
    /// 房间复用 FeatureCard；可用宽度改变时只重排，不重建卡片或联机会话。
    /// </summary>
    private Controls.FeatureCard BuildRoomCard(JsonElement room)
    {
        string Str(string name) => room.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

        int Num(string name, int fallback) =>
            room.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;

        var code = Str("code");
        var world = string.IsNullOrWhiteSpace(Str("world")) ? "未命名世界" : Str("world");
        var owner = Str("owner");
        var players = Num("players", 1);
        var maxPlayers = Num("max_players", 8);
        var hasPassword = room.TryGetProperty("has_password", out var hp) && hp.ValueKind == JsonValueKind.True;

        var guests = new List<string>();
        if (room.TryGetProperty("guests", out var gs) && gs.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in gs.EnumerateArray())
            {
                var name = g.GetString();
                if (!string.IsNullOrWhiteSpace(name) && !guests.Contains(name)) guests.Add(name);
            }
        }

        // 状态只写人和事，延迟单独用彩色文字放在按钮旁边
        var status = $"{owner} · {players}/{maxPlayers} 人"
                     + (hasPassword ? " · 有密码" : "");

        if (guests.Count > 0)
            status += "\n在线：" + string.Join("、", guests.Take(3)) + (guests.Count > 3 ? " 等" : "");

        var card = new Controls.FeatureCard
        {
            Header = world,
            Status = status,
            IconTemplate = (DataTemplate)Application.Current.Resources["IconCardLibrary"],
        };

        var join = new Button
        {
            Content = "加入",
            Style = (Style)Application.Current.Resources["CardActionButtonStyle"],
            FontFamily = FontService.BodyFont,
        };
        join.Click += async (_, _) => await JoinFlowAsync(code);

        // 大厅里不显示延迟：还没连上，量到的只是「到中转节点」的距离，
        // 跟「我到房主那台机器」不是一回事，写出来反而误导。
        // 真实 P2P 延迟等加入之后在联机页显示。
        card.Actions = join;

        // FeatureCard 里面的标题/状态是 XAML 写死的 TextBlock，
        // 动态 new 出来的这份不会被页面级 Apply 扫到，得自己补一次
        card.Loaded += (_, _) => FontService.Apply(card);

        return card;
    }

    /// <summary>
    /// 四格信号条。延迟越低格子越满：
    ///   < 60ms  四格全亮（#00A88E）
    ///   60~120  三格（#E8A33D）
    ///   > 120   两格（#D9534F）
    ///   未知    全灰
    /// </summary>
    private static FrameworkElement BuildSignalBar(int ping)
    {
        int lit = ping < 0 ? 0 : ping < 60 ? 4 : ping < 120 ? 3 : 2;
        var color = ping < 0 ? "#6B7280"
            : ping < 60 ? "#00A88E"
            : ping < 120 ? "#E8A33D"
            : "#D9534F";

        var brush = ToBrush(color);
        var dim = ToBrush("#000000", 0.18);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };

        for (var i = 0; i < 4; i++)
        {
            row.Children.Add(new Border
            {
                Width = 3,
                Height = 4 + i * 3,
                CornerRadius = new CornerRadius(1),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = i < lit ? brush : dim
            });
        }

        var label = new TextBlock
        {
            Text = ping < 0 ? "未知" : $"{ping}ms",
            FontSize = 11,
            FontFamily = FontService.BodyFont,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.Brush("SecondaryTextBrush")
        };

        var wrap = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        wrap.Children.Add(row);
        wrap.Children.Add(label);
        return wrap;
    }

    /// <summary>#RRGGBB → 画笔，alpha 可调。</summary>
    private static SolidColorBrush ToBrush(string hex, double alpha = 1)
    {
        var s = hex.TrimStart('#');
        var r = Convert.ToByte(s.Substring(0, 2), 16);
        var g = Convert.ToByte(s.Substring(2, 2), 16);
        var b = Convert.ToByte(s.Substring(4, 2), 16);
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(alpha * 255), r, g, b));
    }

    // ==================== 卡片 3：加入房间 ====================

    private async void Join_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) { _operation?.Cancel(); return; }
        if (_guest is { } room)
        {
            _guest = null;
            try { await room.CloseAsync(); } catch (Exception ex) { Toast(ex.Message); }
            JoinButton.Content = "输入房间号"; JoinCard.Status = "已离开房间。";
        }
        else await JoinFlowAsync(_lastRoom);
    }

    private async Task JoinFlowAsync(string presetCode)
    {
        if (_busy) return;
        if (_guest is { } current && !current.Token.IsCancellationRequested) { Toast("请先离开当前访客房间。"); return; }
        if (LinxAccountService.CapturePrincipal() is not { } principal) { Toast("请先登录 XML 账号。"); return; }
        var codeBox = new TextBox { Header = "房间号", MaxLength = 6, Text = presetCode };
        var password = new PasswordBox { Header = "房间密码（可留空）", MaxLength = 16 };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "加入房间", Content = new StackPanel { Spacing = 10, Children = { codeBox, password } },
            PrimaryButtonText = "连接房间", CloseButtonText = "取消" };
        using var operation = new CancellationTokenSource();
        _operation = operation; _busy = true;
        P2PSession? acquired = null;
        bool handedOff = false;
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            string code = codeBox.Text.Trim().ToUpperInvariant();
            if (code.Length != 6 || !code.All(char.IsAsciiLetterOrDigit)) { Toast("请输入六位房间号。"); return; }
            _lastRoom = code;
            if (!await EnsureLinkReadyAsync(s => JoinCard.Status = s, operation.Token)) return;
            operation.Token.ThrowIfCancellationRequested();
            var progress = new ContentDialog { XamlRoot = XamlRoot, Title = "正在连接房间 " + code, Content = "等待本地转发和房主响应…", CloseButtonText = "取消" };
            progress.CloseButtonClick += (_, _) => operation.Cancel();
            progress.Closing += (_, _) => { if (_guest == null) operation.Cancel(); };
            var visible = progress.ShowAsync().AsTask();
            try { acquired = _guest = await P2P.JoinAsync(principal, code, password.Password, operation.Token); }
            finally { progress.Hide(); await visible; password.Password = ""; }
            var room = _guest;
            operation.Token.ThrowIfCancellationRequested();
            JoinCard.Status = $"隧道已连接 · {room.Address}"; JoinButton.Content = "退出房间";
            var choice = await PlayingLaunchPicker.ChooseAsync(XamlRoot, "选择进入房间的实例", $"房间 {code} · {room.RequiredVersion} · {room.Address}", requiredVersion: room.RequiredVersion,
                copyRoomAddress: () =>
                {
                    operation.Token.ThrowIfCancellationRequested();
                    var copy = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    copy.SetText(room.ConfirmJoinTarget().Value);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(copy);
                    handedOff = true; Toast("已复制转发地址，房间将保持连接。");
                });
            if (choice == null || operation.IsCancellationRequested) return;
            await GameSession.StartAsync(choice.Value.Target, choice.Value.Identity, XamlRoot,
                room.ConfirmJoinTarget(), room.Token);
            handedOff = true;
        }
        catch (OperationCanceledException) { Toast("已取消进入房间。"); }
        catch (Exception ex) { Toast(ex.Message); }
        finally
        {
            if (!handedOff && acquired != null)
            {
                try { await acquired.CloseAsync(); } catch (Exception ex) { Toast(ex.Message); }
                if (ReferenceEquals(_guest, acquired)) _guest = null;
                JoinButton.Content = "输入房间号"; JoinCard.Status = "本次连接已结束。";
            }
            _busy = false; _operation = null;
        }
    }

    private static void Toast(string message) => MainWindow.Instance?.Toast(message);
}
