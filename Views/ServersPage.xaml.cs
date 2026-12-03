using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LinxLauncher.Views;

public sealed partial class ServersPage : Page
{
    private sealed record Choice(string Name, string Raw, SavedServer? Saved, InstanceTarget? Instance, bool InGame, string? History)
    {
        public string Evidence => string.Join(" · ", new[] { Saved != null ? "收藏" : null, InGame ? "游戏内" : null, History }
            .Where(s => s != null));
    }
    private PlayingRoute? _route;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _probe;
    private ServerResponse? _transient;
    private bool _visible;
    private bool _joining;
    private Guid? _preferredInstance;
    private Choice? Selected => (List.SelectedItem as ListViewItem)?.Tag as Choice;
    public ServersPage() => InitializeComponent();
    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _visible = true;
        var previous = e.NavigationMode == NavigationMode.Back ? Selected : null;
        _route = e.Parameter as PlayingRoute;
        if (e.NavigationMode != NavigationMode.Back) _preferredInstance = _route?.InstanceId;
        UiList.Clear(List);
        await LoadAsync(previous?.Saved?.Id ?? _route?.ServerId, previous?.Raw ?? _route?.ServerAddress);
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _visible = false;
        _load?.Cancel();
        _probe?.Cancel();
        base.OnNavigatedFrom(e);
    }

    private async Task LoadAsync(Guid? select = null, string? raw = null)
    {
        _load?.Cancel();
        using var cancel = new CancellationTokenSource();
        _load = cancel;
        if (List.Items.Count == 0)
        {
            EmptyState.Text = "正在读取服务器…";
            EmptyState.Visibility = Visibility.Visible;
            ShowSelection();
        }
        ReadIssue.Visibility = Visibility.Collapsed;
        try
        {
            var account = _route?.AccountId ?? AccountService.Store.CurrentId;
            var sessionId = _route?.SessionId;
            var (items, preferred, issues) = await Task.Run(() => ReadChoices(account, sessionId, raw, cancel.Token), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            UiList.Clear(List);
            foreach (var (address, choice) in items)
            {
                var item = new ListViewItem { Tag = choice, Content = new TextBlock { Text = $"{choice.Name} · {choice.Evidence}\n{choice.Raw}", TextWrapping = TextWrapping.Wrap } };
                UiList.Add(List, item);
                if (select.HasValue ? choice.Saved?.Id == select : address == preferred) List.SelectedItem = item;
            }
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
            EmptyState.Text = issues.Count == 0 ? "暂无服务器" : "暂无可显示的服务器";
            EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (issues.Count > 0)
            {
                ReadIssue.Text = issues.Count == 1 ? issues[0] : $"{issues[0]}（共 {issues.Count} 处读取失败）";
                ReadIssue.Visibility = Visibility.Visible;
            }
            ShowSelection();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            EmptyState.Visibility = Visibility.Collapsed;
            Status.Text = ex.Message;
        }
        finally { if (ReferenceEquals(_load, cancel)) _load = null; }
    }

    private static (Dictionary<string, Choice> Items, string? Preferred, List<string> Issues) ReadChoices(
        string? account, Guid? sessionId, string? raw, CancellationToken ct)
    {
        var items = new Dictionary<string, Choice>(StringComparer.Ordinal);
        var issues = new List<string>();
        try
        {
            foreach (var s in ServerFavorites.List())
                items.TryAdd(s.Canonical, new(s.Name, s.RawAddress, s, null, false, null));
        }
        catch (Exception ex) when (InstanceCatalog.IsStorageError(ex)) { issues.Add(ex.Message); }
        foreach (var (address, source) in ServerListImport.Discover(ct, issues))
        {
            var (server, target) = source;
            if (items.TryGetValue(address, out var favorite))
                items[address] = favorite with { Instance = target, InGame = true };
            else
                items.Add(address, new(string.IsNullOrWhiteSpace(server.Name) ? address : server.Name, server.Address, null, target, true, null));
        }

        string? preferred = null;
        if (raw != null)
        {
            try { preferred = ServerAddress.Parse(raw).Canonical; } catch (FormatException) { }
        }
        try
        {
            foreach (var session in account == null ? Array.Empty<SessionRecord>() : SessionHistory.Recent(account))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var entry in session.Entries.OrderByDescending(e => e.AtUtc))
                    if (PlayHistoryService.Destination(session, entry) is { Kind: LaunchDestinationKind.Server } dest) Add(session, dest, "已进入");
                if (session.Destination is { Kind: LaunchDestinationKind.Server } attempted) Add(session, attempted, "已请求");
            }
        }
        catch (Exception ex) when (InstanceCatalog.IsStorageError(ex)) { issues.Add(ex.Message); }
        return (items, preferred, issues);

        void Add(SessionRecord session, LaunchDestination dest, string evidence)
        {
            string address;
            try { address = ServerAddress.Parse(dest.Value).Canonical; } catch (FormatException) { return; }
            if (session.SessionId == sessionId) preferred ??= address;
            if (!items.TryGetValue(address, out var existing))
                items.Add(address, new(address, dest.Value, null, session.Target, false, evidence));
            else if (existing.History == null || existing.History == "已请求" && evidence == "已进入")
                items[address] = existing with { Instance = session.Target ?? existing.Instance, History = evidence };
        }
    }
    private void Selected_Changed(object sender, SelectionChangedEventArgs e) { _probe?.Cancel(); _transient = null; ShowSelection(); }
    private void ShowSelection()
    {
        var choice = Selected; if (Join == null) return;
        Actions.Visibility = choice == null ? Visibility.Collapsed : Visibility.Visible;
        Remove.Visibility = choice?.Saved == null ? Visibility.Collapsed : Visibility.Visible;
        EditFavorite.Content = choice?.Saved == null ? "收藏所选服务器" : "重命名收藏";
        var s = choice?.Saved; var response = s?.Response ?? _transient;
        string text = response == null ? "尚无状态响应" : $"{response.Version ?? "版本未知"} · {response.Online?.ToString() ?? "?"}/{response.Maximum?.ToString() ?? "?"} 人 · " +
            (response.LatencyMs is { } ms ? $"{new string('●', ms < 60 ? 4 : ms < 120 ? 3 : ms < 250 ? 2 : 1)} {ms} ms" : "延迟未知") + $" · 上次响应 {response.MeasuredUtc.ToLocalTime():g}";
        Status.Text = choice == null ? (List.Items.Count == 0 ? "" : "选择一个服务器") : s?.Problem is { } error ? $"{s.CheckedUtc?.ToLocalTime():g} · {error}\n{text}" : text;
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try { var saved = ServerFavorites.Save(Label.Text, Address.Text); await LoadAsync(saved.Id); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private async void Query_Click(object sender, RoutedEventArgs e)
    {
        if (_probe != null) { _probe.Cancel(); return; }
        if (Selected is not { } choice) return;
        using var cancel = new CancellationTokenSource(); _probe = cancel; Query.Content = "取消探测";
        try
        {
            Status.Text = "正在探测 " + choice.Raw;
            if (choice.Saved is { } saved)
            {
                await ServerFavorites.RefreshAsync(saved, cancel.Token); cancel.Token.ThrowIfCancellationRequested();
                if (_visible && Selected == choice) await LoadAsync(saved.Id);
            }
            else
            {
                var response = await MinecraftStatus.QueryAsync(ServerAddress.Parse(choice.Raw), cancel.Token);
                if (_visible && Selected == choice) { _transient = response; ShowSelection(); }
            }
        }
        catch (OperationCanceledException) { if (_visible && Selected == choice) ShowSelection(); }
        catch (Exception ex) { if (_visible && Selected == choice) Status.Text = ex.Message; }
        finally { _probe = null; Query.Content = "探测所选服务器"; }
    }
    private async void Join_Click(object sender, RoutedEventArgs e)
    {
        if (_joining || Selected is not { } s) return;
        _joining = true;
        try
        {
            var address = ServerAddress.Parse(s.Raw);
            var response = s.Saved?.Response ?? _transient;
            while (_visible && Selected == s)
            {
                var choice = await PlayingLaunchPicker.ChooseAsync(XamlRoot, "进入服务器", s.Raw + " · " + (response?.Version ?? "版本未知"),
                    _preferredInstance ?? s.Instance?.InstanceId, _route?.AccountId);
                if (choice == null || !_visible || Selected != s) return;
                var (target, identity) = choice.Value;
                _preferredInstance = target.InstanceId;
                if (response?.Protocol is int server && await Task.Run(() => MinecraftStatus.ClientProtocol(target)) is int client && client != server)
                {
                    if (!_visible || Selected != s) return;
                    var mismatch = new ContentDialog { XamlRoot = XamlRoot, Title = "实例与服务器的协议版本不同",
                        Content = $"{target.DisplayName} · 协议 {client}\n{s.Name} · 协议 {server}",
                        PrimaryButtonText = "换实例", SecondaryButtonText = "去版本库安装", CloseButtonText = "返回" };
                    var result = await mismatch.ShowAsync();
                    if (result == ContentDialogResult.Primary) continue;
                    if (result == ContentDialogResult.Secondary) MainWindow.Instance?.NavigateTo("versions");
                    return;
                }
                if (!_visible || Selected != s) return;
                await GameSession.StartAsync(target, identity, XamlRoot,
                    new(LaunchDestinationKind.Server, s.Saved?.Id.ToString("N") ?? address.Canonical, address.Canonical));
                if (_visible) await LoadAsync(s.Saved?.Id, address.Canonical);
                return;
            }
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { _joining = false; }
    }
    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Selected?.Saved is not { } saved) return;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "移除服务器收藏？", Content = saved.Name + "\n" + saved.RawAddress, PrimaryButtonText = "移除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { ServerFavorites.Remove(saved.Id); await LoadAsync(); } catch (Exception ex) { Status.Text = ex.Message; }
    }
    private async void EditFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } choice) return;
        var name = new TextBox { Header = "收藏名称", Text = choice.Name, MaxLength = 160 };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = choice.Saved == null ? "收藏服务器" : "重命名收藏",
            Content = name, PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            if (choice.Saved is { } saved)
            {
                ServerFavorites.Rename(saved.Id, name.Text);
                await LoadAsync(saved.Id);
            }
            else await LoadAsync(ServerFavorites.Save(name.Text, choice.Raw).Id);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}
