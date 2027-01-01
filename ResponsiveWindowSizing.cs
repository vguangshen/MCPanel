using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MCPanel;

/// <summary>
/// Default main-window bounds, sized like the original ITMC panel
/// (服务器管理软件, YunClient.exe): an 800×632 window centred on the screen.
/// All values are in DIPs, so Windows display scaling is already accounted
/// for, exactly as the original WinForms window scaled with the system DPI.
/// </summary>
internal static class ResponsiveWindowSizing
{
    /// <summary>Client size of the original ITMC panel's main window (YunClient: ClientSize 800×632, MinimumSize 800×600).</summary>
    public static readonly Size DefaultWindowSize = new(800d, 632d);
    // Shrink only when the physical work area cannot hold the fixed design.
    public static Rect DefaultBounds(Rect workArea)
    {
        var fit = Math.Min(1d, Math.Min(workArea.Width / DefaultWindowSize.Width,
            workArea.Height / DefaultWindowSize.Height));
        var width = Math.Max(1d, Math.Floor(DefaultWindowSize.Width * fit));
        var height = Math.Max(1d, Math.Floor(DefaultWindowSize.Height * fit));
        return new Rect(workArea.Left + Math.Round((workArea.Width - width) / 2d),
            workArea.Top + Math.Round((workArea.Height - height) / 2d), width, height);
    }

    /// <summary>The work area (screen minus taskbar) of the window's monitor, in DIPs.</summary>
    internal static bool TryGetWorkArea(Window window, out Rect workArea)
    {
        workArea = Rect.Empty;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        var fromDevice = Matrix.Identity;
        if (PresentationSource.FromVisual(window)?.CompositionTarget is { } compositionTarget)
        {
            fromDevice = compositionTarget.TransformFromDevice;
        }

        var topLeft = fromDevice.Transform(new Point(info.WorkArea.Left, info.WorkArea.Top));
        var bottomRight = fromDevice.Transform(new Point(info.WorkArea.Right, info.WorkArea.Bottom));
        workArea = new Rect(topLeft, bottomRight);
        return workArea.Width >= 1d && workArea.Height >= 1d;
    }

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
