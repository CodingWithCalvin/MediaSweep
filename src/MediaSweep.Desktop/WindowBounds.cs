using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace MediaSweep.Desktop;

public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WorkAreaHook);
    }

    private nint WorkAreaHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        const uint MONITOR_DEFAULTTONEAREST = 2;
        if (message != WM_GETMINMAXINFO) return 0;

        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return 0;

        // A borderless window otherwise maximizes over the taskbar. Win32 expects
        // physical pixels relative to the monitor, including any top or left taskbar.
        var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        limits.MaxPosition.X = info.Work.Left - info.Monitor.Left;
        limits.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
        limits.MaxSize.X = info.Work.Right - info.Work.Left;
        limits.MaxSize.Y = info.Work.Bottom - info.Work.Top;

        // Handling this message also takes over WPF's minimum resize constraints.
        var dpi = VisualTreeHelper.GetDpi(this);
        limits.MinTrackSize.X = Math.Min((int)Math.Ceiling(MinWidth * dpi.DpiScaleX), limits.MaxSize.X);
        limits.MinTrackSize.Y = Math.Min((int)Math.Ceiling(MinHeight * dpi.DpiScaleY), limits.MaxSize.Y);
        Marshal.StructureToPtr(limits, lParam, false);
        handled = true;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointI { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectI { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public PointI Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public RectI Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}
