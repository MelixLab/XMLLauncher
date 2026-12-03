using LinxLauncher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT;

namespace LinxLauncher.Controls;

/// <summary>两个布局共用原生面板。仅显式开合写入偏好，窗口宽度和临时悬停独立处理。</summary>
internal sealed class NavigationPaneInteraction
{
    private readonly NavigationView _nav;
    private readonly Button _pin;
    private readonly DispatcherQueueTimer _hover;
    private readonly string _classicPin = Path.Combine(Paths.AppData, "navigation-classic-pinned");
    private readonly string _modernClosed = Path.Combine(Paths.AppData, "navigation-modern-collapsed");
    private Popup[]? _popupsBeforeOpening;
    private Popup? _paneDismissLayer;
    private Button? _toggle;
    private bool _modern;
    private bool _wide;
    private bool _modernExpanded;
    private bool _pinned;
    private bool _inside;
    private bool _temporary;
    private bool _skipUntilExit;
    private bool _pressing;
    private bool _dragging;

    internal NavigationPaneInteraction(NavigationView nav, Button pin)
    {
        _nav = nav;
        _pin = pin;
        _pinned = File.Exists(_classicPin);
        _modernExpanded = !File.Exists(_modernClosed);
        _hover = nav.DispatcherQueue.CreateTimer();
        _hover.IsRepeating = false;
        _hover.Tick += (_, _) => HoverElapsed();
        nav.Loaded += (_, _) =>
        {
            nav.ApplyTemplate();
            if (_toggle is not null) _toggle.Click -= ToggleClicked;
            _toggle = NavigationPaneBackground.FindElement(nav, "TogglePaneButton")?.As<Button>();
            if (_toggle is not null) _toggle.Click += ToggleClicked;
            ApplySize(force: true);
        };
        nav.Unloaded += (_, _) => _hover.Stop();
        nav.SizeChanged += (_, _) => ApplySize();
        nav.PointerEntered += PointerMoved;
        nav.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(PointerMoved), true);
        nav.PointerExited += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) SetInside(false);
        };
        nav.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            _pressing = true;
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) _inside = false;
            _hover.Stop();
        }), true);
        nav.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) =>
        {
            if (_inside && !_nav.IsPaneOpen) { _skipUntilExit = true; _hover.Stop(); }
        }), true);
        nav.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => EndPress()), true);
        nav.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => EndPress()), true);
        nav.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndPress()), true);
        nav.AddHandler(UIElement.DragEnterEvent, new DragEventHandler((_, _) => { _dragging = true; _hover.Stop(); }), true);
        nav.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler(DragEnded), true);
        nav.AddHandler(UIElement.DropEvent, new DragEventHandler(DragEnded), true);
        nav.LostFocus += (_, _) => Schedule();
        nav.PaneOpening += (_, _) =>
        {
            if (nav.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftCompact && nav.XamlRoot is { } root)
                _popupsBeforeOpening = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).ToArray();
        };
        nav.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => TrackPaneDismissLayer());
        nav.PaneClosing += (_, args) =>
        {
            // SplitView can deliver a narrow overlay's resize dismissal after layout is already inline.
            if (_modern && _wide && _modernExpanded && nav.IsPaneOpen && nav.DisplayMode == NavigationViewDisplayMode.Expanded)
                args.Cancel = true;
        };
        nav.PaneClosed += (_, _) =>
        {
            if (!nav.IsPaneOpen) { _temporary = false; _pin.Visibility = Visibility.Collapsed; }
        };
    }

    internal void SetMode(bool modern)
    {
        _modern = modern;
        ApplySize(force: true);
    }

    private void ApplySize(bool force = false)
    {
        bool wide = _nav.ActualWidth >= 1008;
        if (!force && wide == _wide) return;
        _wide = wide;
        _hover.Stop();
        _temporary = _inside = _skipUntilExit = false;
        _pin.Visibility = Visibility.Collapsed;
        bool inline = _modern ? wide : _pinned;
        _nav.PaneDisplayMode = inline ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
        _nav.IsPaneOpen = _modern ? wide && _modernExpanded : _pinned;
    }

    private void ToggleClicked(object sender, RoutedEventArgs args)
    {
        // 原生按钮已处理鼠标、键盘或触摸调用。仅把用户显式切换的结果记下来。
        _hover.Stop();
        _temporary = false;
        _pin.Visibility = Visibility.Collapsed;
        _skipUntilExit = _inside && !_nav.IsPaneOpen;
        if (_modern)
        {
            if (!_wide) return;
            _modernExpanded = _nav.IsPaneOpen;
            WriteFlag(_modernClosed, !_modernExpanded);
        }
        else SetPinned(_nav.IsPaneOpen);
    }

    internal void Pin()
    {
        SetPinned(true);
        _toggle?.Focus(FocusState.Programmatic);
    }

    private void SetPinned(bool value)
    {
        _pinned = value;
        _temporary = false;
        _pin.Visibility = Visibility.Collapsed;
        _nav.PaneDisplayMode = value ? NavigationViewPaneDisplayMode.Left : NavigationViewPaneDisplayMode.LeftCompact;
        _nav.IsPaneOpen = value;
        WriteFlag(_classicPin, value);
    }

    private static void WriteFlag(string path, bool value)
    {
        try
        {
            if (value)
            {
                Directory.CreateDirectory(Paths.AppData);
                using var flag = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            }
            else File.Delete(path);
        }
        catch (Exception ex) { Log.Warn("导航偏好保存失败：" + ex.Message); }
    }

    private void DragEnded(object sender, DragEventArgs args)
    {
        _dragging = false;
        _inside = false;
        Schedule();
    }

    private void EndPress()
    {
        _pressing = false;
        Schedule();
    }

    private void PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_modern || _pinned) return;
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
        {
            SetInside(false);
            return;
        }
        var point = args.GetCurrentPoint(_nav);
        if (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed)
        {
            _hover.Stop();
            return;
        }
        _pressing = false;
        double x = point.Position.X;
        bool inside = x >= 3 && x < (_nav.IsPaneOpen ? _nav.OpenPaneLength : _nav.CompactPaneLength);
        SetInside(inside);
    }

    private void SetInside(bool value)
    {
        if (_inside == value) return;
        _inside = value;
        if (!value) _skipUntilExit = false;
        Schedule();
    }

    private void Schedule()
    {
        _hover.Stop();
        if (_modern || _pinned || _skipUntilExit || _pressing || _dragging || !_nav.IsLoaded) return;
        if (_inside ? _nav.IsPaneOpen : !_temporary) return;
        _hover.Interval = TimeSpan.FromMilliseconds(_inside ? 250 : 400);
        _hover.Start();
    }

    private void HoverElapsed()
    {
        if (_modern || _pinned || _pressing || _dragging || _nav.XamlRoot is null) return;
        if (HasPopup(_nav.XamlRoot))
        {
            if (_temporary) Schedule();
            return;
        }
        if (_inside && !_nav.IsPaneOpen && !_skipUntilExit)
        {
            var previous = FocusManager.GetFocusedElement(_nav.XamlRoot) as Control;
            var state = previous?.FocusState ?? FocusState.Programmatic;
            _temporary = true;
            _nav.IsPaneOpen = true;
            _pin.Visibility = Visibility.Visible;
            if (previous is { IsLoaded: true } && state != FocusState.Unfocused &&
                !Equals(previous, FocusManager.GetFocusedElement(_nav.XamlRoot))) previous.Focus(state);
        }
        else if (!_inside && _temporary && !HasNavigationFocus()) DismissTemporary();
    }

    // SplitView creates its outer dismiss Popup synchronously while opening the overlay pane.
    // Keep its identity so a later menu, dialog or custom Popup always gets its own input.
    private void TrackPaneDismissLayer()
    {
        var before = _popupsBeforeOpening;
        _popupsBeforeOpening = null;
        _paneDismissLayer = null;
        if (!_nav.IsPaneOpen || before is null || _nav.XamlRoot is not { } root) return;

        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (before.Contains(popup) || !popup.IsOpen || popup.IsLightDismissEnabled || popup.Parent is not null ||
                Project<Grid>(popup.Child) is not { } grid || grid.Children.Count == 0 || !grid.Children.All(IsDismissPolygon)) continue;
            if (_paneDismissLayer is not null) { _paneDismissLayer = null; return; }
            _paneDismissLayer = popup;
        }
    }

    private static bool IsDismissPolygon(UIElement element) =>
        Project<Microsoft.UI.Xaml.Shapes.Path>(element) is { Stroke: null } path &&
        Project<SolidColorBrush>(path.Fill) is { Color.A: 0 } &&
        Project<PathGeometry>(path.Data) is { Figures: [var figure] } && figure.IsClosed &&
        figure.Segments.Count > 0 && figure.Segments.All(segment => Project<LineSegment>(segment) is not null);

    // Template objects can arrive as base-class wrappers in Native AOT. Check the native class
    // before requesting a typed wrapper so unrelated popup content never gets projected as a match.
    private static T? Project<T>(DependencyObject? value) where T : DependencyObject
    {
        if (value is T typed) return typed;
        if (value is not IWinRTObject native) return null;
        var inspectable = new IInspectable(native.NativeObject);
        using (inspectable.ObjRef)
        {
            return inspectable.GetRuntimeClassName(noThrow: true) == typeof(T).FullName
                ? ComWrappersSupport.CreateRcwForComObject<T>(inspectable.ThisPtr)
                : null;
        }
    }

    internal bool HasPopup(XamlRoot root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
        .Any(popup => popup.IsOpen && !Equals(popup, _paneDismissLayer) && Project<ToolTip>(popup.Child) is null);

    private bool HasNavigationFocus()
    {
        for (var node = FocusManager.GetFocusedElement(_nav.XamlRoot) as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, _nav.Content)) return false;
            if (node == _nav) return true;
        }
        return false;
    }

    internal bool DismissTemporary()
    {
        if (!_temporary && !(_modern && !_wide && _nav.IsPaneOpen)) return false;
        _hover.Stop();
        if (HasNavigationFocus()) _toggle?.Focus(FocusState.Programmatic);
        _temporary = false;
        _skipUntilExit = _inside;
        _pin.Visibility = Visibility.Collapsed;
        _nav.IsPaneOpen = false;
        return true;
    }
}
