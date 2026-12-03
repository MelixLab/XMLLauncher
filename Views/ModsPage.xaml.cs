using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Networking.Connectivity;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

/// <summary>
/// Mod 下载页：Modrinth 搜索 + 加载器/版本筛选 + 一键装进选中的实例（含 required 依赖）。
/// 结果分页：底部「加载更多」或滚到底自动续下一页。
/// </summary>
public sealed partial class ModsPage : Page
{
    private const int PageSize = 25;
    private CancellationTokenSource? _searchCts;
    private bool _loading;
    private bool _active;
    private bool _updatingFilters;
    private bool _requestFailed;
    private bool _firstPage;
    private bool _hasMore;
    private int _total;
    private int _nextSearchOffset;
    private string _errorTitle = "";
    private string _errorMessage = "";
    private (string Query, string? Loader, string? GameVersion, string Sort) _search = ("", null, null, "下载量");
    private ScrollViewer? _scroll;
    public ModsPage()
    {
        InitializeComponent();
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        DetachScroll();
        _scroll = FindScrollViewer(ResultList);
        if (_scroll is not null)
            _scroll.ViewChanged += ResultList_ViewChanged;
        if (_opening)
        {
            _opening = false;
            _ = Guard(OpenEntry);
        }
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _active = false;
        CancelSearch();
        DetachScroll();
    }

    private void DetachScroll()
    {
        if (_scroll is not null)
            _scroll.ViewChanged -= ResultList_ViewChanged;
        _scroll = null;
    }

    private void CancelSearch()
    {
        var cts = _searchCts;
        _searchCts = null;
        cts?.Cancel();
        // 请求自身在 finally 中释放 CTS，避免其仍在使用取消令牌时提前 Dispose。
        _loading = false;
        LoadingRing.IsActive = false;
    }

