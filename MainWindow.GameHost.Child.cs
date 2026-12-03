using System.Diagnostics;
using LinxLauncher.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace LinxLauncher;

public sealed partial class MainWindow
{
    // Only the authenticated first-show bridge for a child-capable GLFW backend calls this entry.
    public bool TryEmbedChildGameWindow(Process game, Guid sessionId, nint hiddenWindow, out string reason)
    {
        reason = "首显交接缺少有效的游戏窗口。";
        if (!DispatcherQueue.HasThreadAccess || game == null || sessionId == Guid.Empty || hiddenWindow == 0) return false;
        HostedSession? session = null;
        try
        {
            var reservation = ReserveGame(game, sessionId, out reason);
            if (reservation == null) return false;
            if (hiddenWindow == GameHostReservationOnly) { reason = GameWindowPendingReason; return false; }
            if (reservation.Attached)
            {
                bool same = reservation.Window == hiddenWindow && reservation.OwnsWindow &&
                    GetParent(hiddenWindow) == _mainHwnd && (ReadStyle(hiddenWindow, StyleIndex) & VisibleStyle) == 0;
                reason = same ? "" : "首显请求与已接入的窗口不匹配。";
                return same;
            }
            session = reservation;
            session.Busy = true;
            AttachHiddenChild(session, hiddenWindow);
            reason = session.Releasing ? "本次内嵌请求已取消。" : "";
            return !session.Releasing;
        }
        catch (Exception ex)
        {
            reason = "无法内嵌游戏子窗口：" + ex.Message;
            if (session != null) session.Releasing = true;
            Log.Warn(reason);
            return false;
        }
        finally
        {
            if (session != null)
            {
                session.Busy = false;
                if (session.Releasing) ReleaseEmbeddedGame(session.Id);
            }
        }
    }

    private void AttachHiddenChild(HostedSession session, nint hwnd)
    {
        session.Thread = GetWindowThreadProcessId(hwnd, out var pid);
        if (session.Thread == 0 || pid != session.Process.Id || session.Process.HasExited || GetParent(hwnd) != 0 ||
            IsWindowVisible(hwnd) || !IsGameWindow(hwnd)) throw new InvalidOperationException("首显交接的游戏窗口无效或已显示。");
        if (SendMessageTimeout(hwnd, 0, 0, 0, 0x22, 200, out _) == 0) throw new InvalidOperationException("游戏窗口线程未响应首显交接。");
        if (!AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(hwnd), GetWindowDpiAwarenessContext(_mainHwnd)))
            throw new InvalidOperationException("游戏与启动器的 DPI 模式不同。");
        if (AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped || !ExtendsContentIntoTitleBar || IsIconic(_mainHwnd) ||
            !IsWindowVisible(_mainHwnd) || !GetClientRect(_mainHwnd, out var area) || area.Right <= 0 || area.Bottom <= 0)
            throw new InvalidOperationException("启动器没有可用的扩展标题栏客户区。");
        session.Style = ReadStyle(hwnd, StyleIndex);
        session.ExStyle = ReadStyle(hwnd, ExStyleIndex);
        if ((session.Style & (ChildStyle | VisibleStyle)) != 0 || (session.Style & CaptionStyle) != CaptionStyle ||
            (session.ExStyle & ExTopmost) != 0) throw new InvalidOperationException("游戏未提供隐藏的普通初始窗口。");
        // The content island covers the body. Insert immediately above it, below the existing
        // native caption visuals and input regions. No dependency on WinUI's private class names.
        session.ContentSite = ChildWindowFromPointEx(_mainHwnd, new POINT { X = area.Right / 2, Y = area.Bottom / 2 }, 7);
        if (GetParent(session.ContentSite) != _mainHwnd || GetWindowThreadProcessId(session.ContentSite, out var sitePid) == 0 ||
            sitePid != Environment.ProcessId) throw new InvalidOperationException("无法确定启动器内容窗口。");
        session.Window = hwnd;
        session.Placement = Placement.Create();
        Check(GetWindowPlacement(hwnd, ref session.Placement), "读取游戏窗口位置");
        session.Timer = DispatcherQueue.CreateTimer();
        session.Timer.Interval = TimeSpan.FromMilliseconds(250);
        session.Timer.Tick += GameHostTick;
        session.Timer.Start();
        Check(SetProp(hwnd, session.Marker, 1), "标记本局游戏窗口");
        session.Marked = true;
        RequireOwned(session);
        var callback = new WindowSubclassProc(GameHostProc);
        Check(SetWindowSubclass(_mainHwnd, callback, GameHostSubclassId, 0), "安装宿主窗口处理");
        session.Subclass = callback;
        session.ShellFocus = GetFocus();
        session.Navigation = NavView.Visibility;
        session.LeftHeader = NativeTitleBar.LeftHeader;
        session.TitleContent = NativeTitleBar.Content;
        session.RightHeader = NativeTitleBar.RightHeader;
        session.ShellChanged = true;
        ThemeService.ApplyTitleBar();
        NavView.Visibility = Visibility.Collapsed;
        NativeTitleBar.LeftHeader = NativeTitleBar.Content = NativeTitleBar.RightHeader = null;
        RootGrid.UpdateLayout();
        if (_newTitleBarActive == true) NativeTitleBar.RecomputeDragRegions();

