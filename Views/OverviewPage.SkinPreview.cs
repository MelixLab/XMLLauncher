using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LinxLauncher.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace LinxLauncher.Views;

public sealed partial class OverviewPage
{
    private readonly Stopwatch _idle = new();
    private readonly UISettings _systemUi = new();
    private Window? _previewWindow;
    private AppWindow? _previewAppWindow;
    private XamlRoot? _previewRoot;
    private nint _previewHwnd;
    private SkinRenderer3D.SkinImage? _texture;
    private SkinRenderer3D.RenderBuffer? _buffer;
    private WriteableBitmap? _bitmap;
    private Point? _previewEyes;
    private double _yaw, _pitch;
    private long _lastFrame;
    private long _pageVisibilityToken;
    private int _frameVersion;
    private bool _skinRequested, _inViewport, _windowActive, _canDraw, _rendering, _drawing, _frameFailed;

    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref System.Drawing.Point point);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out WindowBounds bounds);

    private void InitializeSkinPreview()
    {
        Loaded += (_, _) => UpdateSkinPreview();
        Unloaded += (_, _) => DetachSkinPreview();
        Skin.EffectiveViewportChanged += (_, args) =>
        {
            var view = args.EffectiveViewport;
            _inViewport = view.Width > 0 && view.Height > 0 && view.Right > 0 && view.Bottom > 0 &&
                view.X < Skin.ActualWidth && view.Y < Skin.ActualHeight;
            UpdatePlayback();
        };
    }

    private void InvalidateSkin()
    {
        ++_skinLoad;
        ++_frameVersion;
        _skinRequested = _frameFailed = false;
        _texture = null;
        Skin.Source = null;
        Skin.Visibility = Visibility.Collapsed;
        UpdatePlayback();
    }

    private async void UpdateSkinPreview()
    {
        if (!_visible || !_wideLayout || !IsLoaded || _role is not { } role || MainWindow.Instance is not { } window)
        {
            DetachSkinPreview();
            return;
        }
        if (_previewRoot is null)
        {
            if (window.AppWindow is not { } appWindow) return;
            _previewRoot = XamlRoot;
            _previewWindow = window;
            _previewAppWindow = appWindow;
            _previewHwnd = WindowNative.GetWindowHandle(window);
            _windowActive = GetActiveWindow() == _previewHwnd;
            _pageVisibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdatePlayback());
            _previewRoot.Changed += PreviewRootChanged;
            window.Activated += PreviewActivated;
            appWindow.Changed += PreviewWindowChanged;
            ThemeService.AppearanceChanged += UpdatePlayback;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                _systemUi.AnimationsEnabledChanged += PreviewMotionChanged;
            _systemUi.ColorValuesChanged += PreviewColorsChanged;
        }
        UpdatePlayback();
        if (_skinRequested) return;
        _skinRequested = true;
        int version = _skinLoad;
        try
        {
            var texture = await SkinService.GetDisplaySkinAsync(role.AccountId);
            if (!_visible || version != _skinLoad || AccountService.CaptureCurrent() != role) return;
            _texture = texture;
            Skin.Visibility = texture is null ? Visibility.Collapsed : Visibility.Visible;
            UpdatePlayback();
        }
        catch (Exception ex) { if (_visible && version == _skinLoad) ShowAttempt(ex.Message); }
    }

    private void DetachSkinPreview()
    {
        if (_previewRoot is null || _previewWindow is null || _previewAppWindow is not { } appWindow) return;
        _previewRoot.Changed -= PreviewRootChanged;
        UnregisterPropertyChangedCallback(VisibilityProperty, _pageVisibilityToken);
        _previewWindow.Activated -= PreviewActivated;
        appWindow.Changed -= PreviewWindowChanged;
        ThemeService.AppearanceChanged -= UpdatePlayback;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            _systemUi.AnimationsEnabledChanged -= PreviewMotionChanged;
        _systemUi.ColorValuesChanged -= PreviewColorsChanged;
        _previewRoot = null;
        _previewWindow = null;
        _previewAppWindow = null;
        ++_frameVersion;
        UpdatePlayback();
    }

    private void PreviewRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdatePlayback();
    private void PreviewMotionChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(UpdatePlayback);
    private void PreviewColorsChanged(UISettings sender, object args) => DispatcherQueue.TryEnqueue(UpdatePlayback);

    private void PreviewActivated(object sender, WindowActivatedEventArgs args)
    {
        ++_frameVersion;
        _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        UpdatePlayback();
    }

    private void PreviewWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
            UpdatePlayback();
    }

    private (double Yaw, double Pitch) ReadHeadTarget(XamlRoot root)
    {
        // 先按整个主窗（含标题栏）判定，再将窗内物理像素映射到 XAML 的 DIP。
        if (!GetWindowRect(_previewHwnd, out var bounds) || !GetCursorPos(out var cursor) ||
            cursor.X < bounds.Left || cursor.X >= bounds.Right || cursor.Y < bounds.Top || cursor.Y >= bounds.Bottom ||
            !ScreenToClient(_previewHwnd, ref cursor)) return (0, 0);

        var eyes = _previewEyes ??= Skin.TransformToVisual(root.Content).TransformPoint(new Point(Skin.Width / 2, Skin.Height * .21));
        double scale = root.RasterizationScale;
        return (-24 * Math.Atan2(cursor.X / scale - eyes.X, Math.Max(80, root.Size.Width * .18)),
                -20 * Math.Atan2(cursor.Y / scale - eyes.Y, Math.Max(60, root.Size.Height * .15)));
    }

    private void UpdatePlayback()
    {
        bool canDraw = Visibility == Visibility.Visible && _previewRoot?.IsHostVisible == true && _previewAppWindow?.IsVisible == true &&
            _inViewport && _texture != null && !_frameFailed && !IsIconic(_previewHwnd);
        bool animate = canDraw && _windowActive && WindowAppearance.NavigateWithMotion;
        if (canDraw != _canDraw || animate != _idle.IsRunning) ++_frameVersion;
        _canDraw = canDraw;
        if (animate && !_idle.IsRunning)
        {
            _lastFrame = Stopwatch.GetTimestamp();
            _idle.Start();
        }
        if (!animate) _idle.Stop();
        _previewEyes = null;
        bool needsFrame = canDraw && (animate || Skin.Source is null);
        if (_rendering == needsFrame) return;
        _rendering = needsFrame;
        if (needsFrame) CompositionTarget.Rendering += DrawSkin;
        else CompositionTarget.Rendering -= DrawSkin;
    }

    private async void DrawSkin(object? sender, object args)
    {
        if (_drawing || !_canDraw || _texture is not { } texture || _previewRoot is not { } root) return;
        int version = _frameVersion;
        _drawing = true;
        try
        {
            var (targetYaw, targetPitch) = _idle.IsRunning ? ReadHeadTarget(root) : (0d, 0d);
            long now = Stopwatch.GetTimestamp();
            // 经过 24 ms 走完剩余角度的约 63%，与显示器帧率无关。
            double follow = _idle.IsRunning ? 1 - Math.Exp(-Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds / 24) : 1;
            _lastFrame = now;
            _yaw += (targetYaw - _yaw) * follow;
            _pitch += (targetPitch - _pitch) * follow;
            double yaw = _yaw, pitch = _pitch, ticks = _idle.Elapsed.TotalSeconds * 20;
            var buffer = _buffer ??= new SkinRenderer3D.RenderBuffer((int)Skin.Width, (int)Skin.Height);
            var pixels = await Task.Run(() => SkinRenderer3D.RenderStanding(texture, buffer, yaw, pitch, ticks));
            if (!_canDraw || version != _frameVersion) return;
            var bitmap = _bitmap ??= new WriteableBitmap(buffer.Width, buffer.Height);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();
            if (!ReferenceEquals(Skin.Source, bitmap)) Skin.Source = bitmap;
            if (!_idle.IsRunning) UpdatePlayback();
        }
        catch (Exception ex)
        {
            if (version != _frameVersion) return;
            _frameFailed = true;
            UpdatePlayback();
            Log.Warn("首页角色预览渲染失败：" + ex.Message);
        }
        finally { _drawing = false; }
    }
}
