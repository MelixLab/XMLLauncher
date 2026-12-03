using System.Net;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices.WindowsRuntime;
using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;

namespace LinxLauncher.Views;

public sealed partial class SkinsPage : Page
{
    private string? _accountId;
    private GameIdentity? _viewIdentity;
    private WardrobeLook? _look;
    private string _model = "classic";
    private Dictionary<string, WardrobeLook> _looks = new();
    private Dictionary<string, InstanceTarget> _instances = new();
    private bool _loading, _pageActive, _operationBusy, _previewActive;
    private int _renderVersion, _scope;
    private int _reauthScope = -1;
    private CancellationTokenSource? _operation;
    private double _yaw = 24, _pitch = -8;
    private uint? _dragPointerId;
    private double _dragX, _dragY;
    private SkinRenderer3D.SkinImage? _skinPixels;
    private Window? _previewWindow;
    private AppWindow? _previewAppWindow;
    private XamlRoot? _previewRoot;
    private nint _previewHwnd;
    private long _pageVisibilityToken;
    private bool _windowActive, _rendering, _frameRequested, _frameWorkerRunning;
    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    private SkinRenderer3D.RenderBuffer? _frameBuffer;
    private WriteableBitmap? _frameBitmap;
    private GameAccount? Account => AccountService.Store.FindById(_accountId);

    public SkinsPage()
    {
        InitializeComponent();
        SkinModelHost!.EffectiveViewportChanged += PreviewViewportChanged;
        Unloaded += (_, _) => StopPreview();
        Loaded += (_, _) => Activate();
    }

    internal void ShowAccount(string? accountId)
    {
        _accountId = accountId ?? AccountService.Current?.Id;
        if (IsLoaded) Activate();
    }

