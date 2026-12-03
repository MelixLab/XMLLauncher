using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace LinxLauncher.Views;

public sealed record ScreenshotPageTarget(Guid InstanceId, string? FileName = null);
[Microsoft.UI.Xaml.Data.Bindable]
public sealed partial class ScreenshotTile
{
    internal ScreenshotTile(ScreenshotRoot root, ScreenshotEntry file) { Root = root; File = file; }
    internal ScreenshotRoot Root { get; }
    internal ScreenshotEntry File { get; }
    public string Name => File.Name;
    public string When => new DateTime(File.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Origin => Root.Label;
}

public sealed partial class ScreenshotsPage : Page
{
    private const int PageSize = 48;
    private readonly SemaphoreSlim _updates = new(1);
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<Guid, HashSet<string>?> _changes = [];
    private readonly Dictionary<Image, CancellationTokenSource> _images = [];
    private ScreenshotBucket[] _buckets = [];
    private InstanceTarget[] _instances = [];
    private CancellationTokenSource? _page, _operation;
    private Timer? _debounce;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _save;
    private ScreenshotViewState _state = new(null, null, null, null, null, null, 0, 0);
    private ScreenshotPageTarget? _requested;
    private ScrollViewer? _scroll;
    private bool _rendering, _wasInactive;
    private bool _scanComplete;
    private string? _readError;
    private Window? _window;
    private int _draw;

    public ScreenshotsPage()
    {
        InitializeComponent();
        Loaded += Start;
        Unloaded += (_, _) => Stop();
    }

    private void Toolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 600;
        Grid.SetColumnSpan(InstancePicker, wide ? 1 : 2);
        Grid.SetRow(Actions, wide ? 0 : 1);
        Grid.SetColumn(Actions, wide ? 1 : 0);
        Grid.SetColumnSpan(Actions, wide ? 1 : 2);
    }

    private async void Actions_Opening(object sender, object e)
    {
        if (_page == null) return;
        var ct = _page.Token;
        // 回收区和导出队列独立于当前图库；打开菜单时再检查，避免在每次选图时访问磁盘。
        static bool Available(Func<bool> query)
        {
            try { return query(); }
            catch (Exception) { return true; } // 保留入口，由操作显示具体的读取错误。
        }
        var (retry, restore) = await Task.Run(() => (
            Available(() => ScreenshotFiles.PendingExports().Length > 0),
            Available(() => ScreenshotFiles.Recycled().Length > 0)));
        if (ct.IsCancellationRequested) return;
        RetryExportButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _requested = e.NavigationMode == NavigationMode.Back ? null : e.Parameter switch
        { Guid id => new(id), ScreenshotPageTarget t => t, _ => null };
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        if (_page != null)
            return;
        var life = _page = new();
        var ct = life.Token;
        CancelButton.Visibility = Visibility.Collapsed;
        OperationResult.Visibility = Visibility.Collapsed;
        _scanComplete = false;
        _readError = null;
        ShowGalleryState("正在读取截图…", "\uEB9F");
        SetStatus("");
        FontService.Apply(this);
        _window = MainWindow.Instance;
        _wasInactive = false;
        if (_window != null) _window.Activated += Window_Activated;
        _save = DispatcherQueue.CreateTimer();
        _save.Interval = TimeSpan.FromMilliseconds(450);
        _save.IsRepeating = false;
        _save.Tick += (_, _) => Save();
        _debounce = new Timer(_ => DispatcherQueue.TryEnqueue(async () =>
        {
            if (_page != life)
                return;
            Dictionary<Guid, HashSet<string>?> changes;
            lock (_changes)
            {
                changes = new(_changes);
                _changes.Clear();
            }

            await Refresh(changes, ct);
        }));
        try
        {
            try
            {
                WorldArchive.CheckPath(ScreenshotCatalog.StateFile);
                _state = AtomicJsonStore.ReadRecoverable(ScreenshotCatalog.StateFile, ScreenshotJsonContext.Default.ScreenshotViewState).Value ?? _state;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
            }

            if (!double.IsFinite(_state.Scroll) || _state.Scroll < 0)
                _state = _state with
                {
                    Scroll = 0
                };
            if (_requested is { } target)
                _state = new(target.InstanceId, null, null, null, target.FileName, null, 0, 0);
            _requested = null;
            await Reload(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_page == life)
                ShowReadError(ex);
        }
    }

