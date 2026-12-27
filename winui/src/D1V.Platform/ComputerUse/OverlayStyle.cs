using System.Runtime.InteropServices;

namespace D1V.Platform.ComputerUse;

/// <summary>The window styles of the computer use overlay.</summary>
public static class OverlayStyle
{
    /// <summary>Never takes the focus, stays off the taskbar and out of screen captures.</summary>
    public static void Apply(IntPtr hwnd)
    {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        var style = (long)GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, (IntPtr)(style | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
