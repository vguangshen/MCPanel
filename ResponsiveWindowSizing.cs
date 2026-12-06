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

    /// <summary>The window never touches the work-area edges.</summary>
    public const double MaximumWorkAreaFill = 0.94d;

    public const double MinimumWindowWidth = 600d;
    public const double MinimumWindowHeight = 360d;

    /// <summary>
    /// Default bounds inside <paramref name="workArea"/> (DIPs): the ITMC
    /// panel size times <paramref name="uiScale"/>, so a scaled interface
    /// keeps the same logical size, centred on the work area. Screens too
    /// small for it get the same 800:632 aspect shrunk to fit.
    /// </summary>
    public static Rect DefaultBounds(Rect workArea, double uiScale = 1d)
    {
        var workWidth = Math.Max(1d, workArea.Width);
        var workHeight = Math.Max(1d, workArea.Height);
        var scale = Math.Max(1d, uiScale);
        var width = DefaultWindowSize.Width * scale;
        var height = DefaultWindowSize.Height * scale;

        // Keep the aspect while fitting both dimensions.
        var fit = Math.Min(1d, Math.Min(workWidth * MaximumWorkAreaFill / width, workHeight * MaximumWorkAreaFill / height));
        width = Math.Max(Math.Min(MinimumWindowWidth, workWidth), Math.Floor(width * fit));
        height = Math.Max(Math.Min(MinimumWindowHeight, workHeight), Math.Floor(height * fit));

        var left = workArea.Left + Math.Max(0d, Math.Round((workWidth - width) / 2d));
        var top = workArea.Top + Math.Max(0d, Math.Round((workHeight - height) / 2d));
        return new Rect(left, top, width, height);
    }

    /// <summary>
    /// The work area (DIPs) the interface is designed for: a 1080p screen at
    /// 100% scaling, where the interface is drawn at scale 1.
    /// </summary>
    public static readonly Size ReferenceWorkArea = new(1920d, 1040d);

    /// <summary>Largest interface scale, reached on a 4K screen at 100% scaling.</summary>
    public const double MaximumUiScale = 2d;

    /// <summary>Scales are rounded to this step so similar screens look identical.</summary>
    public const double UiScaleStep = 0.05d;

    /// <summary>
    /// How much larger the whole interface (text, buttons, cards, spacing) is
    /// drawn on this screen. The default window grows by the same factor
    /// (<see cref="DefaultBounds"/>), so every component keeps the same
    /// proportion to the window, and the window to the screen, on every monitor.
    /// Screens smaller than the reference stay at 1: Windows display scaling
    /// already sized them for reading, and shrinking text would hurt it;
    /// those screens use the compact layouts instead.
    /// </summary>
    public static double UiScale(Rect workArea)
    {
        var width = Math.Max(1d, workArea.Width);
        var height = Math.Max(1d, workArea.Height);
        var linear = Math.Sqrt(width * height / (ReferenceWorkArea.Width * ReferenceWorkArea.Height));
        var stepped = Math.Floor(linear / UiScaleStep + 1e-6) * UiScaleStep;
        return Math.Round(Math.Max(1d, Math.Min(MaximumUiScale, stepped)), 2);
    }

    /// <summary>The interface scale for the monitor the window is on, or 1 when unknown.</summary>
    public static double UiScaleForCurrentMonitor(Window window) =>
        TryGetWorkArea(window, out var workArea) ? UiScale(workArea) : 1d;

    /// <summary>
    /// Applies <see cref="DefaultBounds"/> for the monitor the window is on.
    /// <paramref name="uiScale"/> grows the window and its minimum size so a
    /// scaled interface keeps the same logical size.
    /// </summary>
    public static void FitToCurrentMonitor(Window window, double uiScale = 1d)
    {
        if (!TryGetWorkArea(window, out var workArea))
        {
            return;
        }

        var bounds = DefaultBounds(workArea, uiScale);
        window.MinWidth = Math.Min(MinimumWindowWidth * uiScale, Math.Floor(workArea.Width * MaximumWorkAreaFill));
        window.MinHeight = Math.Min(MinimumWindowHeight * uiScale, Math.Floor(workArea.Height * MaximumWorkAreaFill));
        // A maximized window keeps its size; changing Width/Height here would
        // only replace the bounds it restores to with a squeezed copy.
        if (window.WindowState != WindowState.Normal)
        {
            return;
        }

        window.Width = bounds.Width;
        window.Height = bounds.Height;
        window.Left = bounds.Left;
        window.Top = bounds.Top;
    }

    /// <summary>The work area (screen minus taskbar) of the window's monitor, in DIPs.</summary>
    private static bool TryGetWorkArea(Window window, out Rect workArea)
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

    private const int WmGetMinMaxInfo = 0x0024;

    /// <summary>
    /// Window hook for a borderless window: without it a maximized
    /// WindowStyle=None window covers the whole monitor, taskbar included,
    /// and hangs past its edges. Limits the maximized size to the work area.
    /// </summary>
    public static IntPtr LimitMaximizedToWorkArea(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return IntPtr.Zero;
        }

        var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        limits.MaxPosition.X = info.WorkArea.Left - info.Monitor.Left;
        limits.MaxPosition.Y = info.WorkArea.Top - info.Monitor.Top;
        limits.MaxSize.X = info.WorkArea.Right - info.WorkArea.Left;
        limits.MaxSize.Y = info.WorkArea.Bottom - info.WorkArea.Top;
        Marshal.StructureToPtr(limits, lParam, false);
        // Leave handled false so WPF still applies MinWidth/MinHeight.
        return IntPtr.Zero;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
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