        RequireOwned(session);
        if (GetParent(hwnd) != 0 || (ReadStyle(hwnd, StyleIndex) & VisibleStyle) != 0)
            throw new InvalidOperationException("首显交接期间游戏窗口已改变。");
        WriteStyle(hwnd, StyleIndex, (session.Style & ~TopLevelFrame) | ChildStyle);
        WriteStyle(hwnd, ExStyleIndex, session.ExStyle & ~TopLevelExFrame);
        ChangeGameParent(hwnd, _mainHwnd);
        FitChild(session, true);
        RequireOwned(session);
        if ((ReadStyle(hwnd, StyleIndex) & VisibleStyle) != 0) throw new InvalidOperationException("游戏在布局完成前已显示。");
        session.Attached = true;
    }

    private void FitChild(HostedSession session, bool entering)
    {
        RequireOwned(session);
        if (GetParent(session.Window) != _mainHwnd || GetParent(session.ContentSite) != _mainHwnd)
            throw new InvalidOperationException("游戏或内容窗口已离开宿主。");
        if (!GetClientRect(_mainHwnd, out var area) || area.Right <= 0 || area.Bottom <= 0 || IsIconic(_mainHwnd))
        {
            if (entering) throw new InvalidOperationException("首显交接期间启动器客户区已不可用。");
            return;
        }
        nint aboveContent = GetWindow(session.ContentSite, 3); // GW_HWNDPREV
        bool inOrder = aboveContent == session.Window;
        var origin = new POINT();
        Check(ClientToScreen(_mainHwnd, ref origin), "读取宿主客户区位置");
        if (!entering && inOrder && GetWindowRect(session.Window, out var rect) && rect.Left == origin.X && rect.Top == origin.Y &&
            rect.Right - rect.Left == area.Right && rect.Bottom - rect.Top == area.Bottom) return;
        Check(SetWindowPos(session.Window, inOrder ? 0 : aboveContent, 0, 0, area.Right, area.Bottom,
            (inOrder ? NoZOrder : 0) | NoActivate | (entering ? FrameChanged : 0)), "同步游戏子窗口尺寸");
        if (entering)
        {
            var gameOrigin = new POINT();
            if (GetParent(session.Window) != _mainHwnd || !ClientToScreen(session.Window, ref gameOrigin) ||
                gameOrigin.X != origin.X || gameOrigin.Y != origin.Y || !GetClientRect(session.Window, out var client) ||
                client.Right != area.Right || client.Bottom != area.Bottom || GetWindow(session.ContentSite, 3) != session.Window)
                throw new InvalidOperationException("游戏窗口未接受启动器布局。");
        }
    }

}
