using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LinxLauncher.Controls;

/// <summary>为虚拟列表和普通页面的原有滚动视口提供独立的右侧滚动条。</summary>
public sealed partial class PersistentScrollBar : UserControl
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(ListView), typeof(PersistentScrollBar), new PropertyMetadata(null, TargetChanged));
    public static readonly DependencyProperty ScrollTargetProperty = DependencyProperty.Register(
        nameof(ScrollTarget), typeof(ScrollViewer), typeof(PersistentScrollBar), new PropertyMetadata(null, TargetChanged));
    private ScrollViewer? _viewer;
    private long _heightToken;
    private long _viewportToken;
    private bool _updating;
    private readonly ScrollBar _bar = new()
    {
        Orientation = Orientation.Vertical,
        IndicatorMode = ScrollingIndicatorMode.MouseIndicator
    };

    public ListView? Target
    {
        get => (ListView?)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public ScrollViewer? ScrollTarget
    {
        get => (ScrollViewer?)GetValue(ScrollTargetProperty);
        set => SetValue(ScrollTargetProperty, value);
    }

    public PersistentScrollBar()
    {
        Width = 14;
        Content = _bar;
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => { if (!IsLoaded) Detach(); };
        _bar.Scroll += Scroll_Changed;
    }

    private static void TargetChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var bar = (PersistentScrollBar)sender;
        bar.Detach();
        if (bar.IsLoaded) bar.Attach();
    }

    private void Attach()
    {
        if (_viewer is not null) return;
        _viewer = ScrollTarget;
        if (_viewer is null && Target is { } list)
        {
            list.ApplyTemplate();
            _viewer = FindViewer(list);
        }
        if (_viewer is null) return;
        _viewer.ViewChanged += Viewer_Changed;
        _heightToken = _viewer.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, RangeChanged);
        _viewportToken = _viewer.RegisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty, RangeChanged);
        Update();
    }

    private static ScrollViewer? FindViewer(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindViewer(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
        return null;
    }

    private void Detach()
    {
        if (_viewer is null) return;
        _viewer.ViewChanged -= Viewer_Changed;
        _viewer.UnregisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, _heightToken);
        _viewer.UnregisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty, _viewportToken);
        _viewer = null;
    }

    private void Viewer_Changed(object? sender, ScrollViewerViewChangedEventArgs args) => Update();
    private void RangeChanged(DependencyObject sender, DependencyProperty property) => Update();
    private void Update()
    {
        if (_viewer is null || _updating) return;
        _updating = true;
        try
        {
            _bar.Maximum = _viewer.ScrollableHeight;
            _bar.ViewportSize = _viewer.ViewportHeight;
            _bar.LargeChange = Math.Max(1, _viewer.ViewportHeight * .9);
            _bar.SmallChange = 40;
            _bar.Value = _viewer.VerticalOffset;
            _bar.IsEnabled = _bar.Maximum > 0;
        }
        finally { _updating = false; }
    }
    private void Scroll_Changed(object sender, ScrollEventArgs args)
    {
        if (!_updating) _viewer?.ChangeView(null, args.NewValue, null, true);
    }
}
