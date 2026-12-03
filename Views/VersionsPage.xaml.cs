using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Windows.Storage;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.ViewManagement;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using LinxLauncher.Models;
using LinxLauncher.Controls;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

public sealed partial class VersionsPage : Page
{
    private const string LibraryTitle = "版本库";
    private readonly UISettings _uiSettings = new();
    private readonly Storyboard _detailEntrance = new() { FillBehavior = FillBehavior.Stop };
    private Storyboard? _paneResize;
    private double _paneTarget;
    private bool _animateSelection;
    private bool _focusListAfterClose;
    private VersionManifest? _manifest;
    private bool _loading;
    private VersionSummary? _selected;
    private LoaderKind _loader = LoaderKind.Vanilla;
    private int _filter; // 0=全部 1=正式版 2=快照
    private bool _installedOnly; // 从主页「管理版本」进来时只看已安装实例
    private bool _initializingFilter;
    private bool _active;
    private bool _subscribed;
    private bool _showingDetail;
    private bool _installing;
    private string? _returnVersionId;
    private CancellationTokenSource? _manifestCts;
    private CancellationTokenSource? _loaderCts;
    private int _manifestRequest;
    private int _loaderRequest;
    private InstanceTarget? _target;
    private VersionDetail? _detail;
    private Task _detailRead = Task.CompletedTask;
    private InstalledComponents? _components;
    private CancellationTokenSource? _detailCts;
    private string? _detailIssue;
    private int _detailGeneration;
    private double _listOffset;
    private bool _wide;
    private string _libraryAtOpen = "";
    private VersionInstallDraft? _draft;
    private ResourcePageTarget? _resourceSource;
    private static string DraftFile => Path.Combine(Paths.AppData, "version-install-draft.json");

    public VersionsPage()
    {
        InitializeComponent();
        ListHeading.Children.Add(_restoreVersions);
        _restoreVersions.Click += Restore_Click;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _active = true;
        UpdateRestoreAction();
        if (!_subscribed)
        {
            AppState.InstalledChanged += OnInstalledChanged;
            _subscribed = true;
        }

        _entryInstance = RouteInstance(e.Parameter);
        _visitDepth = Frame?.BackStackDepth ?? 0;
        _ownsReturnFocus = false;
        if (e.NavigationMode is NavigationMode.Back or NavigationMode.Forward && FindVisit() is { } visit)
        {
            _ownsReturnFocus = true;
            _ = RestoreVisitAsync(visit);
            return;
        }
        OpenRoute(e.Parameter);
    }

    internal void ReselectRoute(object? parameter)
    {
        if (RouteInstance(parameter) is Guid id)
        {
            if (_target?.InstanceId != id) OpenRoute(id);
            return;
        }
        if (parameter is null or string && _resourceSource == null && _installedOnly == (parameter as string == "installed"))
        {
            _beforeResult = null;
            _externalDetail = false;
            if (_showingDetail) ShowList();
            return;
        }
        OpenRoute(parameter);
    }

    public void OpenRoute(object? parameter)
    {
        _beforeResult = null;
        var instance = RouteInstance(parameter);
        _externalDetail = instance.HasValue;
        _libraryAtOpen = Paths.GameDir;
        _resourceSource = parameter as ResourcePageTarget;
        try
        {
            _draft = AtomicJsonStore.ReadRecoverable(DraftFile, VersionDraftJson.Default.VersionInstallDraft).Value;
            if (instance is Guid id)
            {
                var target = AppState.Instances.Capture(id);
                SetMode(true);
                ShowVersion(new VersionSummary { Id = target.VersionId, Installed = true }, target);
                return;
            }
            SetMode(parameter as string == "installed");
        }
        catch (Exception ex) { ShowList(false); MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_active || _initializingFilter || ModeBox.SelectedIndex < 0) return;
        bool installed = ModeBox.SelectedIndex == 1;
        if (_installedOnly == installed) return;
        _beforeResult = null;
        _externalDetail = false;
        SetMode(installed);
    }

    private void SetMode(bool installed, bool requestManifest = true)
    {
        ++_manifestRequest;
        _manifestCts?.Cancel();
        _manifestCts = null;
        _loading = false;
        _installedOnly = installed;
        _initializingFilter = true;
        ModeBox.SelectedIndex = installed ? 1 : 0;
        FilterBox.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        ListTools.ColumnSpacing = installed ? 0 : 8;
        _filter = installed ? 0 : 1;
        FilterBox.SelectedIndex = _filter;
        SearchBox.Text = "";
        _initializingFilter = false;
        ShowList(false);
        if (installed || _manifest != null) ApplyFilter();
        else if (requestManifest) _ = LoadManifestAsync();
        ResumeDraft.Visibility = !installed && _draft != null ? Visibility.Visible : Visibility.Collapsed;
        ResumeDraft.Content = _draft?.ResultId != null ? "打开上次安装的实例" : "继续上次的安装选择";
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // The cached page can receive Unloaded after Back has already reactivated it.
        DeactivatePage();
        base.OnNavigatedFrom(e);
    }

