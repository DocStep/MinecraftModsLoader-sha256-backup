using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace ModLoader.App;

public static class DarkTitleBar
{
    private static readonly Win32Properties.CustomWndProcHookCallback WndProcHook = OnWndProc;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Win32Properties.AddWndProcHookCallback(window, WndProcHook); }
        catch { }
        window.Opened += (_, _) =>
        {
            Apply(window);
            Dispatcher.UIThread.Post(() => Apply(window), DispatcherPriority.Render);
            Dispatcher.UIThread.Post(() => Apply(window), DispatcherPriority.Normal);
        };
        window.Activated += (_, _) => Apply(window);
    }

    private static IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0001 || msg == 0x0018 || msg == 0x0081)
            ApplyHandle(hWnd, false);
        return IntPtr.Zero;
    }

    private static void Apply(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;
        ApplyHandle(handle, true);
    }

    private static void ApplyHandle(IntPtr handle, bool refreshFrame)
    {
        try
        {
            var dark = 1;
            var darkResult = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
            if (darkResult != 0)
            {
                dark = 1;
                darkResult = DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
            }
            var caption = 0x00252525;
            DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
            var text = 0x00E6E6E6;
            DwmSetWindowAttribute(handle, 36, ref text, sizeof(int));
            var border = 0x003C3C3C;
            DwmSetWindowAttribute(handle, 34, ref border, sizeof(int));
            if (refreshFrame)
                SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x37);
            _ = darkResult;
        }
        catch { }
    }
}
