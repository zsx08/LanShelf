using Microsoft.Win32;
using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace LanShelf.Windows;

internal static class WindowsDesktop
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "LanShelf";
    internal const int DpiChanged = 0x02E0;
    internal const int DisplayChanged = 0x007E;
    internal const int SettingChanged = 0x001A;
    internal const int Hotkey = 0x0312;
    internal const int ToggleHotkey = 1;
    internal const int ClipboardHotkey = 2;

    internal static Forms.Screen SelectScreen(string device) => Forms.Screen.AllScreens
        .FirstOrDefault(screen => screen.DeviceName == device) ?? Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];

    internal static double Scale(Forms.Screen screen)
    {
        var point = new NativePoint(screen.Bounds.Left, screen.Bounds.Top);
        var handle = MonitorFromPoint(point, 2);
        return GetDpiForMonitor(handle, 0, out var x, out _) == 0 && x > 0 ? x / 96.0 : 1;
    }

    internal static void Place(IntPtr window, Rectangle frame)
    {
        // Keep the existing z-order and preserve the foreground application.
        SetWindowPos(window, IntPtr.Zero, frame.Left, frame.Top, frame.Width, frame.Height, 0x0214);
    }

    internal static bool ForegroundFills(Forms.Screen screen)
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == GetShellWindow() || foreground == GetDesktopWindow() ||
            !IsWindowVisible(foreground) || IsIconic(foreground))
            return false;
        GetWindowThreadProcessId(foreground, out var process);
        if (process == (uint)Environment.ProcessId)
            return false;
        if (DwmGetWindowAttribute(foreground, 9, out var bounds, Marshal.SizeOf<NativeRect>()) != 0 &&
            !GetWindowRect(foreground, out bounds))
            return false;
        return DesktopLayout.FillsDisplay(bounds.Rectangle, screen.Bounds);
    }

    internal static bool Register(IntPtr window, int id, uint key) => RegisterHotKey(window, id, 0x4003, key);
    internal static void Unregister(IntPtr window, int id) => UnregisterHotKey(window, id);
    internal static bool DragButtonDown() => GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0;

    internal static bool StartupRegistered
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunPath);
            return key?.GetValue(RunName) is string;
        }
    }

    internal static void SetStartup(bool start)
    {
        if (!start)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
            existing?.DeleteValue(RunName, throwOnMissingValue: false);
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunPath);
        var path = Environment.ProcessPath ?? throw new System.IO.IOException("无法定位 LanShelf 程序。");
        var command = $"\"{path}\" --startup";
        if (command.Length > 260)
            throw new System.IO.IOException("程序路径过长，无法加入 Windows 登录启动项。");
        key.SetValue(RunName, command, RegistryValueKind.String);
    }

    internal static bool SystemPrefersLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int flag && flag == 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left, Top, Right, Bottom;
        internal readonly Rectangle Rectangle => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out NativeRect bounds, int length);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
