using System.ComponentModel;
using System.Diagnostics;
using LinxLauncher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LinxLauncher;

public sealed partial class MainWindow
{
    // Caller retries only this result and releases the reservation on timeout/cancellation.
    public const string GameWindowPendingReason = "正在等待本次游戏的渲染窗口。";
    public static readonly nint GameHostReservationOnly = -1;
    private HostedSession? _hostedGame;
    public bool HasEmbeddedGame => _hostedGame != null;
    internal bool HasGameSurface => _hostedGame?.ShellChanged == true;

    private sealed class HostedSession(Guid id, Process process) : IDisposable
    {
        public readonly Guid Id = id;
        // OpenProcess pins an independent OS handle. The caller can dispose its Process immediately.
        public readonly Process Process = process;
        public readonly string Marker = $"XMLLauncher.GameHost.{id:N}";
        public nint Window, ContentSite;
        public bool ShellChanged;
        public Visibility Navigation;
        public UIElement? LeftHeader, TitleContent, RightHeader;
        public uint Thread;
        public uint Style, ExStyle;
        public Placement Placement;
        public bool Marked, Attached, Confirmed, Releasing, Busy, ClosePosted, SeenVisible, RestoreErrorLogged;
        public int InvalidWindowTicks;
        public nint ShellFocus;
        public WindowSubclassProc? Subclass;
        public DispatcherQueueTimer? Timer;

        public bool OwnsWindow => Marked && !Process.HasExited &&
            GetWindowThreadProcessId(Window, out var pid) == Thread && pid == Process.Id && GetProp(Window, Marker) == 1;

        public void Dispose() => Process.Dispose();
    }

    // A pinned process handle ties the journal PID and its creation time to this reservation.
    private HostedSession? ReserveGame(Process game, Guid sessionId, out string reason)
    {
        reason = "游戏进程与本次启动记录不匹配。";
        if (game.HasExited || game.Id == Environment.ProcessId) return null;
        if (_hostedGame is { Busy: false } old && old.Process.HasExited) ReleaseEmbeddedGame(old.Id);
        var created = game.StartTime.ToUniversalTime();
        if (_hostedGame is { } current)
        {
            if (current.Id != sessionId) { reason = "另一个游戏已占用启动器窗口。"; return null; }
            if (current.Releasing || current.Busy) { reason = "游戏窗口正在切换。"; return null; }
            return current.Process.Id == game.Id && current.Process.StartTime.ToUniversalTime() == created ? current : null;
        }
        var record = SessionRecorder.ReadSnapshot(sessionId);
        if (record == null || record.SessionId != sessionId || record.Terminal || record.ExitUtc != null ||
            record.JavaPid != game.Id || record.JavaCreatedUtc?.UtcDateTime != created) return null;
        var pinned = SessionHistory.OpenProcess(game.Id, record.JavaCreatedUtc);
        if (pinned == null) return null;
        return _hostedGame = new HostedSession(sessionId, pinned);
    }

    // The bridge calls this on the UI thread only after receiving the game's SHOWN receipt.
    public bool IsEmbeddedGameWindow(Guid sessionId, nint hwnd)
    {
        if (!DispatcherQueue.HasThreadAccess || _hostedGame is not { Attached: true, Releasing: false } session ||
            session.Id != sessionId || session.Window != hwnd || !session.OwnsWindow || GetParent(hwnd) != _mainHwnd ||
            (GetWindowLong(hwnd, StyleIndex) & (VisibleStyle | ChildStyle | TopLevelFrame)) != (VisibleStyle | ChildStyle)) return false;
        session.Confirmed = true;
        return true;
    }

    public bool RequestEmbeddedGameClose(Guid sessionId)
    {
        if (!DispatcherQueue.HasThreadAccess || _hostedGame is not { Attached: true, Releasing: false } session ||
            session.Id != sessionId) return false;
        if (!session.OwnsWindow || GetParent(session.Window) != _mainHwnd) return false;
        return PostGameClose(session);
    }

    private static bool PostGameClose(HostedSession session)
    {
        if (session.ClosePosted) return true;
        // GLFW handles WM_CLOSE on its own event loop. Minecraft can flush the world and stop the JVM.
        session.ClosePosted = PostMessage(session.Window, 0x0010, 0, 0);
        if (!session.ClosePosted) Log.Warn("无法向 Minecraft 发送正常关闭请求。");
        return session.ClosePosted;
    }

    public bool FocusEmbeddedGame(Guid sessionId)
    {
        if (!DispatcherQueue.HasThreadAccess || _hostedGame is not { Attached: true, Releasing: false, Busy: false } session ||
            session.Id != sessionId || !session.OwnsWindow) return false;
        if (TrayService.WindowHidden) TrayService.ShowMainWindow();
        if (IsIconic(_mainHwnd)) ShowWindow(_mainHwnd, 9);
        if (GetParent(session.Window) != _mainHwnd || !IsWindowVisible(session.Window) || IsHungAppWindow(session.Window)) return false;
        nint foreground = GetForegroundWindow();
        if (foreground != _mainHwnd && !(foreground == 0 && GetActiveWindow() == _mainHwnd) &&
            !SetForegroundWindow(_mainHwnd)) return false;
        SetFocus(session.Window);
        return GetFocus() == session.Window;
    }

    private static bool IsWindowTeardownError(Win32Exception error) => error.NativeErrorCode is 87 or 1400;

    private static void RequireOwned(HostedSession session)
    {
        if (!session.OwnsWindow) throw new InvalidOperationException("本次游戏窗口已关闭。");
    }

