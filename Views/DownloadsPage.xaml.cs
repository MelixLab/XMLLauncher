using System.Linq;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using LinxLauncher.Services;

namespace LinxLauncher.Views;

public sealed partial class DownloadsPage : Page
{
    private bool _isLoaded;
    private int _refreshQueued;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private IReadOnlyList<DownloadTaskState> _previous = [];
    private bool _reading, _plansLoaded;
    private string? _readError;

    public DownloadsPage()
    {
        InitializeComponent();
        _poll.Tick += (_, _) => RefreshPlans();
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isLoaded) return;
        _isLoaded = true;
        _plansLoaded = false;
        _readError = null;
        AppState.Downloads.ActiveChanged += OnActiveChanged;
        DownloadTasks.Changed += OnActiveChanged;
        _poll.Start();
        Refresh();
        FontService.Apply(this);
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _poll.Stop();
        DownloadTasks.Changed -= OnActiveChanged;
        AppState.Downloads.ActiveChanged -= OnActiveChanged;
    }

    private void OnActiveChanged()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (_isLoaded) Refresh();
        })) Interlocked.Exchange(ref _refreshQueued, 0);
    }

    private void Refresh()
    {
        RefreshPlans();
        var running = AppState.Downloads.Jobs.Where(job => job.IsRunning).ToList();
        var history = AppState.Downloads.Jobs.Where(job => job.IsFinished).ToList();

        UiList.Fill(RunningList, running);
        UiList.Fill(HistoryList, history);
        RunningTitle.Text = $"正在进行（{running.Count}）";
        RunningPanel.Visibility = running.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryPanel.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateListState();

        // DataTemplate 里的标题是填充后才实例化的，页面级的 FontService.Apply
        // 扫不到它们（那时视觉树里还没有这些元素），所以填完要再补一次。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded) return;
            FontService.Apply(RunningList);
            FontService.Apply(HistoryList);
        });
    }

    private void UpdateListState()
    {
        bool hasTasks = RunningList.Items.Count > 0 || HistoryList.Items.Count > 0 || PlanList.Items.Count > 0;
        bool empty = _plansLoaded && _readError == null && !hasTasks;
        TaskScroll.Visibility = hasTasks ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = hasTasks ? Visibility.Collapsed : Visibility.Visible;
        ReadError.Text = _readError ?? "";
        ReadError.Visibility = _readError != null ? Visibility.Visible : Visibility.Collapsed;
        StateText.Text = _readError != null ? "无法读取下载任务" : empty ? "当前没有下载任务" : "正在读取下载任务…";
        StateIcon.Glyph = _readError == null ? "\uE896" : "\uE7BA";
        VersionsButton.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = _readError == null ? Visibility.Collapsed : Visibility.Visible;
        ClearButton.Visibility = HistoryList.Items.Count > 0 || _previous.Any(s => s.Phase is DownloadPhase.Completed or DownloadPhase.Canceled)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => RefreshPlans();

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ContentGrid is not null)
            ContentGrid.Padding = e.NewSize.Width < 720
                ? new Thickness(16, 20, 16, 24)
                : new Thickness(32, 28, 32, 24);
    }

    private async void RefreshPlans()
    {
        if (_reading || !_isLoaded) return;
        _reading = true;
        try
        {
            var states = await Task.Run(() =>
            {
                var tasks = AppState.Downloads.PersistentTasks;
                if (tasks.Count == 0 && WorldArchive.Attributes(Path.Combine(Paths.AppData, "download-tasks")) is { } attributes &&
                    !attributes.HasFlag(FileAttributes.Directory)) throw new IOException("下载任务位置不是文件夹。");
                return tasks;
            });
            if (!_isLoaded) return;
            bool changed = !states.SequenceEqual(_previous);
            if (changed)
            {
                UiList.Fill(PlanList, states.Select(s => new DownloadTaskRow(s)));
                _previous = states;
            }
            if (!_plansLoaded || _readError != null || changed)
            {
                _plansLoaded = true;
                _readError = null;
                UpdateListState();
            }
        }
        catch (Exception ex)
        {
            if (_isLoaded && _readError != ex.Message)
            {
                _readError = ex.Message;
                UpdateListState();
            }
        }
        finally { _reading = false; }
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        try { await Task.Run(AppState.Downloads.ClearPersistentHistory); AppState.Downloads.ClearFinished(); }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }

    private async void ResumePlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row }) return;
        try { await DownloadTasks.RunAsync(row.State.TaskId); }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }
    private void PausePlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row }) return;
        try { DownloadTasks.Pause(row.State.TaskId); } catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }
    private async void CancelPlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row }) return;
        try
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "取消此任务？", Content = row.Title,
                PrimaryButtonText = "取消任务", CloseButtonText = "保留任务", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) DownloadTasks.Cancel(row.State.TaskId);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }
    private async void SupplyPlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row } || row.State.FileId == null) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
            picker.FileTypeFilter.Add("*");
            if (await picker.PickSingleFileAsync() is { } file)
            {
                await DownloadTasks.SupplyAsync(row.State.TaskId, row.State.FileId, file.Path);
                await DownloadTasks.RunAsync(row.State.TaskId);
            }
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }
    private async void RebindPlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row }) return;
        try
        {
            var plan = DownloadTasks.ReadPlan(row.State.TaskId);
            var current = plan.Target == null ? null : AppState.Instances.Capture(plan.Target.InstanceId);
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "确认任务的新位置", Content = $"{plan.Title}\n{plan.Root.FullPath} → {folder.Path}",
                PrimaryButtonText = "关联此位置", CloseButtonText = "返回", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) await Task.Run(() => DownloadTasks.RebindAsync(plan.TaskId, RootAccess.Inspect(folder.Path), current));
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }
    private async void ReleasePlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row }) return;
        try
        {
            await ToolsPage.ConfirmCacheCleanupAsync(XamlRoot, row.State.TaskId);
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }
    private async void OpenPlan_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DownloadTaskRow row }) return;
        try
        {
            if (!DownloadTasks.Completed(row.State.TaskId))
                throw new IOException("任务尚未完成，请在下载管理查看状态。");
            var plan = DownloadTasks.ReadPlan(row.State.TaskId);
            if (plan.Kind == "resources" && plan.ReturnRoute == "datapacks")
            {
                var scope = ResourceDownloadAdapter.Intent(plan).Scope;
                if (plan.Target is not { } target || scope.Target?.InstanceId != target.InstanceId || scope.WorldId is not Guid worldId)
                    throw new IOException("此数据包记录缺少原实例或世界的登记信息。");
                var current = AppState.Instances.Capture(target.InstanceId);
                if (!WorldResourceService.ListWorlds(current).Any(world => world.WorldId == worldId))
                    throw new IOException($"此前选择的世界已不在实例「{current.DisplayName}」中。");
                MainWindow.Instance?.NavigateTo("datapacks", new ResourcePageTarget("datapacks", current.InstanceId, worldId, TaskId: plan.TaskId));
                return;
            }
            if (plan.Target != null) InstanceCatalog.ValidateCurrent(plan.Target);
            string path = RootAccess.Child(plan.Root, "");
            if (plan.Kind == "game")
            {
                MainWindow.Instance?.NavigateTo("versions", GameDownloadAdapter.Result(plan.TaskId).InstanceId);
                return;
            }
            if (plan.ReturnRoute is "mods" or "resourcepacks" or "shaders" or "datapacks" or "modpacks")
            {
                MainWindow.Instance?.NavigateTo(plan.ReturnRoute, new ResourcePageTarget(plan.ReturnRoute, plan.Target?.InstanceId, TaskId: plan.TaskId));
                return;
            }
            if (plan.ReturnRoute == "maps") { MainWindow.Instance?.NavigateTo("maps", plan.Target?.InstanceId); return; }
            if (plan.Files.Length > 0) path = Path.GetDirectoryName(RootAccess.Child(plan.Root, plan.Files[0].RelativePath))!;
            await Windows.System.Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path));
        }
        catch (Exception ex) { MainWindow.Instance?.Toast(ex.Message, true); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadJob job }) job.Cancel();
    }

    private void GoVersions_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.NavigateTo("versions");
}