    private void Activate()
    {
        _pageActive = true;
        if (_previewWindow is null && MainWindow.Instance is { } window && window.AppWindow is { } appWindow)
        {
            _previewWindow = window;
            _previewAppWindow = appWindow;
            _previewRoot = XamlRoot;
            _previewHwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            _windowActive = GetActiveWindow() == _previewHwnd;
            _pageVisibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateFrameSubscription());
            window.Activated += WindowActivated;
            appWindow.Changed += PreviewWindowChanged;
            _previewRoot.Changed += PreviewRootChanged;
        }
        AccountService.Store.Changed -= AccountsChanged;
        AccountService.Store.Changed += AccountsChanged;
        _loading = true;
        _accountId ??= AccountService.Current?.Id;
        UiList.Fill(AccountPicker, AccountService.Store.Accounts.Select(a => new ComboBoxItem { Content = $"{a.Name} · {a.KindText}", Tag = a.Id }));
        AccountPicker.SelectedItem = AccountPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _accountId);
        InvertDragSwitch.IsOn = AppState.Settings.SkinPreviewInvertDrag;
        _loading = false;
        OpenLibrary();
        FontService.Apply(this);
    }

    private void PageContent_SizeChanged(object sender, SizeChangedEventArgs e)
        => PageContent.Padding = new Thickness(e.NewSize.Width < 720 ? 16 : 32, 4, e.NewSize.Width < 720 ? 16 : 32, 16);

    private void SkinContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 600;
        PreviewColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(e.NewSize.Width < 900 ? 280 : 320);
        Grid.SetColumnSpan(PreviewCard, narrow ? 2 : 1);
        Grid.SetColumn(EditingCard, narrow ? 0 : 1);
        Grid.SetColumnSpan(EditingCard, narrow ? 2 : 1);
        Grid.SetRow(EditingCard, narrow ? 1 : 0);
        SkinContent.ColumnSpacing = narrow ? 0 : 16;
    }

    private void AccountPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !_pageActive) return;
        _accountId = (AccountPicker.SelectedItem as ComboBoxItem)?.Tag as string;
        OpenLibrary();
    }

    private void LeaveView()
    {
        ++_scope;
        _operation?.Cancel();
        _operationBusy = false;
        _previewActive = false;
        ResetPreview();
    }

    private void AccountsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_pageActive || _viewIdentity is not { } previous) return;
        var current = AccountService.Capture(previous.AccountId);
        if (current == previous) return;
        if (current is not null && current.IsMicrosoft && current.Uuid == previous.Uuid && _reauthScope == _scope)
        {
            // The sign-in dialog can refresh this subject while the original operation is pending.
            _viewIdentity = current;
            return;
        }
        Activate();
    });

    private void OpenLibrary(string? focusId = null, bool focusApplied = false)
    {
        LeaveView();
        _look = null;
        Looks.Items.Clear();
        _viewIdentity = _accountId is null ? null : AccountService.Capture(_accountId);
        Detail.Visibility = Visibility.Collapsed;
        Library.Visibility = Visibility.Visible;
        StatusText.Text = "";
        Run(async ct =>
        {
            var issues = new List<string>();
            foreach (var account in AccountService.Store.Accounts.ToArray())
            {
                try { await WardrobeService.MigrateAsync(account, ct); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && AccountService.Capture(account.Id) is null) { continue; }
                catch (Exception ex) when (ex is not OperationCanceledException) { issues.Add($"{account.Name} 的旧皮肤需重新导入（{ex.Message}）"); }
            }
            ct.ThrowIfCancellationRequested();
            var book = WardrobeService.Read();
            var bound = Account is { } a ? WardrobeService.Bound(a.Id, book) ?? WardrobeService.Default(a.SkinModel) : null;
            _looks = WardrobeService.List().ToDictionary(look => look.Id);
            UiList.Fill(Looks, _looks.Values.Select(look => Tile(look, look.Id == bound?.Id)));
            var key = focusApplied ? bound?.Id : focusId;
            var selected = Looks.Items.OfType<GridViewItem>().FirstOrDefault(item => item.Tag as string == key);
            if (selected is not null)
            {
                var generation = _scope;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation != _scope || !_pageActive) return;
                    Looks.ScrollIntoView(selected);
                    selected.Focus(FocusState.Programmatic);
                });
            }
            StatusText.Text = string.Join("\n", issues);
        });
    }

    private GridViewItem Tile(WardrobeLook look, bool applied)
    {
        var picture = new Image { Width = 64, Height = 96 };
        picture.Loaded += async (_, _) =>
        {
            var generation = _scope;
            var source = await SkinService.RenderBodyAsync(WardrobeService.PathOf(look), look.Model, false, 3);
            if (generation == _scope && picture.IsLoaded && _pageActive && !_previewActive) picture.Source = source;
        };
        picture.Unloaded += (_, _) => picture.Source = null;
        var panel = new StackPanel { Tag = look.Id, Width = 112, Spacing = 3, Padding = new Thickness(4) };
        panel.Children.Add(picture);
        panel.Children.Add(new TextBlock { Text = (look.Favorite ? "★ " : "") + look.Name, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = look.Model + (applied ? " · 本机展示" : ""), TextWrapping = TextWrapping.Wrap });
        var item = new GridViewItem { Content = panel, Tag = look.Id };
        AutomationProperties.SetName(item, $"{look.Name}，{look.Model}{(applied ? "，已用于本机展示" : "")}");
        return item;
    }

    private void Look_Click(object sender, ItemClickEventArgs e)
    {
        var item = e.ClickedItem as GridViewItem ?? Looks.ContainerFromItem(e.ClickedItem) as GridViewItem;
        var key = item?.Tag as string ?? (e.ClickedItem as FrameworkElement)?.Tag as string;
        if (key is not null && _looks.TryGetValue(key, out var look)) OpenLook(look);
    }

    private void OpenLook(WardrobeLook look)
    {
        LeaveView();
        _look = look;
        _model = look.Model;
        _previewActive = true;
        Library.Visibility = Visibility.Collapsed;
        Detail.Visibility = Visibility.Visible;
        Detail.ChangeView(null, 0, null, true);
        PreviewName.Text = look.Name;
        LookName.Text = look.Name;
        Favorite.IsChecked = look.Favorite;
        _loading = true;
        SlimChoice.IsEnabled = look.Height == 64;
        ModelChoice.SelectedIndex = look.Model == "slim" ? 1 : 0;
        _loading = false;
        _yaw = 24; _pitch = -8;
        StatusText.Text = "";
        SyncState();
        _instances.Clear();
        Instances.Items.Clear();
        if (Account?.IsMicrosoft == false)
        {
            try
            {
                _instances = AppState.Instances.List().ToDictionary(t => t.InstanceId.ToString("N"));
                UiList.Fill(Instances, _instances.Select(pair => new ComboBoxItem { Tag = pair.Key, Content = pair.Value.DisplayName }));
            }
            catch (Exception ex) { StatusText.Text = $"无法读取实例，可导出 PNG。{ex.Message}"; }
            Instances.SelectedIndex = -1;
        }
        LoadPreview();
        BackButton.Focus(FocusState.Programmatic);
    }

    private void PreviewViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs e)
    {
        if (!_pageActive || _look is null || Detail.Visibility != Visibility.Visible) return;
        var view = e.EffectiveViewport;
        bool visible = view.Width > 0 && view.Height > 0 && view.Right > 0 && view.Bottom > 0 &&
            view.X < sender.ActualWidth && view.Y < sender.ActualHeight;
        if (visible == _previewActive) return;
        _previewActive = visible;
        if (visible) LoadPreview();
        else ResetPreview();
    }

    private async void LoadPreview()
    {
        ResetPreview();
        var revision = _renderVersion;
        if (_look is null) return;
        var path = WardrobeService.PathOf(_look);
        var skin = File.Exists(path) ? await SkinService.LoadSkinImageAsync(path, _model) : null;
        if (!_previewActive || revision != _renderVersion || !IsLoaded) return;
        _skinPixels = skin;
        SkinModelHint.Text = skin is null ? "无法读取皮肤预览" : "拖动旋转";
        SkinModelHint.Visibility = Visibility.Visible;
        RequestFrame();
    }

    private void SyncState()
    {
        Library.IsHitTestVisible = !_operationBusy;
        Looks.IsEnabled = !_operationBusy;
        ImportButton.IsEnabled = !_operationBusy;
        SyncButton.Visibility = Account?.IsMicrosoft == true ? Visibility.Visible : Visibility.Collapsed;
        SyncButton.IsEnabled = !_operationBusy;
        EditingCard.IsHitTestVisible = !_operationBusy;
        EditingCard.IsEnabled = !_operationBusy;
        DisplayButton.IsEnabled = ResetButton.IsEnabled = Account is not null;
        OfficialActions.Visibility = Account?.IsMicrosoft == true ? Visibility.Visible : Visibility.Collapsed;
        InstanceActions.Visibility = Account?.IsMicrosoft == false ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Run(Func<CancellationToken, Task> action)
    {
        if (!_pageActive || _operationBusy) return;
        var generation = _scope;
        using var op = new CancellationTokenSource();
        _operation = op;
        _operationBusy = true;
        SyncState();
        try { await action(op.Token); }
        catch (OperationCanceledException) { if (generation == _scope) StatusText.Text = "操作已取消，可重新选择目标。"; }
        catch (Exception ex) { if (generation == _scope) StatusText.Text = ex.Message; }
        finally
        {
            if (ReferenceEquals(_operation, op)) _operation = null;
            if (generation == _scope) { _operationBusy = false; SyncState(); }
        }
    }

    private GameIdentity Target() => _viewIdentity is { } identity && identity.AccountId == _accountId && AccountService.IsValid(identity)
        ? identity : throw new InvalidOperationException("游戏角色已变更，请重新选择。");
    private void Back_Click(object sender, RoutedEventArgs e) => OpenLibrary(_look?.Id);
    private void Cancel_Click(object sender, RoutedEventArgs e) => OpenLibrary(_look?.Id, focusApplied: Account is not null);
    private void Rotate_Click(object sender, RoutedEventArgs e) { _yaw = (_yaw + 45) % 360; RequestFrame(); }
    private void InvertDragSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !_pageActive) return;
        AppState.Settings.SkinPreviewInvertDrag = InvertDragSwitch.IsOn;
        SettingsService.Save();
    }
    private void ModelChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !_pageActive || _look is null) return;
        _model = ModelChoice.SelectedIndex == 1 ? "slim" : "classic";
        if (_previewActive) LoadPreview();
    }

    private async Task<WardrobeLook> ChosenAsync(CancellationToken ct)
    {
        var look = _look ?? throw new OperationCanceledException();
        if (look.Model == _model) return look;
        return await WardrobeService.ImportAsync(WardrobeService.PathOf(look), _model, LookName.Text, ct);
    }

    private void SaveLook_Click(object sender, RoutedEventArgs e) => Run(async ct =>
    {
        var look = await ChosenAsync(ct);
        ct.ThrowIfCancellationRequested();
        WardrobeService.Edit(look, LookName.Text, Favorite.IsChecked == true);
        OpenLibrary(look.Id);
    });

    private void Import_Click(object sender, RoutedEventArgs e) => Run(async ct =>
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        InitPicker(picker);
        picker.FileTypeFilter.Add(".png");
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        ct.ThrowIfCancellationRequested();
        var look = await WardrobeService.ImportAsync(file.Path, "classic", Path.GetFileNameWithoutExtension(file.Name), ct);
        ct.ThrowIfCancellationRequested(); OpenLook(look);
    });

    private void Export_Click(object sender, RoutedEventArgs e) => Run(async ct =>
    {
        var look = _look!;
        var picker = new FileSavePicker { SuggestedFileName = "skin", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        InitPicker(picker);
        picker.FileTypeChoices.Add("PNG", new List<string> { ".png" });
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;
        ct.ThrowIfCancellationRequested();
        await WardrobeService.ExportAsync(look, file.Path, ct);
        ct.ThrowIfCancellationRequested(); StatusText.Text = "已导出 PNG。";
    });

    private void Display_Click(object sender, RoutedEventArgs e) => Run(async ct =>
    {
        var id = Target(); var look = await ChosenAsync(ct); await WardrobeService.VerifiedAsync(look, ct);
        ct.ThrowIfCancellationRequested(); WardrobeService.Bind(id, look);
        StatusText.Text = $"已用于「{id.Name}」的启动器展示。";
    });
    private void Reset_Click(object sender, RoutedEventArgs e) => Run(ct =>
    {
        var id = Target(); WardrobeService.ResetDisplay(id);
        StatusText.Text = $"「{id.Name}」的启动器展示已恢复默认。"; return Task.CompletedTask;
    });

    private async Task<bool> ConfirmAsync(string title, string message, string verb, CancellationToken ct)
    {
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = verb, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        FontService.ApplyToDialog(dialog);
        return await dialog.ShowAsync().AsTask(ct) == ContentDialogResult.Primary;
    }

    private void Upload_Click(object sender, RoutedEventArgs e) => Official(upload: true);
    private void Check_Click(object sender, RoutedEventArgs e) => Official();
    private void Sync_Click(object sender, RoutedEventArgs e) => Official(import: true);
    private void Official(bool upload = false, bool import = false) => Run(async ct =>
    {
        var identity = Target();
        if (!identity.IsMicrosoft) throw new InvalidOperationException("此操作需要 Microsoft 游戏档案。");
        var look = import ? null : _look! with { Model = _model };
        ct.ThrowIfCancellationRequested();
        if (upload && !await ConfirmAsync("替换官方角色皮肤？", $"{identity.Name} · {identity.Uuid}\n{look!.Name} · {look.Model}", "上传", ct)) return;
        if (upload) look = await ChosenAsync(ct);
        async Task SignInAsync()
        {
            var generation = _scope;
            _reauthScope = generation;
            GameIdentity? renewed;
            try { renewed = await GameAccountDialog.SignInAsync(XamlRoot, identity, ct); }
            finally { if (_reauthScope == generation) _reauthScope = -1; }
            ct.ThrowIfCancellationRequested();
            if (renewed is null || renewed.AccountId != identity.AccountId || !Guid.TryParse(renewed.Uuid, out var uuid) || uuid != Guid.Parse(identity.Uuid))
                throw new OperationCanceledException();
            identity = renewed;
            _viewIdentity = renewed;
        }
        async Task ApplyAsync()
        {
            var credentials = await AccountService.ResolveForLaunchAsync(identity, ct);
            ct.ThrowIfCancellationRequested();
            if (credentials.Identity.AccountId != identity.AccountId || credentials.Identity.Uuid != identity.Uuid || !AccountService.IsValid(credentials.Identity))
                throw new OperationCanceledException();
            if (import)
            {
                var result = await WardrobeOfficial.ImportAsync(credentials, ct);
                ct.ThrowIfCancellationRequested(); OpenLook(result);
            }
            else
            {
                var result = await WardrobeOfficial.ApplyAsync(credentials, look!, !upload, ct);
                ct.ThrowIfCancellationRequested(); StatusText.Text = result;
            }
        }
        try { await ApplyAsync(); }
        catch (Exception ex) when (ex is GameReauthenticationRequiredException or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
        {
            await SignInAsync(); await ApplyAsync();
        }
    });

    private void Instance_Click(object sender, RoutedEventArgs e) => InstanceChange(false);
    private void Undo_Click(object sender, RoutedEventArgs e) => InstanceChange(true);
    private void InstanceChange(bool undo) => Run(async ct =>
    {
        var role = Target();
        if (Instances.SelectedItem is not ComboBoxItem { Tag: string key } || !_instances.TryGetValue(key, out var target)) throw new InvalidOperationException("请先选择离线实例。仍可导出 PNG。");
        var look = _look! with { Model = _model };
        var dest = await Task.Run(() => undo ? WardrobeInstance.UndoTarget(role, target) : WardrobeInstance.Inspect(role, target), ct);
        ct.ThrowIfCancellationRequested();
        var verb = undo ? "撤回写入" : "写入文件";
        var shared = AppState.Instances.List().Where(t => t.GameRoot.RootId == target.GameRoot.RootId).Select(t => t.DisplayName);
        var text = $"{role.Name} · {target.DisplayName}\n{dest.FilePath}\n使用此目录的实例：{string.Join("、", shared)}";
        if (!undo) text += $"\n{look.Name} · {look.Model}（站点模型：{dest.SiteModel}）";
        if (!await ConfirmAsync(verb, text, verb, ct)) return;
        if (!undo) look = await ChosenAsync(ct);
        var result = await Task.Run(() => WardrobeInstance.ChangeAsync(dest, look, undo, ct), ct);
        ct.ThrowIfCancellationRequested(); StatusText.Text = result;
    });

    private static void InitPicker(object picker) => WinRT.Interop.InitializeWithWindow.Initialize(picker,
        WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Instance!));

    internal void StopPreview()
    {
        AccountService.Store.Changed -= AccountsChanged;
        _pageActive = false;
        if (_previewWindow is { } window && _previewAppWindow is { } appWindow)
        {
            window.Activated -= WindowActivated;
            appWindow.Changed -= PreviewWindowChanged;
            _previewRoot!.Changed -= PreviewRootChanged;
            UnregisterPropertyChangedCallback(VisibilityProperty, _pageVisibilityToken);
            _previewWindow = null;
            _previewAppWindow = null;
            _previewRoot = null;
        }
        LeaveView();
    }
    private void ResetPreview()
    {
        ++_renderVersion;

        _frameRequested = false;
        UpdateFrameSubscription();
        // 先清掉状态，ReleasePointerCaptures 引发的 CaptureLost 不再排队。
        _dragPointerId = null;
        SkinModelHost.ReleasePointerCaptures();
        _frameBuffer = null;
        _frameBitmap = null;
        _skinPixels = null;
        SkinModel3D.Source = null;
    }

    private void SkinModelHost_SizeChanged(object sender, SizeChangedEventArgs e) => RequestFrame();

    private void SkinModel_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_previewActive || _skinPixels is null || _dragPointerId is not null) return;
        var point = e.GetCurrentPoint(SkinModelHost);
        bool pressed = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
            ? point.Properties.IsLeftButtonPressed : point.IsInContact;
        if (!pressed || !SkinModelHost.CapturePointer(e.Pointer)) return;
        _dragPointerId = e.Pointer.PointerId;
        _dragX = point.Position.X;
        _dragY = point.Position.Y;
        SkinModelHint.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void SkinModel_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointerId != e.Pointer.PointerId) return;
        var point = e.GetCurrentPoint(SkinModelHost);
        double direction = AppState.Settings.SkinPreviewInvertDrag ? -1 : 1;
        _yaw = (_yaw + (point.Position.X - _dragX) * 0.6 * direction) % 360;
        _pitch = Math.Clamp(_pitch + (point.Position.Y - _dragY) * 0.35 * direction, -35, 35);
        _dragX = point.Position.X;
        _dragY = point.Position.Y;
        RequestFrame();
        e.Handled = true;
    }

    private void SkinModel_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointerId != e.Pointer.PointerId) return;
        // 松手事件可能携带最后一次 Moved 之后的位置，先合入最终角度。
        SkinModel_Moved(sender, e);
        _dragPointerId = null;
        SkinModelHost.ReleasePointerCapture(e.Pointer);
        RequestFrame();
        e.Handled = true;
    }

    private void RequestFrame()
    {
        if (!_previewActive || _skinPixels is null) return;
        _frameRequested = true;
        UpdateFrameSubscription();
    }

    private void WindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        UpdateFrameSubscription();
    }

    private void PreviewRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateFrameSubscription();

    private void PreviewWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange) UpdateFrameSubscription();
    }

    private bool CanPresent => _pageActive && _previewActive && _windowActive && Visibility == Visibility.Visible && _skinPixels != null &&
        _previewRoot?.IsHostVisible == true && _previewAppWindow?.IsVisible == true && !IsIconic(_previewHwnd);

    private void UpdateFrameSubscription()
    {
        bool needsFrame = _frameRequested && CanPresent;
        if (needsFrame == _rendering) return;
        _rendering = needsFrame;
        if (needsFrame) CompositionTarget.Rendering += DrawFrame;
        else CompositionTarget.Rendering -= DrawFrame;
    }

    private async void DrawFrame(object? sender, object args)
    {
        if (_frameWorkerRunning || !_frameRequested || !CanPresent || _skinPixels is not { } skin) return;
        _frameWorkerRunning = true;
        _frameRequested = false;
        var version = _renderVersion;
        try
        {
            var width = (int)Math.Max(1, Math.Ceiling(SkinModelHost.ActualWidth));
            var height = (int)Math.Max(1, Math.Ceiling(SkinModelHost.ActualHeight));
            if (_frameBuffer is null || _frameBuffer.Width != width || _frameBuffer.Height != height)
                _frameBuffer = new SkinRenderer3D.RenderBuffer(width, height);
            var buffer = _frameBuffer;
            var yaw = _yaw;
            var pitch = _pitch;
            var pixels = await Task.Run(() => SkinRenderer3D.Render(skin, width, height, yaw, pitch, buffer: buffer));
            if (version != _renderVersion) return;
            if (!CanPresent || width != Math.Ceiling(SkinModelHost.ActualWidth) || height != Math.Ceiling(SkinModelHost.ActualHeight))
            {
                _frameRequested = true;
                return;
            }
            if (_frameBitmap is null || _frameBitmap.PixelWidth != width || _frameBitmap.PixelHeight != height)
                _frameBitmap = new WriteableBitmap(width, height);
            using (var stream = _frameBitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            _frameBitmap.Invalidate();
            if (!ReferenceEquals(SkinModel3D.Source, _frameBitmap)) SkinModel3D.Source = _frameBitmap;
        }
        catch (Exception ex) { Log.Warn("3D 皮肤渲染失败：" + ex.Message); }
        finally
        {
            _frameWorkerRunning = false;
            UpdateFrameSubscription();
        }
    }
}
