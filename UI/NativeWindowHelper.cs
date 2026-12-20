using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OmniPortal.UI;

internal static class NativeWindowHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWCP_ROUND = 2;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, IntPtr lpvBits);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    public static void ApplyWin11ThemeChrome(Window window, bool isDark, int captionColorRef, int borderColorRef)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int dark = isDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int round = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColorRef, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
    }

    /// <summary>
    /// Positions a popup window cleanly inside the monitor's work area right next to the system tray click (PerMonitorV2 DPI safe).
    /// </summary>
    public static void PositionFlyoutNearTray(Window flyout, int clickPhysX, int clickPhysY)
    {
        var pt = new POINT { X = clickPhysX, Y = clickPhysY };
        IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMon == IntPtr.Zero || !GetMonitorInfoW(hMon, ref mi))
            return;

        Matrix fromDevice = Matrix.Identity;
        var src = PresentationSource.FromVisual(flyout);
        if (src?.CompositionTarget != null)
            fromDevice = src.CompositionTarget.TransformFromDevice;

        Point workTl = fromDevice.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top));
        Point workBr = fromDevice.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom));
        Point clickDip = fromDevice.Transform(new Point(clickPhysX, clickPhysY));

        double w = flyout.ActualWidth > 0 ? flyout.ActualWidth : flyout.Width;
        double h = flyout.ActualHeight > 0 ? flyout.ActualHeight : 340;

        const double margin = 12.0;
        double left = Math.Clamp(clickDip.X - w * 0.5, workTl.X + margin, Math.Max(workTl.X + margin, workBr.X - w - margin));

        // If taskbar is at top, anchor near top of work area; otherwise anchor above bottom taskbar
        bool taskbarAtTop = mi.rcWork.Top > mi.rcMonitor.Top && clickPhysY < (mi.rcMonitor.Top + mi.rcMonitor.Bottom) / 2;
        double top = taskbarAtTop
            ? workTl.Y + margin
            : Math.Max(workTl.Y + margin, workBr.Y - h - margin);

        flyout.Left = Math.Round(left);
        flyout.Top = Math.Round(top);
    }

    private static byte[] RenderIconPixels(int sz, bool activeGameMode)
    {
        double s = sz;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            double pad = s * 0.045;
            double box = s - pad * 2.0;
            double radius = box * 0.27;

            var c1 = activeGameMode ? Color.FromRgb(16, 218, 138) : Color.FromRgb(99, 102, 241);
            var cMid = activeGameMode ? Color.FromRgb(20, 184, 166) : Color.FromRgb(14, 165, 233);
            var c2 = activeGameMode ? Color.FromRgb(12, 132, 98) : Color.FromRgb(16, 185, 129);

            var bg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            bg.GradientStops.Add(new GradientStop(c1, 0.0));
            bg.GradientStops.Add(new GradientStop(cMid, 0.52));
            bg.GradientStops.Add(new GradientStop(c2, 1.0));
            bg.Freeze();
            dc.DrawRoundedRectangle(bg, null, new Rect(pad, pad, box, box), radius, radius);

            var gloss = new LinearGradientBrush { StartPoint = new Point(0.15, 0), EndPoint = new Point(0.85, 0.65) };
            gloss.GradientStops.Add(new GradientStop(Color.FromArgb(84, 255, 255, 255), 0.0));
            gloss.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
            gloss.Freeze();
            double penW = Math.Max(1.0, s * 0.025);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(78, 255, 255, 255)), penW);
            pen.Freeze();
            dc.DrawRoundedRectangle(gloss, pen, new Rect(pad + penW * 0.5, pad + penW * 0.5, box - penW, box - penW), radius * 0.96, radius * 0.96);

            double ringPenW = Math.Max(1.2, s * 0.048);
            var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(115, 255, 255, 255)), ringPenW);
            ringPen.Freeze();
            dc.DrawEllipse(null, ringPen, new Point(s * 0.5, s * 0.5), s * 0.335, s * 0.335);

            var bolt = new StreamGeometry();
            using (var ctx = bolt.Open())
            {
                ctx.BeginFigure(new Point(s * 0.555, s * 0.225), true, true);
                ctx.PolyLineTo(new[]
                {
                    new Point(s * 0.335, s * 0.530),
                    new Point(s * 0.490, s * 0.530),
                    new Point(s * 0.440, s * 0.775),
                    new Point(s * 0.665, s * 0.468),
                    new Point(s * 0.510, s * 0.468)
                }, true, true);
            }
            bolt.Freeze();
            dc.DrawGeometry(Brushes.White, null, bolt);
        }

        var rtb = new RenderTargetBitmap(sz, sz, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var pixels = new byte[sz * sz * 4];
        rtb.CopyPixels(pixels, sz * 4, 0);
        return pixels;
    }

    public static IntPtr CreateTrayHIcon(bool activeGameMode, int sz = 32)
    {
        byte[] pixels = RenderIconPixels(sz, activeGameMode);
        IntPtr pColorBits = Marshal.AllocHGlobal(pixels.Length);
        IntPtr pMaskBits = Marshal.AllocHGlobal(sz * sz / 8);
        try
        {
            Marshal.Copy(pixels, 0, pColorBits, pixels.Length);
            var zeros = new byte[sz * sz / 8];
            Marshal.Copy(zeros, 0, pMaskBits, zeros.Length);

            IntPtr hColor = CreateBitmap(sz, sz, 1, 32, pColorBits);
            IntPtr hMask = CreateBitmap(sz, sz, 1, 1, pMaskBits);
            try
            {
                var ii = new ICONINFO { fIcon = true, hbmColor = hColor, hbmMask = hMask };
                return CreateIconIndirect(ref ii);
            }
            finally
            {
                DeleteObject(hColor);
                DeleteObject(hMask);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pColorBits);
            Marshal.FreeHGlobal(pMaskBits);
        }
    }

    public static void FreeHIcon(IntPtr hIcon)
    {
        if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
    }

    public static ImageSource CreateWindowIconSource()
    {
        IntPtr hIcon = CreateTrayHIcon(false, 48);
        try
        {
            return Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }
}