    private void GameHostTick(DispatcherQueueTimer sender, object args)
    {
        if (_hostedGame is not { Busy: false } session || session.Timer != sender) return;
        if (session.Releasing || !session.OwnsWindow) { ReleaseEmbeddedGame(session.Id); return; }
        if (!session.Attached || IsHungAppWindow(session.Window)) return;
        try
        {
            if ((ReadStyle(session.Window, StyleIndex) & (ChildStyle | TopLevelFrame)) != ChildStyle)
            {
                ReleaseEmbeddedGame(session.Id);
                return;
            }
            FitChild(session, false);
            session.InvalidWindowTicks = 0;
        }
        catch (Win32Exception ex) when (IsWindowTeardownError(ex) && ++session.InvalidWindowTicks < 4)
        {
            // GLFW can destroy its HWND before the final input message returns or Java exits.
            // Recheck identity next tick before doing anything to this handle.
        }
        catch (Exception ex)
        {
            if (session.OwnsWindow) Log.Warn("游戏窗口布局中断：" + ex.Message);
            ReleaseEmbeddedGame(session.Id);
        }
    }

    private static readonly nuint GameHostSubclassId = 0x584D4C;
    private nint GameHostProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        var session = _hostedGame;
        if (session != null)
        {
            try
            {
                // Detach a live child before Windows destroys the host's window tree.
                if (message == 0x0002) ReleaseEmbeddedGame(session.Id);
                else if (message == 0x0010 || (message == 0x0112 && (wParam & 0xfff0) == 0xf060))
                {
                    RequestEmbeddedGameClose(session.Id);
                    return 0;
                }
            }
            catch (Exception ex) { Log.Warn("游戏宿主窗口消息：" + ex.Message); }
        }
        nint result = DefSubclassProc(hwnd, message, wParam, lParam);
        if (message == 0x0005 && session is { Attached: true, Busy: false, Releasing: false } &&
            session == _hostedGame && !IsHungAppWindow(session.Window))
        {
            try { FitChild(session, false); } catch (Exception ex) { Log.Warn("同步游戏子窗：" + ex.Message); }
        }
        return result;
    }

    public void ReleaseEmbeddedGame(Guid sessionId)
    {
        if (!DispatcherQueue.HasThreadAccess || _hostedGame is not { } session || session.Id != sessionId) return;
        session.Releasing = true;
        if (session.Busy) return;
        session.Busy = true;
        try
        {
            if (session.OwnsWindow)
            {
                var hwnd = session.Window;
                var parent = GetParent(hwnd);
                if (!session.Confirmed && parent == _mainHwnd)
                {
                    // An ACK may be in flight. Keep the authenticated child in this tree even if
                    // GLFW shows it after cancellation. The timer restores the shell when it dies.
                    PostGameClose(session);
                    return;
                }
                if (parent == _mainHwnd || parent == 0 || parent == GetDesktopWindow())
                {
                    if (IsHungAppWindow(hwnd)) return; // Timer retries once the render thread is responsive.
                    if (GetFocus() == hwnd) SetFocus(_mainHwnd);
                    bool visible = (ReadStyle(hwnd, StyleIndex) & VisibleStyle) != 0;
                    session.SeenVisible |= visible;
                    if (visible) ShowWindow(hwnd, 0);
                    if (parent == _mainHwnd) ChangeGameParent(hwnd, 0);
                    RequireOwned(session);
                    bool topmost = (ReadStyle(hwnd, ExStyleIndex) & ExTopmost) != 0;
                    WriteStyle(hwnd, StyleIndex, session.Style & ~VisibleStyle);
                    WriteStyle(hwnd, ExStyleIndex, session.ExStyle);
                    Check(SetWindowPos(hwnd, topmost ? -2 : 0, 0, 0, 0, 0,
                        (topmost ? 0 : NoZOrder) | NoMove | NoSize | NoActivate | FrameChanged), "恢复游戏独立窗框");
                    var placement = session.Placement;
                    if (!session.SeenVisible) placement.ShowCommand = 0;
                    else if (placement.ShowCommand is 0 or 1 or 9) placement.ShowCommand = 4;
                    Check(SetWindowPlacement(hwnd, ref placement), "恢复游戏原窗口位置");
                }
                RemoveProp(hwnd, session.Marker);
                session.Marked = false;
            }
            if (session.ShellChanged)
            {
                NativeTitleBar.LeftHeader = session.LeftHeader;
                NativeTitleBar.Content = session.TitleContent;
                NativeTitleBar.RightHeader = session.RightHeader;
                NavView.Visibility = session.Navigation;
                RootGrid.UpdateLayout();
                if (_newTitleBarActive == true) NativeTitleBar.RecomputeDragRegions();
                QueueTitleBarLayout();
                if (GetForegroundWindow() == _mainHwnd && IsChild(_mainHwnd, session.ShellFocus)) SetFocus(session.ShellFocus);
                session.ShellChanged = false;
                ThemeService.ApplyTitleBar();
            }
            if (session.Subclass != null)
                Check(RemoveWindowSubclass(_mainHwnd, session.Subclass, GameHostSubclassId), "移除游戏宿主窗口处理");
            if (session.Timer != null) { session.Timer.Stop(); session.Timer.Tick -= GameHostTick; }
            _hostedGame = null;
            session.Dispose();
        }
        catch (Exception ex)
        {
            if (ex is Win32Exception native && IsWindowTeardownError(native) && ++session.InvalidWindowTicks < 4) return;
            if (!session.RestoreErrorLogged) Log.Warn("游戏宿主将重试恢复：" + ex.Message);
            session.RestoreErrorLogged = true;
        }
        finally { session.Busy = false; }
    }
}
