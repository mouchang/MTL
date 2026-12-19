using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MutsumiLauncher.Controls;

/// <summary>通过 HWND 区域裁切无边框主窗口，避免不透明窗口的 WPF 圆角漏出白底。</summary>
internal static class WindowRegionClip
{
    internal static void Apply(Window window, double radius)
    {
        if (!window.IsLoaded || window.ActualWidth <= 0 || window.ActualHeight <= 0) return;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY));
        var diameter = Math.Max(1, (int)Math.Ceiling(radius * 2 * Math.Min(dpi.DpiScaleX, dpi.DpiScaleY)));
        var region = CreateRoundRectRgn(0, 0, width + 1, height + 1, diameter, diameter);
        if (region == IntPtr.Zero) return;

        if (SetWindowRgn(handle, region, true) == 0)
            DeleteObject(region);
        // 成功后 HWND 拥有 region，系统会在替换或销毁窗口时释放它。
    }

    internal static bool HasRegion(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;

        var region = CreateRectRgn(0, 0, 1, 1);
        if (region == IntPtr.Zero) return false;
        try { return GetWindowRgn(handle, region) != 0; }
        finally { DeleteObject(region); }
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowRgn(IntPtr window, IntPtr region);
}
