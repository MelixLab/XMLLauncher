using LinxLauncher.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LinxLauncher.Views;

public sealed partial class ResourceLibraryPage : Page
{
    public ResourceLibraryPage() => InitializeComponent();

    private const double EndTolerance = 0.01;
    private double _lastEndOffset;

    private void EndViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        double offset = Viewport.VerticalOffset;
        if (offset < _lastEndOffset && offset < Viewport.ScrollableHeight - EndTolerance)
        {
            Viewport.ViewChanged -= EndViewChanged;
            Viewport.ClearValue(ScrollViewer.VerticalAnchorRatioProperty);
        }
        _lastEndOffset = offset;
    }

    // 名称相同的卡内按钮属于不同的卡。返回栈按此次访问保存路由及卡面所在行的位置。
    internal sealed record CardPosition(string? Route, double Offset, double RowTop, bool AtEnd, FocusState Focus);

    internal CardPosition CapturePosition(Control? focus)
    {
        bool atEnd = Viewport.ScrollableHeight > 0 && Math.Abs(Viewport.ScrollableHeight - Viewport.VerticalOffset) < EndTolerance;
        for (DependencyObject? node = focus; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FeatureCard card && Cards.Children.Contains(card))
                return new(card.NavTag, Viewport.VerticalOffset, card.TransformToVisual(Cards).TransformPoint(default).Y,
                    atEnd, focus!.FocusState);
        }
        return new(null, Viewport.VerticalOffset, 0, atEnd, FocusState.Programmatic);
    }

    internal bool RestorePosition(CardPosition position)
    {
        UpdateLayout();
        var card = Cards.Children.OfType<FeatureCard>().FirstOrDefault(item => item.NavTag == position.Route);
        double offset = position.Offset;
        Control? button = null;
        if (card is not null)
        {
            double rowTop = card.TransformToVisual(Cards).TransformPoint(default).Y;
            offset += rowTop - position.RowTop;
            button = FocusManager.FindFirstFocusableElement(card) as Control;
        }
        // 末端返回时跟随布局收尾后的范围增长；用户一旦向上滚动就释放锚点。
        if (position.AtEnd)
        {
            Viewport.VerticalAnchorRatio = 1;
            offset = Viewport.ScrollableHeight;
            _lastEndOffset = offset;
            Viewport.ViewChanged += EndViewChanged;
        }
        Viewport.ChangeView(null, Math.Clamp(offset, 0, Viewport.ScrollableHeight), null, true);
        Viewport.UpdateLayout();
        if (button is null) return false;
        bool focused = button.Focus(position.Focus == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        // 键盘焦点可能另行请求留出边距，待焦点就位再恢复本次访问的偏移。
        if (focused && !position.AtEnd && position.Focus == FocusState.Keyboard)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (button.IsLoaded && button.FocusState != FocusState.Unfocused)
                    Viewport.ChangeView(null, Math.Clamp(offset, 0, Viewport.ScrollableHeight), null, true);
            });
        return focused;
    }
}
