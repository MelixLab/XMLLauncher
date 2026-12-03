using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LinxLauncher;

public sealed partial class MainWindow
{
    private const int StyleIndex = -16, ExStyleIndex = -20;
    private const uint CaptionStyle = 0x00c00000, ChildStyle = 0x40000000;
    // WS_OVERLAPPEDWINDOW, WS_POPUP, WS_MINIMIZE and WS_MAXIMIZE are top-level frame state.
    private const uint TopLevelFrame = 0x00cf0000 | 0x80000000 | 0x21000000;
    private const uint VisibleStyle = 0x10000000, ExTopmost = 0x00000008;
    // Remove the standalone taskbar button and non-client edges while embedded.
    private const uint TopLevelExFrame = 0x00060381 | ExTopmost;
    private const uint NoSize = 0x1, NoMove = 0x2, NoZOrder = 0x4, NoActivate = 0x10, FrameChanged = 0x20;

    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public uint Length, Flags, ShowCommand;
        public POINT Min, Max;
        public RECT Normal;
        public static Placement Create() => new() { Length = (uint)Marshal.SizeOf<Placement>() };
    }

    private static unsafe bool IsGameWindow(nint hwnd)
    {
        char* name = stackalloc char[256];
        var cls = new ReadOnlySpan<char>(name, GetClassName(hwnd, name, 256));
        if (!cls.SequenceEqual("GLFW30")) return false;
        var title = new ReadOnlySpan<char>(name, GetWindowText(hwnd, name, 256));
        // The startup bridge verifies the FML provider that hands this same HWND to Minecraft.
        if (title.SequenceEqual("Minecraft: NeoForge Loading...")) return true;
        return (title.Equals("Minecraft", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("Minecraft ", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("Minecraft*", StringComparison.OrdinalIgnoreCase)) &&
            !title.Contains("loading", StringComparison.OrdinalIgnoreCase) &&
            !title.Contains("splash", StringComparison.OrdinalIgnoreCase);
    }

    private static void Check(bool ok, string operation)
    {
        if (!ok)
        {
            int error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"{operation}失败（Win32 {error}）。");
        }
    }

    private static uint ReadStyle(nint hwnd, int index)
    {
        uint value = GetWindowLong(hwnd, index);
        Check(value != 0 || Marshal.GetLastPInvokeError() == 0, "读取游戏窗口样式");
        return value;
    }

    private static void WriteStyle(nint hwnd, int index, uint value)
    {
        uint previous = SetWindowLong(hwnd, index, value);
        Check(previous != 0 || Marshal.GetLastPInvokeError() == 0, "更改游戏窗口样式");
    }

    private static void ChangeGameParent(nint hwnd, nint parent)
    {
        nint previous = SetParent(hwnd, parent);
        Check(previous != 0 || Marshal.GetLastPInvokeError() == 0, "更改游戏父窗口");
        // While WS_CHILD is still set, SetParent(NULL) reports the desktop as the parent.
        nint actual = GetParent(hwnd);
        if (actual != parent && !(parent == 0 && actual == GetDesktopWindow())) throw new InvalidOperationException("Windows 未采用指定的游戏父窗口。");
    }

    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetParent(nint hwnd, nint parent);
    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint parent, POINT point, uint skip);

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW")] private static extern unsafe int GetClassName(nint hwnd, char* name, int capacity);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW")] private static extern unsafe int GetWindowText(nint hwnd, char* text, int capacity);
    [DllImport("user32.dll")] private static extern nint GetWindowDpiAwarenessContext(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)] private static extern uint GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)] private static extern uint SetWindowLong(nint hwnd, int index, uint style);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowPlacement(nint hwnd, ref Placement placement);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPlacement(nint hwnd, ref Placement placement);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetProp(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint RemoveProp(nint hwnd, string name);
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint hwnd, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
}