    private void PageContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double side = e.NewSize.Width < 720 ? 16 : 32;
        ModHeader.Margin = new Thickness(side, e.NewSize.Width < 720 ? 20 : 28, side, 0);
        SearchRow.Margin = new Thickness(side, 12, side, 0);
        FilterHost.Margin = new Thickness(side, 8, side, 0);
        ContextPanel.Margin = new Thickness(side, 0, side, 0);
        ResultBackground.Margin = new Thickness(side, 0, side, 0);
        ResultHeader.Margin = new Thickness(side + 12, 12, side + 12, 8);
        ResultList.Padding = new Thickness(side + 12, 0, side + 12, 12);
        ResultFooter.Margin = new Thickness(side + 12, 10, side + 12, 12);
    }

    /// <summary>ListView 内部才有 ScrollViewer，翻到底部靠它判断。</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv)
            return sv;
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollViewer(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i));
            if (found is not null)
                return found;
        }

        return null;
    }

    private ResourcePageTarget _entry = new("mods");
    private ResourceDraft? _draft;
    private InstanceTarget[] _targets = [];
    private WorldResourceTarget[] _worlds = [];
    private CancellationTokenSource? _visit;
    private InstanceTarget? Target => TargetBox.SelectedIndex >= 0 && TargetBox.SelectedIndex < _targets.Length ? _targets[TargetBox.SelectedIndex] : null;
    private WorldResourceTarget? World => WorldBox.SelectedIndex >= 0 && WorldBox.SelectedIndex < _worlds.Length ? _worlds[WorldBox.SelectedIndex] : null;
    private string Channel => ChannelBox.SelectedIndex switch
    {
        1 => "beta",
        2 => "alpha",
        _ => "release"
    };

    private string? SelectedLoader() => _entry.Route == "mods" ? ModrinthService.LoaderTag(Target?.Loader) : null;
    private bool _opening;
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _entry = e.Parameter as ResourcePageTarget ?? new(e.Parameter as string ?? "mods");
        _active = true;
        _opening = true;
        _visit = new();
        try
        {
            InitializeEntry();
        }
        catch (Exception ex)
        {
            SetActionStatus(ex.Message);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        SaveView();
        _active = false;
        _opening = false;
        _visit?.Cancel();
        _visit?.Dispose();
        _visit = null;
        CancelSearch();
        DetachScroll();
        base.OnNavigatedFrom(e);
    }

    private void Target_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_active && !_updatingFilters)
            SwitchTarget();
    }

    private void World_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_active && !_updatingFilters)
            SwitchTarget(false);
    }

    private void Channel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_active && !_updatingFilters && _draft != null)
            SaveView();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_active || _updatingFilters)
            return;
        _ = SearchAsync(reset: true);
    }

    private void Search_Click(object sender, RoutedEventArgs e) => _ = SearchAsync(reset: true);
    private void More_Click(object sender, RoutedEventArgs e) => _ = SearchAsync(reset: _requestFailed && _firstPage, reuseSearch: true);
    private void Retry_Click(object sender, RoutedEventArgs e) => _ = SearchAsync(reset: true, reuseSearch: true);
    private void SearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SearchAsync(reset: true);
        }
    }

    /// <summary>滚到接近底部就自动续一页。</summary>
    private void ResultList_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_active || _loading || _requestFailed || !_hasMore || ResultList.Items.Count == 0)
            return;
        if (sender is ScrollViewer sv && sv.VerticalOffset >= sv.ScrollableHeight - 120)
            _ = SearchAsync(reset: false);
    }

    private async Task SearchAsync(bool reset, bool reuseSearch = false, bool restoreView = false)
    {
        if (!_active || _entry.Route == "maps")
            return;
        if (_loading && !reset)
            return;
        if (!reset && (!_hasMore || ResultList.Items.Count == 0))
            return;
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        _loading = true;
        _firstPage = reset;
        _requestFailed = false;
        _errorTitle = _errorMessage = "";
        if (reset)
        {
            var previous = _search;
            if (!reuseSearch)
            {
                _search = (SearchBox.Text.Trim(), SelectedLoader(), Target == null || _entry.Route == "modpacks" ? null : ResourceLibrary.Game(Target), (SortBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "相关度");
            }
            if (restoreView || previous != _search)
            {
                UiList.Clear(ResultList);
                _hasMore = false;
            }
        }

        // 后续页和重试始终沿用已提交的条件，编辑尚未提交的关键词不会混入其他结果。
        var search = _search;
        var desiredCount = restoreView ? Math.Max(1, _draft?.ResultCount ?? 0) : 1;
        var desiredOffset = restoreView ? _draft?.Offset ?? 0 : 0;
        UpdateSearchState();
        try
        {
            do
            {
                var page = await ModrinthService.SearchPage(_entry.Route, search.Query, search.Loader,
                    search.GameVersion, search.Sort, _firstPage ? 0 : _nextSearchOffset, PageSize, cts.Token);
                if (!OwnsRequest(cts)) return;
                if (_firstPage)
                {
                    UiList.Clear(ResultList);
                    _nextSearchOffset = 0;
                    _firstPage = false;
                }
                _nextSearchOffset += page.Scanned;
                _total = page.Total;
                _hasMore = page.Scanned > 0 && _nextSearchOffset < _total;
                foreach (var hit in page.Hits)
                    UiList.Add(ResultList, hit);
                UpdateSearchState();
            } while (_hasMore && ResultList.Items.Count < desiredCount);

            if (desiredOffset > 0)
                DispatcherQueue.TryEnqueue(() => _scroll?.ChangeView(null, desiredOffset, null, true));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!OwnsRequest(cts))
                return;
            Log.Error("Modrinth", ex);
            _requestFailed = true;
            (_errorTitle, _errorMessage) = SearchError(ex);
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                _loading = false;
                if (_active)
                    UpdateSearchState();
            }

            cts.Dispose();
        }
    }

    private bool OwnsRequest(CancellationTokenSource cts) => _active && ReferenceEquals(_searchCts, cts) && !cts.IsCancellationRequested;
    private static (string Title, string Message) SearchError(Exception ex)
    {
        if (ex is System.Net.Http.HttpRequestException || ex is OperationCanceledException || ex is TimeoutException)
        {
            try
            {
                var profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile is null || profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.InternetAccess)
                    return ("请检查网络连接", "当前网络可能无法访问互联网。连接网络后可重试本次搜索。");
            }
            catch
            {
            // 系统网络状态仅作提示；读取失败时仍显示原始请求的错误状态。
            }
        }

        if (ex is OperationCanceledException || ex is TimeoutException)
            return ("请求超时", "Modrinth 暂未响应，请稍后重试。");
        if (ex is System.Net.Http.HttpRequestException)
            return ("暂时无法连接 Modrinth", "请检查网络连接，或稍后重试。");
        return ("搜索请求失败", ex.Message);
    }

    private void UpdateSearchState()
    {
        int count = ResultList.Items.Count;
        bool hasItems = count > 0;
        ResultList.IsHitTestVisible = hasItems;
        ResultList.IsTabStop = hasItems;
        ResultHeader.Visibility = Show(_loading || hasItems);
        LoadingRing.IsActive = _loading;
        LoadingRing.Visibility = Show(_loading);
        StatusText.Text = _loading
            ? (hasItems && !_firstPage ? "正在加载更多结果…" : "正在搜索…")
            : $"共 {_total:N0} 个结果" +
              (_search.GameVersion is null ? "" : $" · 游戏版本 {_search.GameVersion}") +
              (_search.Loader is null ? "" : $" · {_search.Loader}");

        bool showState = !hasItems && !_loading;
        ResultState.Visibility = Show(showState);
        if (showState)
        {
            StateIcon.Glyph = _requestFailed ? "\uE783" : "\uE721";
            StateTitle.Text = _requestFailed ? _errorTitle : $"没有找到匹配的{ResourceLibrary.Label(_entry.Route)}";
            StateMessage.Text = _requestFailed ? _errorMessage : "试试其他关键词，或调整筛选条件。";
            RetryButton.Visibility = Show(_requestFailed);
        }

        ResultFooter.Visibility = Show(hasItems && (_hasMore || _requestFailed));
        FootHint.Text = _requestFailed ? _errorMessage : $"已显示 {count:N0} / {_total:N0}";
        MoreButton.Content = _requestFailed ? "重试加载" : "加载更多";
        MoreButton.Visibility = Show(!_loading);
    }
}