    private async void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _wasInactive = true;
            return;
        }
        if (!_wasInactive || _page == null || _operation != null) return;
        _wasInactive = false;
        var ct = _page.Token;
        try { await Reload(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) ShowReadError(ex); }
    }

    private void Stop()
    {
        if (_page == null)
            return;
        if (_window != null) _window.Activated -= Window_Activated;
        _window = null;
        Save();
        _save?.Stop();
        _save = null;
        _page.Cancel();
        _page.Dispose();
        _page = null;
        _operation?.Cancel();
        _operation = null;
        _debounce?.Dispose();
        _debounce = null;
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
        lock (_changes)
            _changes.Clear();
        if (_scroll != null)
            _scroll.ViewChanged -= Scrolled;
        _scroll = null;
        foreach (var image in _images.Keys.ToArray())
            CancelImage(image);
    }

    private async Task Reload(CancellationToken ct)
    {
        await _updates.WaitAsync(ct);
        try
        {
            _scanComplete = false;
            _readError = null;
            var roots = await Task.Run(ScreenshotCatalog.Roots, ct);
            var buckets = await Task.Run(() => roots.Select(ScreenshotCatalog.Cached).ToArray(), ct);
            ct.ThrowIfCancellationRequested();
            foreach (var watcher in _watchers)
                watcher.Dispose();
            _watchers.Clear();
            _buckets = buckets;
            _instances = roots.SelectMany(r => r.Instances).OrderBy(t => t.DisplayName).ToArray();
            _rendering = true;
            InstancePicker.Items.Clear();
            InstancePicker.Items.Add("全部实例");
            foreach (var i in _instances)
                InstancePicker.Items.Add(i.DisplayName);
            int match = Array.FindIndex(_instances, i => i.InstanceId == _state.InstanceId);
            InstancePicker.SelectedIndex = _state.InstanceId == null ? 0 : match < 0 ? -1 : match + 1;
            _rendering = false;
            foreach (var root in roots)
                Watch(root, ct);
            Render(restore: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ShowReadError(ex);
            return;
        }
        finally
        {
            _updates.Release();
        }

        await Refresh(null, ct);
    }

    private void Watch(ScreenshotRoot root, CancellationToken ct)
    {
        if (root.GameRoot.Status != RootStatus.Available)
            return;
        try
        {
            var dir = RootAccess.Child(root.GameRoot, "screenshots");
            void Queue(string? name)
            {
                lock (_changes)
                {
                    if (ct.IsCancellationRequested)
                        return;
                    var key = root.GameRoot.RootId;
                    if (name == null)
                        _changes[key] = null;
                    else if (!_changes.TryGetValue(key, out var names))
                        _changes[key] = new(StringComparer.OrdinalIgnoreCase)
                        {
                            name
                        };
                    else
                        names?.Add(name);
                    try
                    {
                        _debounce?.Change(400, Timeout.Infinite);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            var parent = new FileSystemWatcher(root.GameRoot.FullPath, "screenshots")
            {
                NotifyFilter = NotifyFilters.DirectoryName
            };
            parent.Created += (_, _) => Queue(null);
            parent.Deleted += (_, _) => Queue(null);
            parent.Renamed += (_, _) => Queue(null);
            parent.Error += (_, _) => Queue(null);
            _watchers.Add(parent);
            parent.EnableRaisingEvents = true;
            if (!Directory.Exists(dir))
                return;
            var w = new FileSystemWatcher(dir, "*.png")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            w.Changed += (_, a) => Queue(a.Name);
            w.Created += (_, a) => Queue(a.Name);
            w.Deleted += (_, a) => Queue(a.Name);
            w.Renamed += (_, a) =>
            {
                Queue(a.OldName);
                Queue(a.Name);
            };
            w.Error += (_, _) => Queue(null);
            _watchers.Add(w);
            w.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private async Task Refresh(Dictionary<Guid, HashSet<string>?>? changes, CancellationToken ct)
    {
        try
        {
            await _updates.WaitAsync(ct);
            try
            {
                var previous = _buckets;
                var next = await Task.Run(() => previous.Select(b => changes == null ? ScreenshotCatalog.Refresh(b, null, ct) : changes.TryGetValue(b.Root.GameRoot.RootId, out var names) ? ScreenshotCatalog.Refresh(b, names, ct) : b).ToArray(), ct);
                ct.ThrowIfCancellationRequested();
                _scanComplete = true;
                _readError = null;
                _buckets = next;
                Render(restore: true);
                if (changes != null && changes.Values.Any(v => v == null))
                {
                    foreach (var w in _watchers)
                        w.Dispose();
                    _watchers.Clear();
                    foreach (var b in next)
                        Watch(b.Root, ct);
                }
            }
            finally
            {
                _updates.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ShowReadError(ex);
        }
    }

    private void Render(bool restore)
    {
        var keep = Gallery.SelectedItems.OfType<ScreenshotTile>().Select(t => (t.Root.GameRoot.RootId, t.Name, t.File.FileKey)).ToHashSet();
        var buckets = _buckets.Where(b => _state.InstanceId == null || b.Root.Instances.Any(t => t.InstanceId == _state.InstanceId)).ToArray();
        var slice = ScreenshotCatalog.Page(buckets, _state, PageSize, restore);
        int page = slice.Page, pages = slice.Pages, selected = slice.Selected;
        _state = _state with
        {
            Page = page
        };
        var rows = slice.Rows.Select(t => new ScreenshotTile(t.Root, t.File)).ToArray();
        _rendering = true;
        // 同一页只移除或插入变动项，保留其余容器、位图与多选。
        var visible = Gallery.Items.Cast<ScreenshotTile>().ToDictionary(t => (t.Root.GameRoot.RootId, t.Name));
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (visible.TryGetValue((row.Root.GameRoot.RootId, row.Name), out var old) && old.File == row.File && old.Origin == row.Origin && old.Root.GameRoot == row.Root.GameRoot && old.Root.Instances.SequenceEqual(row.Root.Instances))
                rows[i] = old;
        }

        var retained = rows.ToHashSet();
        for (int i = Gallery.Items.Count - 1; i >= 0; i--)
            if (!retained.Contains((ScreenshotTile)Gallery.Items[i]))
                Gallery.Items.RemoveAt(i);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (i < Gallery.Items.Count && ReferenceEquals(Gallery.Items[i], row))
                continue;
            if (Gallery.Items.Contains(row))
                Gallery.Items.Remove(row);
            Gallery.Items.Insert(i, row);
        }

        foreach (var row in rows.Where(t => keep.Contains((t.Root.GameRoot.RootId, t.Name, t.File.FileKey))))
            if (!Gallery.SelectedItems.Contains(row))
                Gallery.SelectedItems.Add(row);
        if (selected >= 0)
        {
            var row = rows[selected];
            if (!Gallery.SelectedItems.Contains(row))
                Gallery.SelectedItems.Add(row);
            _state = _state with
            {
                RootId = row.Root.GameRoot.RootId,
                Name = row.Name,
                FileKey = row.File.FileKey
            };
        }

        _rendering = false;
        Prev.IsEnabled = page > 0;
        Next.IsEnabled = page + 1 < pages;
        PageInfo.Text = $"{page + 1} / {pages} 页 · {slice.Count} 张 · 文件修改时间" + (_state.From == null && _state.To == null ? "" : $" · {_state.From:yyyy-MM-dd} 至 {_state.To:yyyy-MM-dd}");
        var notes = buckets.Where(b => b.Status != null).Select(b => b.Status!).ToList();
        if (_readError != null) notes.Insert(0, _readError);
        bool missingInstance = _state.InstanceId.HasValue && buckets.Length == 0;
        if (slice.Count > 0) ShowGalleryState(null);
        else if (_readError != null || notes.Count > 0 || missingInstance)
            ShowGalleryState(missingInstance ? "所选实例不可用" : "无法读取截图", "\uE7BA");
        else if (!_scanComplete) ShowGalleryState("正在读取截图…", "\uEB9F");
        else ShowGalleryState("暂时没有发现截图", "\uEB9F");
        bool dateActive = _state.From.HasValue || _state.To.HasValue;
        DateFilter.Visibility = dateActive || buckets.Any(b => b.Files.Length > 0) ? Visibility.Visible : Visibility.Collapsed;
        if (slice.Count == 0 && dateActive)
            notes.Add($"日期筛选：{_state.From?.ToString("yyyy-MM-dd") ?? "不限"} 至 {_state.To?.ToString("yyyy-MM-dd") ?? "不限"}");
        if (restore && selected < 0 && _state.Name != null)
            notes.Add($"此前选中的 {_state.Name} 已移走，或不在当前筛选中。");
        SetStatus(string.Join("\n", notes));
        EnableActions();
        _save?.Start();
        double offset = _state.Scroll;
        int draw = ++_draw;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_page == null || draw != _draw)
                return;
            Gallery.UpdateLayout();
            if (_scroll == null && FindScroll(Gallery) is { } scroll)
            {
                _scroll = scroll;
                scroll.ViewChanged += Scrolled;
            }

            if (offset > 0)
                _scroll?.ChangeView(null, offset, null, true);
            else if (selected >= 0)
                Gallery.ScrollIntoView(rows[selected]);
            else
                _scroll?.ChangeView(null, 0, null, true);
        });
    }

    private void ShowGalleryState(string? message, string glyph = "\uEB9F")
    {
        var content = message == null ? Visibility.Visible : Visibility.Collapsed;
        Gallery.Visibility = Pagination.Visibility = content;
        PreviewButton.Visibility = LocationButton.Visibility = ExportButton.Visibility = RecycleButton.Visibility = content;
        GalleryState.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        StateIcon.Glyph = glyph;
        StateText.Text = message ?? "";
    }

    private void SetStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowReadError(Exception error)
    {
        _readError = error.Message;
        SetStatus(error.Message);
        if (Gallery.Visibility == Visibility.Collapsed || Gallery.Items.Count == 0)
            ShowGalleryState("无法读取截图", "\uE7BA");
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer s) return s;
            if (FindScroll(child) is { } found) return found;
        }
        return null;
    }
    private void Scrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_rendering && !e.IsIntermediate && _scroll != null)
        {
            _state = _state with
            {
                Scroll = _scroll.VerticalOffset
            };
            _save?.Start();
        }
    }
    private void Save()
    {
        try
        {
            WorldArchive.CheckPath(ScreenshotCatalog.StateFile);
            using var gate = AtomicJsonStore.Lock(ScreenshotCatalog.StateFile + ".lock");
            AtomicJsonStore.WriteLocked(ScreenshotCatalog.StateFile, _state, ScreenshotJsonContext.Default.ScreenshotViewState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus("图库位置未能保存：" + ex.Message);
        }
    }
    private void EnableActions()
    {
        int n = Gallery.SelectedItems.Count;
        PreviewButton.IsEnabled = LocationButton.IsEnabled = n == 1;
        ExportButton.IsEnabled = RecycleButton.IsEnabled = n > 0;
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _page == null)
            return;
        var item = Gallery.SelectedItem as ScreenshotTile;
        _state = _state with
        {
            RootId = item?.Root.GameRoot.RootId,
            Name = item?.Name,
            FileKey = item?.File.FileKey
        };
        EnableActions();
        _save?.Start();
    }
    private void Instance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || _page == null || InstancePicker.SelectedIndex < 0)
            return;
        _state = _state with
        {
            InstanceId = InstancePicker.SelectedIndex == 0 ? null : _instances[InstancePicker.SelectedIndex - 1].InstanceId
        };
        ChangePage(0);
    }
    private void ChangePage(int page)
    {
        _state = _state with
        {
            Page = page,
            Scroll = 0,
            RootId = null,
            Name = null,
            FileKey = null
        };
        _rendering = true;
        Gallery.SelectedItems.Clear();
        _rendering = false;
        Render(false);
        _save?.Start();
    }
    private void Prev_Click(object sender, RoutedEventArgs e) => ChangePage(_state.Page - 1);
    private void Next_Click(object sender, RoutedEventArgs e) => ChangePage(_state.Page + 1);

    private void CancelImage(Image image)
    {
        if (_images.Remove(image, out var owner))
            owner.Cancel();
        image.Source = null;
    }
    private void Image_Unloaded(object sender, RoutedEventArgs e) => CancelImage((Image)sender);
    private void Image_Loaded(object sender, RoutedEventArgs e) => LoadImage((Image)sender);
    private void Image_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs e) { if (sender.IsLoaded) LoadImage((Image)sender); }
    private async void LoadImage(Image image)
    {
        CancelImage(image);
        if (_page == null || image.DataContext is not ScreenshotTile t)
            return;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_page.Token);
        _images[image] = owner;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    string path = await Task.Run(() => ScreenshotThumbnails.GetAsync(t.Root, t.File, owner.Token, rebuild: attempt > 0), owner.Token);
                    using var file = File.OpenRead(path);
                    using var stream = file.AsRandomAccessStream();
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream).AsTask(owner.Token);
                    if (!owner.IsCancellationRequested)
                    {
                        image.Source = bitmap;
                        ToolTipService.SetToolTip(image, t.Name);
                    }

                    break;
                }
                catch (Exception ex) when (attempt < 2 && ex is not OperationCanceledException)
                {
                    await Task.Delay(400 * (attempt + 1), owner.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!owner.IsCancellationRequested)
                ToolTipService.SetToolTip(image, ex.Message);
        }
        finally
        {
            if (_images.TryGetValue(image, out var active) && active == owner)
                _images.Remove(image);
        }
    }

    private async Task Run(Func<CancellationToken, Task<string?>> action)
    {
        if (_page == null || _operation != null)
            return;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_page.Token);
        _operation = owner;
        OperationResult.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Visible;
        try
        {
            var message = await action(owner.Token);
            if (_operation == owner && message != null)
                ShowResult(message);
        }
        catch (OperationCanceledException)
        {
            if (_operation == owner)
                ShowResult("操作已取消。");
        }
        catch (Exception ex)
        {
            if (_operation == owner)
                ShowResult(ex.Message);
        }
        finally
        {
            if (_operation == owner)
            {
                _operation = null;
                CancelButton.Visibility = Visibility.Collapsed;
            }
        }
    }
    private void ShowResult(string text)
    {
        OperationResult.Text = text;
        OperationResult.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private async Task<ContentDialogResult> Ask(CancellationToken ct, string title, object content, string action, string secondary = "", bool destructive = false)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = action,
            SecondaryButtonText = secondary,
            CloseButtonText = "关闭",
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary
        };
        FontService.ApplyToDialog(dialog);
        using var dismiss = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        var result = await dialog.ShowAsync();
        ct.ThrowIfCancellationRequested();
        return result;
    }
    private static TextBlock Text(string content) => new() { Text = content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private async Task<string?> PickFolder(CancellationToken ct)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance));
        var folder = await picker.PickSingleFolderAsync();
        ct.ThrowIfCancellationRequested();
        return folder?.Path;
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        await Reload(ct);
        return null;
    });
    private async void Date_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var from = new CalendarDatePicker
        {
            Header = "起始日期"
        };
        var to = new CalendarDatePicker
        {
            Header = "结束日期"
        };
        if (_state.From is { } a)
            from.Date = new DateTimeOffset(a.ToDateTime(TimeOnly.MinValue));
        if (_state.To is { } b)
            to.Date = new DateTimeOffset(b.ToDateTime(TimeOnly.MinValue));
        var result = await Ask(ct, "按文件修改日期筛选", new StackPanel { Spacing = 8, Children = { from, to } }, "应用", "清除");
        if (result == ContentDialogResult.None)
            return null;
        DateOnly? lower = result == ContentDialogResult.Primary && from.Date.HasValue ? DateOnly.FromDateTime(from.Date.Value.Date) : null;
        DateOnly? upper = result == ContentDialogResult.Primary && to.Date.HasValue ? DateOnly.FromDateTime(to.Date.Value.Date) : null;
        if (lower > upper)
            throw new IOException("结束日期应晚于或等于起始日期。");
        _state = _state with
        {
            From = lower,
            To = upper
        };
        ChangePage(0);
        return null;
    });
    private async void Preview_Click(object sender, RoutedEventArgs e) => await Run(Preview);
    private async void Gallery_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) { if (Gallery.SelectedItems.Count == 1) await Run(Preview); }
    private async void Gallery_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && Gallery.SelectedItems.Count == 1)
        {
            e.Handled = true;
            await Run(Preview);
        }
    }
    private async Task<string?> Preview(CancellationToken ct)
    {
        if (Gallery.SelectedItem is not ScreenshotTile t)
            return null;
        using var file = ScreenshotFiles.Open(t.Root.GameRoot, t.File);
        var (width, height) = ScreenshotThumbnails.Size(file);
        using var stream = file.AsRandomAccessStream();
        var bmp = new BitmapImage
        {
            DecodePixelWidth = Math.Max(1, (int)(width * Math.Min(1, 1600.0 / Math.Max(width, height))))
        };
        await bmp.SetSourceAsync(stream).AsTask(ct);
        var panel = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new Image
                {
                    Source = bmp,
                    MaxHeight = 420,
                    Stretch = Stretch.Uniform
                },
                Text($"{width} × {height} · {t.File.Bytes:N0} 字节\n{t.Origin} · {t.When}\n{Path.Combine(t.Root.Directory, t.Name)}")
            }
        };
        var result = await Ask(ct, t.Name, panel, "打开原图", "原位置");
        if (result == ContentDialogResult.Secondary)
            return await Location(t, ct);
        if (result == ContentDialogResult.Primary)
        {
            var original = await StorageFile.GetFileFromPathAsync(Path.Combine(t.Root.Directory, t.Name));
            ct.ThrowIfCancellationRequested();
            if (!await Launcher.LaunchFileAsync(original))
                throw new IOException("系统未能打开原图。");
        }

        return null;
    }
    private async Task<string?> Location(ScreenshotTile t, CancellationToken ct)
    {
        using var original = ScreenshotFiles.Open(t.Root.GameRoot, t.File);
        var folder = await StorageFolder.GetFolderFromPathAsync(t.Root.Directory);
        var options = new FolderLauncherOptions();
        options.ItemsToSelect.Add(await folder.GetFileAsync(t.Name));
        ct.ThrowIfCancellationRequested();
        if (!await Launcher.LaunchFolderAsync(folder, options))
            throw new IOException("无法打开原位置：" + folder.Path);
        return null;
    }
    private async void Location_Click(object sender, RoutedEventArgs e) => await Run(ct => Location((ScreenshotTile)Gallery.SelectedItem, ct));
    private async void Export_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var selected = Gallery.SelectedItems.Cast<ScreenshotTile>().ToArray();
        var path = await PickFolder(ct);
        if (path == null)
            return null;
        var folder = RootAccess.Inspect(path);
        var details = Text($"{selected.Length} 张 → {path}\n" + string.Join("\n", selected.Select(t => t.Origin + " · " + t.Name)));
        var mode = await Ask(ct, "导出所选原图", new ScrollViewer { Content = details, MaxHeight = 280 }, "同名另存", "跳过同名");
        if (mode == ContentDialogResult.None)
            return null;
        var jobs = await Task.Run(() => ScreenshotFiles.QueueExports(selected.Select(t => (t.Root.GameRoot.RootId, t.File)), folder,
            mode == ContentDialogResult.Primary), ct);
        return await ExportBatch(jobs, ct);
    });

    private async Task<string> ExportBatch(ScreenshotExportRetry[] jobs, CancellationToken ct)
    {
        var roots = _buckets.ToDictionary(b => b.Root.GameRoot.RootId, b => b.Root);
        var results = new List<string>();
        foreach (var job in jobs)
        {
            if (ct.IsCancellationRequested)
            {
                results.Add("其余可从「重试未完成的导出」继续。");
                break;
            }

            try
            {
                if (!roots.TryGetValue(job.RootId, out var root))
                    throw new IOException("原位置未登记。");
                string name = job.OutputName;
                if (!job.KeepBoth && WorldArchive.Attributes(RootAccess.Child(job.Destination, name)) != null)
                    results.Add("已跳过 · " + name);
                else
                    results.Add("已导出 · " + await ScreenshotFiles.ExportAsync(root, job.File, job.Destination, name, ct, resume: true));
                await Task.Run(() => ScreenshotFiles.FinishExports([job]));
            }
            catch (Exception ex)
            {
                results.Add(job.File.Name + " · " + ex.Message);
            }
        }

        return string.Join("\n", results);
    }

    private async void RetryExport_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var jobs = await Task.Run(ScreenshotFiles.PendingExports, ct);
        if (jobs.Length == 0) return "所有导出均已处理。";
        var entries = Text(string.Join("\n", jobs.Select(j => $"{j.File.Name} → {Path.Combine(j.Destination.FullPath, j.OutputName)}")));
        var result = await Ask(ct, $"未完成的导出（{jobs.Length} 张）", new ScrollViewer { Content = entries, MaxHeight = 280 }, "重试", "移除这些任务");
        if (result == ContentDialogResult.Primary) return await ExportBatch(jobs, ct);
        if (result == ContentDialogResult.Secondary) await Task.Run(() => ScreenshotFiles.FinishExports(jobs), ct);
        return null;
    });
    private async void Recycle_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var selected = Gallery.SelectedItems.Cast<ScreenshotTile>().ToArray();
        var details = Text(string.Join("\n", selected.Select(t => $"{t.Origin} · {Path.Combine(t.Root.Directory, t.Name)}")));
        if (await Ask(ct, $"将 {selected.Length} 张截图移入回收区？", new ScrollViewer { Content = details, MaxHeight = 280 }, "移入回收区", destructive: true) != ContentDialogResult.Primary)
            return null;
        var results = new List<string>();
        foreach (var t in selected)
        {
            if (ct.IsCancellationRequested)
            {
                results.Add("其余已取消");
                break;
            }

            try
            {
                await ScreenshotFiles.RecycleAsync(t.Root, t.File, ct);
                results.Add("已回收 · " + t.Name);
            }
            catch (Exception ex)
            {
                results.Add(t.Name + " · " + ex.Message);
            }
        }

        await Refresh(null, ct);
        return string.Join("\n", results);
    });
    private async void Restore_Click(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        var items = await Task.Run(ScreenshotFiles.Recycled, ct);
        if (items.Length == 0)
            return "回收区为空。";
        var picker = new ComboBox
        {
            Header = "已回收的截图",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var r in items)
            picker.Items.Add($"{r.Original.Name} · {r.RecycledUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {r.Root.FullPath}");
        picker.SelectedIndex = 0;
        var mode = await Ask(ct, "还原截图", picker, "还原到原文件夹", "选择其他文件夹");
        if (mode == ContentDialogResult.None)
            return null;
        var receipt = items[picker.SelectedIndex];
        RootRef folder;
        if (mode == ContentDialogResult.Primary)
            folder = ScreenshotFiles.OriginalFolder(receipt);
        else
        {
            var path = await PickFolder(ct);
            if (path == null)
                return null;
            folder = RootAccess.Inspect(path);
        }

        var name = new TextBox
        {
            Header = "另存文件名",
            Text = ScreenshotFiles.CopyName(folder, receipt.Original.Name)
        };
        if (await Ask(ct, "确认还原位置", new StackPanel { Spacing = 8, Children = { Text(folder.FullPath), name } }, "还原") != ContentDialogResult.Primary)
            return null;
        var restored = await ScreenshotFiles.RestoreAsync(receipt, folder, name.Text, ct, originalPosition: mode == ContentDialogResult.Primary);
        await Refresh(null, ct);
        return "已还原 · " + restored;
    });
}
