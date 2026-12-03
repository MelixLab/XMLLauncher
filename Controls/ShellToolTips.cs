using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Runtime.CompilerServices;

namespace LinxLauncher.Controls;

/// <summary>标题栏、搜索框与导航按钮共用鼠标停留时限；键盘、触控和 UIA 仍由 ToolTipService 处理。</summary>
internal sealed class ShellToolTips
{
    private readonly ConditionalWeakTable<FrameworkElement, ToolTip> _tips = new();
    private readonly DispatcherQueueTimer _readTimer;
    private FrameworkElement? _mouseOwner;

    internal ShellToolTips(DispatcherQueue dispatcher)
    {
        _readTimer = dispatcher.CreateTimer();
        _readTimer.Interval = TimeSpan.FromSeconds(3);
        _readTimer.IsRepeating = false;
        _readTimer.Tick += (_, _) =>
        {
            // 停在按钮上只关本次提示；真正移出后再清除原生服务的进入记录。
            if (_mouseOwner is { } owner && _tips.TryGetValue(owner, out var tip))
                tip.IsOpen = false;
        };
    }

    internal ToolTip Attach(FrameworkElement owner, string text)
    {
        if (_tips.TryGetValue(owner, out var existing)) return existing;
        var tip = new ToolTip { Content = text };
        _tips.Add(owner, tip);
        ToolTipService.SetToolTip(owner, tip);

        owner.PointerEntered += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || tip.IsOpen) return;
            if (_mouseOwner != owner) DismissMouseTip();
            _mouseOwner = owner;
        };
        owner.PointerExited += Leave;
        owner.PointerCanceled += Leave;
        owner.PointerCaptureLost += Leave;
        owner.Unloaded += (_, _) => { if (_mouseOwner == owner) DismissMouseTip(); };
        owner.GettingFocus += (_, args) =>
        {
            if (args.InputDevice != FocusInputDeviceKind.Mouse && _mouseOwner == owner)
                DismissMouseTip();
        };
        tip.Opened += (_, _) =>
        {
            if (_mouseOwner == owner) _readTimer.Start();
        };
        tip.Closed += (_, _) =>
        {
            if (_mouseOwner == owner && !tip.IsOpen) _readTimer.Stop();
        };
        return tip;
    }

    private void Leave(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement owner && owner == _mouseOwner && args.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            DismissMouseTip();
    }

    internal void DismissMouseTip()
    {
        _readTimer.Stop();
        var owner = _mouseOwner;
        _mouseOwner = null;
        if (owner == null || !_tips.TryGetValue(owner, out var tip)) return;
        // 让 ToolTipService 处理离开：关闭或取消本次提示，清除上次命中元素，允许再次进入。
        ToolTipService.SetToolTip(owner, null);
        ToolTipService.SetToolTip(owner, tip);
    }
}
