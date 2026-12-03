using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace LinxLauncher.Views;

public sealed partial class OverviewPage : Page
{
    private int _load, _skinLoad;
    private bool _visible, _busy;
    private bool _wideLayout;
    private GameIdentity? _role;
    private IReadOnlyList<InstanceTarget> _installed = [];
    private SessionRecord? _resume, _live;
    private LaunchDestination? _destination;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private List<SessionRecord> _records = [];
    private Control? _returnFocus;
    private bool _restoreOnReturn;

    public OverviewPage()
    {
        InitializeComponent();
        InitializeSkinPreview();
        _timer.Tick += async (_, _) =>
        {
            var active = _records.Where(r => !r.Terminal).ToArray();
            int epoch = _load;
            if (active.Length == 0) return;
            try
            {
                var updates = await Task.Run(() => active.Select(r => SessionHistory.Read(r.SessionId)).OfType<SessionRecord>().ToArray());
                if (_visible && epoch == _load) { foreach (var r in updates) _records[_records.FindIndex(x => x.SessionId == r.SessionId)] = r; Render(); }
            }
            catch (Exception ex) { if (_visible && epoch == _load) ShowAttempt(ex.Message); }
        };
    }
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e); _visible = true; AppState.Init();
        AccountService.Store.Changed += Changed; WardrobeService.DisplayChanged += SkinChanged;
        AppState.InstalledChanged += Changed;
        _restoreOnReturn = e.NavigationMode == NavigationMode.Back;
        Refresh(true); _timer.Start();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _visible = false; ++_load; _timer.Stop();
        DetachSkinPreview();
        InvalidateSkin();
        AccountService.Store.Changed -= Changed; WardrobeService.DisplayChanged -= SkinChanged;
        AppState.InstalledChanged -= Changed; base.OnNavigatedFrom(e);
    }
    private void Changed() => DispatcherQueue.TryEnqueue(() => { if (_visible) Refresh(); });
    private void SkinChanged(string id) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_visible && _role?.AccountId == id)
        {
            InvalidateSkin();
            UpdateSkinPreview();
        }
    });
    public void Refresh() => Refresh(false);
    private async void Refresh(bool reloadSkin)
    {
        int epoch = ++_load; var role = AccountService.CaptureCurrent(); bool changed = role != _role; _role = role;
        Wardrobe.Content = role == null ? "选择角色" : "打开衣柜";
        if (changed || reloadSkin) InvalidateSkin();
        UpdateSkinPreview();
        _records = []; _live = _resume = null; _destination = null; Play.IsEnabled = StartGame.IsEnabled = false;
        ResumePanel.Visibility = Visibility.Collapsed;
        ShowAttempt(null);
        History.Status = "";
        try
        {
            var data = await Task.Run(() => (Instances: AppState.Instances.List(), Records: role == null ? new List<SessionRecord>() : SessionHistory.Recent(role.AccountId).ToList()));
            if (!_visible || epoch != _load) return;
            _installed = data.Instances; _records = data.Records; Render(); Play.IsEnabled = StartGame.IsEnabled = true;
            if (_restoreOnReturn && _returnFocus is { } source)
            {
                _restoreOnReturn = false;
                DispatcherQueue.TryEnqueue(() => { if (_visible && epoch == _load) FocusAction(source, FocusState.Programmatic); });
            }
        }
        catch (Exception ex) { if (epoch == _load) ShowAttempt(ex.Message); }
    }
    private void ShowAttempt(string? text)
    {
        LastAttempt.Text = text ?? "";
        LastAttempt.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }
    private void Render()
    {
        var runs = _records.Where(r => r.JavaCreatedUtc.HasValue && r.Target != null).OrderByDescending(r => r.JavaCreatedUtc).ToList();
        _live = runs.FirstOrDefault(PlayHistoryService.IsRunning);
        (_resume, _destination) = PlayHistoryService.Resume(runs);
        if (_live != null) _resume = _live;
        var installed = _installed.FirstOrDefault(t => t.InstanceId == _resume?.Target?.InstanceId);
        bool unavailable = _resume != null && (installed == null || installed.GameRoot.Status != RootStatus.Available || installed.VersionRoot.Status != RootStatus.Available);
        bool canResume = _resume != null && !unavailable && (_destination != null || _resume.ExitCode == 0);
        ResumePanel.Visibility = _live != null || canResume ? Visibility.Visible : Visibility.Collapsed;
        Change.Visibility = _live == null && canResume && AccountService.Store.Accounts.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Play.Content = _live != null ? "返回游戏" : "继续游玩";
        ResumeText.Text = _resume?.Target is { } target ? $"{target.DisplayName} · {_role?.Name}" + (_live == null && _destination != null ? $" · {_destination.Value}" : "") : "";
        var latest = _records.FirstOrDefault();
        ShowAttempt(latest == null ? null : (unavailable ? "原实例已移除或目录失联。 " : "") + $"上次尝试 · {latest.VersionId} · {latest.Stage}" + (latest.ObservationInterrupted ? " · 部分时段未知" : ""));
        StartGame.Status = _installed.Count == 0 ? "安装第一个游戏实例。" : "选择游戏实例和角色，再启动游戏。";
        if (_records.Count > 0)
        {
            var summary = PlayHistoryService.Summarize(_records, new(_role?.AccountId));
            History.Status = $"{summary.ActiveDays} 个活跃日 · {PlayHistoryService.Elapsed(summary.Duration)}";
        }
    }
    private void Layout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double cardWidth = 242, gutter = 16;
        double minSideWidth = 224 * new Windows.UI.ViewManagement.UISettings().TextScaleFactor;
        double width = Math.Max(0, e.NewSize.Width - Layout.Padding.Left - Layout.Padding.Right);
        double twoCards = 2 * cardWidth + Cards.Spacing;
        double threeCards = twoCards + Cards.Spacing + cardWidth;
        bool wide = width >= twoCards + gutter + minSideWidth;
        double mainWidth = width >= threeCards + gutter + minSideWidth ? threeCards : twoCards;

        var star = new GridLength(1, GridUnitType.Star);
        MainColumn.Width = wide ? new GridLength(mainWidth) : star;
        SideColumn.Width = wide ? star : GridLength.Auto;
        Body.ColumnSpacing = wide ? gutter : 0;
        Grid.SetColumn(Side, wide ? 1 : 0);
        Grid.SetRow(Side, wide ? 0 : 1);
        Side.Margin = new Thickness(0, wide ? 8 : 24, 0, 0);
        Profile.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        QuickLinks.Margin = new Thickness(0, wide ? 24 : 0, 0, 0);
        _wideLayout = wide;
        UpdateSkinPreview();
    }

    private static Control GetActionSource(object sender, RoutedEventArgs e) => sender is FeatureCard card
        ? e.OriginalSource as Button ?? FocusManager.FindFirstFocusableElement(card) as Control ?? card
        : (Control)sender;

    private void FocusAction(Control source, FocusState state)
    {
        if ((source == Play || source == Change) && ResumePanel.Visibility == Visibility.Collapsed)
            source = FocusManager.FindFirstFocusableElement(StartGame) as Control ?? StartGame;
        if (source == Change && Change.Visibility == Visibility.Collapsed) source = Play;
        source.Focus(state);
    }

    private async void Play_Click(object sender, RoutedEventArgs e) => await StartAsync((Control)sender, true);
    private async void SelectVersion_Click(object sender, RoutedEventArgs e) => await StartAsync(GetActionSource(sender, e), resume: false);
    private async void ChangeRole_Click(object sender, RoutedEventArgs e) => await StartAsync((Control)sender, true, true);
    private async Task StartAsync(Control source, bool resume, bool changeRole = false)
    {
        if (_busy) return; _busy = true;
        _returnFocus = source;
        bool refresh = true;
        try
        {
            if (resume && _live != null) { if (!GameSession.ReturnToGame(_live.SessionId)) { ShowAttempt("当前无法激活游戏窗口。"); GameSession.ShowDetails(_live.SessionId); } return; }
            var previous = resume ? _resume : null;
            if (previous?.Target is { } old && !_installed.Any(t => t.InstanceId == old.InstanceId && t.GameRoot.Status == RootStatus.Available && t.VersionRoot.Status == RootStatus.Available))
            { MainWindow.Instance?.NavigateTo("history", new PlayingRoute("overview", _role?.AccountId, old.InstanceId, previous.SessionId)); return; }
            if (_installed.Count == 0) { MainWindow.Instance?.NavigateTo("versions", "first-install"); return; }
            InstanceTarget target; GameIdentity identity;
            var destination = resume && previous != null ? _destination : null;
            if (!changeRole && previous?.Target != null && _role != null)
            { target = AppState.Instances.Capture(previous.Target.InstanceId); identity = _role; }
            else
            {
                var choice = await PlayingLaunchPicker.ChooseAsync(XamlRoot, changeRole ? "仅本次换角色" : "启动游戏",
                    destination?.Value, previous?.Target?.InstanceId, _role?.AccountId, fixedInstance: changeRole);
                if (choice == null || !_visible)
                {
                    refresh = false;
                    if (_visible) FocusAction(source, FocusState.Programmatic);
                    return;
                }
                (target, identity) = choice.Value;
            }
            if (destination?.Kind == LaunchDestinationKind.World)
            {
                destination = await Task.Run(() => PlayHistoryService.ResolveWorld(target, destination));
                if (!_visible) return;
                using var pin = RootAccess.PinChild(target.GameRoot, Path.Combine("saves", destination.Value));
                if (WorldRestoreService.Identify(new(target.GameRoot, [target]), destination.Value).WorldId != Guid.Parse(destination.Id))
                    throw new IOException("世界在确认后发生变化，请重新选择世界。");
                await GameSession.StartAsync(target, identity, XamlRoot, destination);
                return;
            }
            await GameSession.StartAsync(target, identity, XamlRoot, destination);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message); }
        finally { _busy = false; if (refresh && _visible) Refresh(); }
    }
    private void Route_Click(object sender, RoutedEventArgs e)
    {
        var source = (Control)sender;
        _returnFocus = GetActionSource(sender, e);
        if (source is FeatureCard) FocusAction(_returnFocus, FocusState.Programmatic);
        string tag = (string)source.Tag;
        MainWindow.Instance?.NavigateTo(tag, tag == "history" ? new PlayingRoute("overview", _role?.AccountId) : null);
    }
    private void Wardrobe_Click(object sender, RoutedEventArgs e)
    { _returnFocus = (Control)sender; MainWindow.Instance?.NavigateTo(_role == null ? "accounts" : "skins", _role?.AccountId); }
}