    private void DeactivatePage()
    {
        _restoreWhenReady = null;
        LayoutUpdated -= RestoreAfterLayout;
        _detailEntrance.Stop();
        StopPaneResize();
        _focusListAfterClose = false;
        DetailRing.IsActive = false;
        DetailRing.Visibility = Visibility.Collapsed;
        _active = false;
        if (_subscribed)
        {
            AppState.InstalledChanged -= OnInstalledChanged;
            _subscribed = false;
        }
        ++_manifestRequest;
        _manifestCts?.Cancel();
        _manifestCts = null;
        _loading = false;
        LoadingRing.IsActive = false;
        CancelLoaderRequest();
        CancelDetailRequest();
    }

    private void PageLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyLayout();
    }

    private void ApplyLayout(bool animate = false)
    {
        if (VersionList == null) return;
        double width = PageLayout.ActualWidth;
        if (width <= 0) return;
        double side = width < 720 ? 16 : 32;
        var net = width - 2 * side;
        var scale = Math.Max(1, _uiSettings.TextScaleFactor);
        var list = VersionLibraryLayout.ListWidth(net, scale);
        // 中等宽度仍能同时容纳版本行和一列带操作的加载器卡。
        if (list == 0 && net >= (260 + 350) * scale + 16)
            list = 260 * scale;
        bool listHadFocus = _wide && list == 0 && _showingDetail && XamlRoot is { } root &&
            Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is DependencyObject focused &&
            IsInListPane(focused);
        _wide = list > 0 && _showingDetail;
        PageHeader.Padding = new Thickness(side, 16, side, 0);
        UpdateListPadding(width, DetailViewport.ActualWidth);
        DetailMetadata.Padding = new Thickness(_wide ? 8 : side, 0, side, 0);
        DetailContent.Padding = new Thickness(_wide ? 8 : side, 0, side, 24);
        if (listHadFocus) VersionBreadcrumb.FocusParent();

        var target = _showingDetail ? (_wide ? width - list - side : width) : 0;
        if (_showingDetail) DetailHost.Width = target;
        if (_paneResize != null && target == _paneTarget) return;
        var from = DetailViewport.Visibility == Visibility.Visible ? Math.Clamp(DetailViewport.ActualWidth, 0, width) : 0;
        StopPaneResize();
        _paneTarget = target;
        if (animate && IsLoaded && WindowAppearance.NavigateWithMotion && Math.Abs(target - from) > 1)
        {
            DetailViewport.Width = from;
            ListViewHost.Visibility = DetailViewport.Visibility = Visibility.Visible;
            var resize = new Storyboard();
            var animation = new DoubleAnimation
            {
                From = from, To = target, EnableDependentAnimation = true,
                Duration = TimeSpan.FromMilliseconds(180 + 180 * WindowAppearance.MotionAmount),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(animation, DetailViewport);
            Storyboard.SetTargetProperty(animation, "Width");
            resize.Children.Add(animation);
            resize.Completed += (_, _) =>
            {
                if (_paneResize != resize) return;
                StopPaneResize();
                FinishPaneLayout();
            };
            _paneResize = resize;
            resize.Begin();
        }
        else FinishPaneLayout();
    }

    private void StopPaneResize()
    {
        var resize = _paneResize;
        _paneResize = null;
        resize?.Stop();
    }

    private void FinishPaneLayout()
    {
        DetailViewport.Width = _paneTarget;
        UpdateListPadding(PageLayout.ActualWidth, _paneTarget);
        ListViewHost.Visibility = _wide || !_showingDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailViewport.Visibility = _showingDetail ? Visibility.Visible : Visibility.Collapsed;
        if (!_focusListAfterClose || _showingDetail) return;
        _focusListAfterClose = false;
        var generation = _detailGeneration;
        DispatcherQueue.TryEnqueue(() => { if (_active && generation == _detailGeneration) RestoreListFocus(); });
    }

    private void DetailViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ViewportClip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        UpdateListPadding(PageLayout.ActualWidth, e.NewSize.Width);
    }

    private void UpdateListPadding(double width, double paneWidth)
    {
        double side = width < 720 ? 16 : 32;
        double right = Math.Round(side - (side - 8) * Math.Clamp(paneWidth / Math.Max(1, width / 2), 0, 1));
        if (ListHeader.Padding.Left == side && ListHeader.Padding.Right == right) return;
        ListHeader.Padding = new Thickness(side, 0, right, 0);
        VersionList.Padding = new Thickness(side, 0, right, 24);
    }

    private bool IsInListPane(DependencyObject element)
    {
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node == ListViewHost) return true;
        return false;
    }

    private void ListHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var available = e.NewSize.Width - ListHeader.Padding.Left - ListHeader.Padding.Right;
        bool narrow = available < 440 * _uiSettings.TextScaleFactor;
        ListHeader.RowSpacing = narrow ? 6 : 0;
        ListHeader.ColumnSpacing = narrow ? 0 : 8;
        Grid.SetColumnSpan(ListHeading, narrow ? 2 : 1);
        Grid.SetColumn(ListTools, narrow ? 0 : 1);
        Grid.SetRow(ListTools, narrow ? 1 : 0);
        Grid.SetColumnSpan(ListTools, narrow ? 2 : 1);
    }

    private void InstallLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 360 * _uiSettings.TextScaleFactor;
        InstallLayout.RowSpacing = narrow ? 8 : 0;
        InstallLayout.ColumnSpacing = narrow ? 0 : 12;
        InstallLayout.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(InstallActions, narrow ? 1 : 0);
        Grid.SetColumn(InstallActions, narrow ? 0 : 1);
        InstallActions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void OnInstalledChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_active) return;
        ApplyFilter();
        if (_showingDetail && _selected is not null)
        {
            if (_target != null && AppState.Instances.FindInstalled(_target.LibraryRoot.FullPath, _target.VersionId)?.InstanceId != _target.InstanceId)
            {
                ShowList();
                return;
            }
            if (_target != null) LoadInstance(_target);
            UpdateInstallAction();
        }
    });

    // ================= 清单 =================
    private async Task LoadManifestAsync(bool force = false)
    {
        if (!_active) return;
        _manifestCts?.Cancel();
        var cts = new CancellationTokenSource();
        _manifestCts = cts;
        int request = ++_manifestRequest;
        _loading = true;
        LoadingRing.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        VersionList.Visibility = Visibility.Collapsed;

        try
        {
            var manifest = await AppState.Versions.GetManifestAsync(force, cts.Token);
            if (!_active || request != _manifestRequest || cts.IsCancellationRequested) return;
            _manifest = manifest;
            _loading = false;
            ApplyFilter();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_active || request != _manifestRequest) return;
            Log.Error("Manifest", ex);
            ErrorText.Text = "版本清单获取失败，检查网络后重试。\n" + FirstLine(ex.Message);
            ErrorPanel.Visibility = Visibility.Visible;
            VersionList.Visibility = Visibility.Collapsed;
        }
        finally
        {
            if (request == _manifestRequest)
            {
                _manifestCts = null;
                _loading = false;
                LoadingRing.IsActive = false;
                LoadingRing.Visibility = Visibility.Collapsed;
            }
            cts.Dispose();
        }
    }

    private void ApplyFilter()
    {
        List<VersionSummary> list;
        var keyword = SearchBox.Text?.Trim();
        if (_installedOnly)
        {
            // 本地加载器实例不存在于远程清单，也不应依赖网络请求成功。
            // 不调用 RefreshInstalled，避免 InstalledChanged 递归。
            list = AppState.Installed
                .Where(v => string.IsNullOrEmpty(keyword) || v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .Select(v => new VersionSummary
                {
                    Id = v.Id,
                    Type = string.IsNullOrEmpty(v.BaseVersion) ? v.Type : "release",
                    ReleaseTime = v.LastWrite,
                    Installed = true
                })
                .ToList();
        }
        else
        {
            if (_manifest is null || _loading) return;
            var installed = AppState.Installed.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var v in _manifest.Versions) v.Installed = installed.Contains(v.Id);
            IEnumerable<VersionSummary> query = _manifest.Versions;
            if (!string.IsNullOrEmpty(keyword))
                query = query.Where(v => v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (_filter == 1) query = query.Where(v => v.IsRelease);
            else if (_filter == 2) query = query.Where(v => v.IsSnapshot);
            list = query.ToList();
        }

        UiList.Fill(VersionList, list);
        if (_showingDetail) VersionList.SelectedItem = list.FirstOrDefault(v => v.Id == _selected?.Id);
        ErrorPanel.Visibility = Visibility.Collapsed;
        LoadingRing.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        VersionList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _installedOnly && string.IsNullOrEmpty(keyword)
            ? "还没有已安装的版本。切换到“获取版本”可安装第一个实例。"
            : "没有找到匹配的版本。";
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_active || _initializingFilter || SearchBox is null) return;
        ApplyFilter();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingFilter || !_active || FilterBox.SelectedIndex < 0) return;
        _filter = FilterBox.SelectedIndex;

        if (_manifest is null && !_loading) _ = LoadManifestAsync();
        else ApplyFilter();
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => _ = LoadManifestAsync(true);

    // ================= 选中 =================
    private void Version_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_active || e.ClickedItem is not VersionSummary version) return;
        try
        {
            var target = _installedOnly ? AppState.Instances.FindInstalled(Paths.GameDir, version.Id) ?? throw new IOException("实例已移走，请刷新。") : null;
            _externalDetail = false;
            _beforeResult = null;
            ShowVersion(version, target);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private void ShowVersion(VersionSummary version, InstanceTarget? target, bool restoreDraft = false, LoaderKind? restoreLoader = null, string? restoreBuild = null)
    {
        if (ListViewHost.Visibility == Visibility.Visible) _listOffset = ListViewer()?.VerticalOffset ?? 0;
        CancelLoaderRequest();
        _selected = version;
        _target = target;
        _returnVersionId = version.Id;
        _loader = restoreLoader ?? (restoreDraft && _draft != null ? _draft.Loader : LoaderKind.Vanilla);
        _components = null;
        _detail = null;
        _detailIssue = null;
        UiList.Clear(LoaderVersionBox);
        LoaderVersionPanel.Visibility = Visibility.Collapsed;
        if (DetailScroll.IsLoaded && DetailScroll.VerticalOffset > 0) DetailScroll.ChangeView(null, 0, null, true);
        VersionBreadcrumb.ParentTitle = _externalDetail && Frame?.CanGoBack == true ? string.Empty : LibraryTitle;
        VersionBreadcrumb.CurrentTitle = target?.DisplayName ?? version.Id;
        VersionList.SelectedItem = VersionList.Items.OfType<VersionSummary>().FirstOrDefault(v => v.Id == version.Id);
        _detailEntrance.Stop();
        _animateSelection = _showingDetail && restoreLoader == null;
        _showingDetail = true;
        _focusListAfterClose = false;
        DetailViewport.IsHitTestVisible = true;
        SetDetailLoading(true);
        DetailErrorPanel.Visibility = Visibility.Collapsed;
        ApplyLayout(animate: restoreLoader == null);
        UpdateCards();
        LoadInstance(target);
        UpdateInstallAction();
        UpdateSummary();
        if (!_wide && IsLoaded && restoreLoader == null) VersionBreadcrumb.FocusParent();
        _detailRead = ReadDetailAsync(version, restoreBuild ?? (restoreDraft ? _draft?.Build : null));
    }

    private void SetDetailLoading(bool loading)
    {
        DetailHost.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        DetailRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        DetailRing.IsActive = loading;
    }

    private void RetryDetail_Click(object sender, RoutedEventArgs e)
    {
        if (_active && _selected is { } version)
            ShowVersion(version, _target, restoreLoader: _loader);
    }

    private void AnimateDetail()
    {
        _detailEntrance.Stop();
        if (!IsLoaded || !WindowAppearance.NavigateWithMotion) return;

        var strength = WindowAppearance.MotionAmount;
        var duration = new Duration(TimeSpan.FromMilliseconds(140 + 100 * strength));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slide = new DoubleAnimation { From = 32 * strength, To = 0, Duration = duration, EasingFunction = ease };
        var fade = new DoubleAnimation { From = 1 - .8 * strength, To = 1, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(slide, DetailOffset);
        Storyboard.SetTargetProperty(slide, "X");
        Storyboard.SetTarget(fade, DetailHost);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _detailEntrance.Children.Clear();
        _detailEntrance.Children.Add(slide);
        _detailEntrance.Children.Add(fade);
        _detailEntrance.Begin();
    }

    private void CancelDetailRequest()
    {
        ++_detailGeneration;
        _detailCts?.Cancel();
        _detailCts = null;
    }

    private async Task ReadDetailAsync(VersionSummary version, string? requestedBuild)
    {
        CancelDetailRequest();
        using var pending = new CancellationTokenSource();
        _detailCts = pending;
        var generation = _detailGeneration;
        var target = _target;
        DetailMeta.Text = target?.GameRoot.FullPath ?? version.TypeLabel;
        try
        {
            VersionDetail detail;
            InstalledComponents? components = null;
            if (target != null)
            {
                var resolved = await AppState.Versions.ResolveAsync(target, pending.Token);
                detail = resolved.Detail;
                components = InstalledComponents.Read(resolved);
            }
            else detail = await AppState.Versions.GetVersionJsonAsync(version.Id, pending.Token);
            if (generation != _detailGeneration || !_active) return;
            _detail = detail;
            _components = components;
            if (components != null) _loader = components.Kind;
            if (target != null)
            {
                var overrides = AppState.Instances.GetOverrides(target) ?? new();
                _ = ShowEffectiveJavaAsync(target, detail, overrides.JavaHome ?? AppState.Settings.JavaHome,
                    EffectiveText(overrides, AppState.Settings), _effectiveRequest);
            }
            _detailIssue = components?.Issue;
            DetailMeta.Text = target == null ? version.TypeLabel :
                $"{components!.Base} · {KindName(_loader)} {components.Build}".TrimEnd() + $"\n{target.GameRoot.FullPath}";
            UpdateCards();
            SetDetailLoading(false);
            if (_animateSelection) AnimateDetail();
            if (_loader != LoaderKind.Vanilla) await RefreshLoaderVersionsAsync(requestedBuild);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation != _detailGeneration) return;
            _detailIssue = FirstLine(ex.Message);
            DetailErrorMessage.Text = $"读取版本详情失败：{_detailIssue}";
            DetailErrorPanel.Visibility = Visibility.Visible;
            SetDetailLoading(false);
        }
        finally { if (generation == _detailGeneration) { _detailCts = null; UpdateSummary(); } }
    }

    private void UpdateCards()
    {
        SelectLoaderCard(_loader switch { LoaderKind.Fabric => CardFabric, LoaderKind.Forge => CardForge, LoaderKind.NeoForge => CardNeoForge, LoaderKind.Quilt => CardQuilt, _ => CardVanilla });
        foreach (var card in new[] {CardVanilla, CardFabric, CardForge, CardNeoForge, CardQuilt}) card.IsEnabled = _target == null;
    }

    private void ShowList(bool restoreFocus = true)
    {
        _detailEntrance.Stop();
        bool wasOpen = _showingDetail;
        CancelDetailRequest();
        CancelLoaderRequest();
        _selected = null;
        _target = null;
        _detail = null;
        _components = null;
        _showingDetail = false;
        _focusListAfterClose = restoreFocus;
        DetailViewport.IsHitTestVisible = false;
        DetailRing.IsActive = false;
        DetailRing.Visibility = Visibility.Collapsed;
        VersionBreadcrumb.ParentTitle = string.Empty;
        VersionBreadcrumb.CurrentTitle = LibraryTitle;
        ApplyLayout(animate: wasOpen && restoreFocus);
    }

    private ScrollViewer? ListViewer() => FindScroll(VersionList);
    private static ScrollViewer? FindScroll(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindScroll(VisualTreeHelper.GetChild(node,i)) is { } child) return child;
        return null;
    }

    private void RestoreListFocus()
    {
        var previous = VersionList.Items.OfType<VersionSummary>().FirstOrDefault(v => v.Id == _returnVersionId);
        if (previous is null || VersionList.Visibility != Visibility.Visible)
        {
            SearchBox.Focus(FocusState.Programmatic);
            return;
        }
        ListViewer()?.ChangeView(null, _listOffset, null, true);
        VersionList.UpdateLayout();
        if (VersionList.ContainerFromItem(previous) == null) VersionList.ScrollIntoView(previous);
        VersionList.UpdateLayout();
        if (VersionList.ContainerFromItem(previous) is ListViewItem item)
            item.Focus(FocusState.Programmatic);
        else VersionList.Focus(FocusState.Programmatic);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_beforeResult is { } visit) _ = RestoreVisitAsync(visit);
        else if (_externalDetail && Frame?.CanGoBack == true) Frame.GoBack();
        else ShowList();
    }

    /// <summary>把某张加载器卡片点亮，其余恢复常态。</summary>
    private void SelectLoaderCard(ToggleButton card)
    {
        foreach (var b in new[] { CardVanilla, CardFabric, CardForge, CardNeoForge, CardQuilt })
        {
            b.IsChecked = b == card;
        }

    }

    // ================= 实例设置 =================

    private int _effectiveRequest;

    private void LoadInstance(InstanceTarget? target)
    {
        var visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        InstanceSectionTitle.Visibility = InstancePanel.Visibility = InstanceInfoTitle.Visibility = InstanceInfoPanel.Visibility = visibility;
        PlayButton.Visibility = OpenModsButton.Visibility = RepairButton.Visibility = DeleteButton.Visibility = visibility;

        var request = ++_effectiveRequest;
        if (target == null) return;
        try
        {
            var overrides = AppState.Instances.GetOverrides(target) ?? new();
            var values = EffectiveText(overrides, AppState.Settings);
            EffectiveValues.Text = values;
            if (_detail != null) _ = ShowEffectiveJavaAsync(target, _detail, overrides.JavaHome ?? AppState.Settings.JavaHome, values, request);
            var local = AppState.Installed.FirstOrDefault(v => v.Directory.Equals(target.VersionRoot.FullPath, StringComparison.OrdinalIgnoreCase));
            SizeValue.Text = local?.SizeText ?? "—";
            ModCountValue.Text = SavesValue.Text = "…";
            _ = ReadInstanceCountsAsync(target, request);
        }
        catch (Exception ex) { ModCountValue.Text = SavesValue.Text = FirstLine(ex.Message); }
    }

    private async Task ReadInstanceCountsAsync(InstanceTarget target, int request)
    {
        try
        {
            var counts = await Task.Run(() =>
            {
                var mods = RootAccess.Child(target.GameRoot, "mods");
                var saves = RootAccess.Child(target.GameRoot, "saves");
                return (Mods: Directory.Exists(mods) ? Directory.EnumerateFiles(mods, "*.jar").Count() : 0,
                    Saves: Directory.Exists(saves) ? Directory.EnumerateDirectories(saves).Count() : 0);
            });
            if (!_active || request != _effectiveRequest || _target != target) return;
            ModCountValue.Text = $"{counts.Mods} 个";
            SavesValue.Text = $"{counts.Saves} 个";
        }
        catch (Exception ex)
        {
            if (_active && request == _effectiveRequest && _target == target)
                ModCountValue.Text = SavesValue.Text = FirstLine(ex.Message);
        }
    }

    private async Task ShowEffectiveJavaAsync(InstanceTarget target, VersionDetail detail, string? home, string values, int request)
    {
        var requirement = JavaService.Requirement(detail, target.Loader);
        string message;
        try { message = (await Task.Run(() => JavaService.Select(requirement, home))).Message; }
        catch (Exception ex) { message = FirstLine(ex.Message); }
        if (_active && request == _effectiveRequest && _target?.InstanceId == target.InstanceId && ReferenceEquals(_detail, detail))
            EffectiveValues.Text = $"{values}\n本次运行时　{message}";
    }

    private readonly Button _restoreVersions = new() { Content = "恢复已移除的实例", Margin = new Thickness(0, 8, 0, 0) };

    private void UpdateRestoreAction()
    {
        var readable = AppState.Instances.TryListRemovals(out var entries, out _);
        _restoreVersions.Content = readable ? "恢复已移除的实例" : "查看实例登记问题";
        _restoreVersions.Visibility = !readable || entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        try
        {
            var target = _target ?? throw new IOException("实例已变更，请刷新后重试。");
            var preview = await AppState.Instances.PreviewRemovalAsync(target, default);
            var inside = preview.InsideVersion;
            var details = new List<string>
            {
                $"版本目录　{target.VersionRoot.FullPath}",
                $"目录内有 {inside.Worlds} 个存档目录、{inside.Mods} 个 Mod、{inside.Screenshots} 张截图，共 {inside.Files} 个文件。",
                $"游戏数据目录　{target.GameRoot.FullPath}"
            };
            if (target.GameRoot.RootId != target.VersionRoot.RootId)
                details.Add($"版本目录外保留 {preview.OutsideVersion.Worlds} 个存档目录、{preview.OutsideVersion.Mods} 个 Mod、{preview.OutsideVersion.Screenshots} 张截图。");
            if (preview.SharedWith.Count > 0) details.Add("共用游戏数据的其他实例　" + string.Join("、", preview.SharedWith));
            details.Add("可恢复移除将版本目录移至　" + preview.RecoveryPath);
            details.Add("仅解除登记会保留本地文件。");
            details.AddRange(preview.Blockers);
            var confirm = new ContentDialog { XamlRoot = XamlRoot, Title = $"移除 {target.DisplayName}？",
                Content = new ScrollViewer { MaxHeight = 360, Content = new TextBlock { Text = string.Join("\n\n", details), TextWrapping = TextWrapping.Wrap } },
                PrimaryButtonText = "可恢复移除", IsPrimaryButtonEnabled = preview.Blockers.Count == 0,
                SecondaryButtonText = "仅解除登记", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            FontService.ApplyToDialog(confirm);
            var answer = await confirm.ShowAsync();
            if (answer == ContentDialogResult.None) return;
            await AppState.Instances.RemoveAsync(preview, answer == ContentDialogResult.Primary ? RemovalMode.RecoverableMove : RemovalMode.UnregisterOnly, default);
            AppState.RefreshInstalled();
            ShowList();
            MainWindow.Instance?.Toast(answer == ContentDialogResult.Primary ? "已移入恢复目录" : "已解除登记，本地文件已保留");
        }
        catch (Exception ex) { MainWindow.Instance?.Toast("移除失败：" + FirstLine(ex.Message), true); }
        finally { UpdateRestoreAction(); }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!AppState.Instances.TryListRemovals(out _, out var issue))
            {
                var diagnostic = new ContentDialog { XamlRoot = XamlRoot, Title = "实例登记需要核对",
                    Content = new TextBlock { Text = issue, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                    PrimaryButtonText = "打开登记目录", SecondaryButtonText = "重新检查", CloseButtonText = "关闭" };
                FontService.ApplyToDialog(diagnostic);
                var choice = await diagnostic.ShowAsync();
                if (choice == ContentDialogResult.Primary)
                    await Windows.System.Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(Paths.AppData));
                if (choice == ContentDialogResult.Secondary) AppState.RefreshInstalled();
                return;
            }
            AppState.Instances.ReconcileInterrupted();
            var entries = AppState.Instances.ListRemovals();
            if (entries.Count == 0) { UpdateRestoreAction(); return; }
            var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Header = "待恢复实例" };
            foreach (var entry in entries) list.Items.Add($"{entry.Target.DisplayName} · {entry.CreatedAt.ToLocalTime():g}");
            var location = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var name = new TextBox { Header = "恢复后的版本目录名" };
            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedIndex < 0) return;
                var selected = entries[list.SelectedIndex];
                location.Text = selected.Mode == RemovalMode.UnregisterOnly ? selected.Target.VersionRoot.FullPath : selected.RecoveryPath;
                name.Text = selected.RestoreVersionId ?? selected.Target.VersionId;
                name.IsReadOnly = selected.Mode == RemovalMode.UnregisterOnly || selected.Phase == RemovalPhase.Restoring;
            };
            list.SelectedIndex = 0;
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(list); panel.Children.Add(location); panel.Children.Add(name);
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "恢复已移除的实例", Content = panel,
                PrimaryButtonText = "恢复", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            FontService.ApplyToDialog(dialog);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var restored = await AppState.Instances.RestoreAsync(entries[list.SelectedIndex].RemovalId, name.Text.Trim(), default);
            AppState.RefreshInstalled();
            if (_active) OpenRoute(restored.InstanceId);
            MainWindow.Instance?.Toast("已恢复 " + restored.DisplayName);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast("恢复失败：" + FirstLine(ex.Message), true); }
        finally { UpdateRestoreAction(); }
    }

    /// <summary>
    /// 校验并修复：重扫这个版本的客户端 / 依赖库 / 资源对象，缺哪个补哪个。
    /// 主菜单灰底、界面英文就是资源对象缺了一大片导致的。
    /// </summary>
    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (_target is not { } target) return;
        try
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = $"检查 {target.DisplayName}",
                Content = "快速检查核对缺失文件与大小。深度检查还会核对可用的内容摘要。",
                PrimaryButtonText = "快速检查并修复", SecondaryButtonText = "深度检查并修复", CloseButtonText = "取消" };
            FontService.ApplyToDialog(dialog);
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            InstanceCatalog.ValidateCurrent(target);
            var pending = AppState.Installer.RepairAsync(target, choice == ContentDialogResult.Primary ? GameCheckMode.Quick : GameCheckMode.Deep, null, default);
            MainWindow.Instance?.NavigateTo("downloads");
            var result = await pending;
            MainWindow.Instance?.Toast(result.Summary);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private void OpenMods_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;

        if (_target == null) return;
        var dir = RootAccess.Child(_target.GameRoot, "mods");

        try
        {
            InstanceCatalog.ValidateCurrent(_target);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("OpenMods", ex);
        }
    }

    private void UpdateInstallAction()
    {
        if (_selected is null) return;
        bool installed = _target != null;
        LoaderChoices.Visibility = LoaderChoiceTitle.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        InstallButton.Content = installed ? "重新安装" : "下载并安装";
    }

    // ================= 加载器 =================
    private async void LoaderCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton card || card.Tag is not string tag) return;

        SelectLoaderCard(card);

        if (!IsLoaded || _selected is null) return;

        _loader = tag switch
        {
            "forge" => LoaderKind.Forge,
            "fabric" => LoaderKind.Fabric,
            "neoforge" => LoaderKind.NeoForge,
            "quilt" => LoaderKind.Quilt,
            _ => LoaderKind.Vanilla
        };

        await RefreshLoaderVersionsAsync();
    }

    private void CancelLoaderRequest()
    {
        ++_loaderRequest;
        _loaderCts?.Cancel();
        _loaderCts = null;
        LoaderRing.IsActive = false;
        LoaderRing.Visibility = Visibility.Collapsed;
        LoaderRetryButton.Visibility = Visibility.Collapsed;
    }

    private async Task RefreshLoaderVersionsAsync(string? preferredBuild = null)
    {
        CancelLoaderRequest();
        if (!_active || !_showingDetail || _selected is null) return;
        UiList.Clear(LoaderVersionBox);
        LoaderHint.Visibility = Visibility.Collapsed;
        if (_loader == LoaderKind.Vanilla)
        {
            LoaderVersionPanel.Visibility = Visibility.Collapsed;
            UpdateSummary();
            return;
        }

        var row = _selected;
        var game = _components?.Base ?? row.Id;
        var kind = _loader;
        var cts = new CancellationTokenSource();
        _loaderCts = cts;
        int request = _loaderRequest;
        bool IsCurrent() => _active && request == _loaderRequest && _showingDetail
            && ReferenceEquals(_selected, row) && _loader == kind;

        LoaderVersionPanel.Visibility = Visibility.Visible;
        LoaderVersionBox.IsEnabled = false;
        LoaderRing.Visibility = Visibility.Visible;
        LoaderRing.IsActive = true;
        UpdateSummary();
        try
        {
            var list = await AppState.Loaders.GetAvailableAsync(kind, game, cts.Token);
            if (!IsCurrent() || cts.IsCancellationRequested) return;
            LoaderVersionBox.DisplayMemberPath = "Name";
            UiList.Fill(LoaderVersionBox, list);
            if (list.Count > 0)
            {
                var expected = _components?.Build ?? preferredBuild;
                LoaderVersionBox.SelectedItem = expected == null ? list.FirstOrDefault(l => l.IsStable) ?? list[0] : list.FirstOrDefault(l => l.Name == expected);
                if (expected != null && LoaderVersionBox.SelectedItem == null)
                {
                    LoaderHint.Text = $"原构建 {expected} 不在可安装清单中，请检查文件或选择新目标。";
                    LoaderHint.Visibility = Visibility.Visible;
                }
            }
            else
            {
                LoaderHint.Text = $"该版本暂时没有可用的 {KindName(kind)} 构建，换个加载器试试。";
                LoaderHint.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            Log.Error($"Loader {kind}", ex);
            LoaderHint.Text = $"{KindName(kind)} 版本列表获取失败：{FirstLine(ex.Message)}";
            LoaderHint.Visibility = Visibility.Visible;
            LoaderRetryButton.Visibility = Visibility.Visible;
        }
        finally
        {
            if (IsCurrent())
            {
                _loaderCts = null;
                LoaderRing.IsActive = false;
                LoaderRing.Visibility = Visibility.Collapsed;
                LoaderVersionBox.IsEnabled = _target == null && LoaderVersionBox.Items.Count > 0;
                UpdateSummary();
            }
            cts.Dispose();
        }
    }

    private void LoaderRetry_Click(object sender, RoutedEventArgs e) => _ = RefreshLoaderVersionsAsync();

    private void LoaderVersion_Changed(object sender, SelectionChangedEventArgs e) => UpdateSummary();

    private void UpdateSummary()
    {
        if (_selected is null) return;

        string game = _components?.Base ?? _selected.Id;
        var build = LoaderVersionBox.SelectedItem as LoaderVersion;
        var java = _detail == null ? null : JavaService.Requirement(_detail, KindName(_loader));
        InstallSummary.Text = $"{game} · {KindName(_loader)} {build?.Name}".TrimEnd();
        InstallHint.Text = java?.Major > 0 ? $"需要 Java {java.Major} · {java.Architecture}" : "Java 要求待确认";
        InstallButton.IsEnabled = !_installing && _detail != null && _detailIssue == null && (_loader == LoaderKind.Vanilla || build != null);
        WarnBar.IsOpen = _detailIssue != null && DetailErrorPanel.Visibility != Visibility.Visible;
        WarnBar.Visibility = WarnBar.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        WarnBar.Message = _detailIssue ?? "";
    }

    private static string KindName(LoaderKind k) => k switch
    {
        LoaderKind.Forge => "Forge",
        LoaderKind.NeoForge => "NeoForge",
        LoaderKind.Fabric => "Fabric",
        LoaderKind.Quilt => "Quilt",
        _ => "原版"
    };

    // ================= 安装 =================
    private async void ImportPack_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
            picker.FileTypeFilter.Add(".mrpack"); picker.FileTypeFilter.Add(".zip");
            if (await picker.PickSingleFileAsync() is { } file && _active)
                MainWindow.Instance?.NavigateTo("modpacks", new ResourcePageTarget("modpacks", LocalFile: file.Path));
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(FirstLine(ex.Message), true); }
    }

    private static string FirstLine(string s)
    {
        var line = s.Split('\n').FirstOrDefault()?.Trim() ?? s;
        return line.Length > 100 ? line[..100] + "…" : line;
    }
}
