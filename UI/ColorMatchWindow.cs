using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using OmniPortal.Core;
using OmniPortal.Core.Display;

namespace OmniPortal.UI;

/// <summary>
/// On-demand, zero-idle-cost multi-monitor color matching &amp; calibration reference card suite.
/// Spawns synchronized borderless patterns on all active displays simultaneously so the user can
/// visually match an external monitor's white point, brightness, grayscale, gamma &amp; saturation to a reference screen.
/// Press 1-6 or Left/Right to switch patterns across ALL screens; Esc to close and free 100% memory.
/// </summary>
internal static class ColorMatchCoordinator
{
    private static readonly List<ColorMatchWindow> _windows = new();
    private static int _currentPattern;

    private static readonly string[] PatternNames =
    {
        "1 · 纯白白点",
        "2 · 灰阶阶梯",
        "3 · 黑白电平",
        "4 · 标准色卡/肤色",
        "5 · 冷暖白对比",
        "6 · Gamma 2.2"
    };

    public static void ToggleOrOpen(PortalEngine engine)
    {
        if (_windows.Count > 0)
        {
            CloseAll();
            return;
        }

        _currentPattern = 0;
        var rects = GetMonitorWorkRects();
        var monitors = engine.Display.GetMonitors(forceRefresh: false);

        foreach (var (devName, rect) in rects)
        {
            var info = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, devName, StringComparison.OrdinalIgnoreCase));
            var win = new ColorMatchWindow(engine, devName, info, rect, _currentPattern, PatternNames);
            win.PatternSelected += SetPatternAll;
            win.CloseAllRequested += CloseAll;
            _windows.Add(win);
        }

        if (_windows.Count == 0)
        {
            var win = new ColorMatchWindow(engine, "", null, new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight), _currentPattern, PatternNames);
            win.PatternSelected += SetPatternAll;
            win.CloseAllRequested += CloseAll;
            _windows.Add(win);
        }

        foreach (var w in _windows)
            w.Show();
    }

    public static void SetPatternAll(int index)
    {
        int count = PatternNames.Length;
        _currentPattern = ((index % count) + count) % count;
        foreach (var w in _windows)
            w.ApplyPattern(_currentPattern);
    }

    public static void CloseAll()
    {
        var copy = _windows.ToList();
        _windows.Clear();
        foreach (var w in copy)
        {
            w.PatternSelected -= SetPatternAll;
            w.CloseAllRequested -= CloseAll;
            try { w.Close(); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static List<(string DeviceName, RECT Bounds)> GetMonitorPhysicalRects()
    {
        var list = new List<(string, RECT)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, IntPtr _, IntPtr _) =>
        {
            var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            if (GetMonitorInfoW(hMon, ref mi))
                list.Add((mi.szDevice, mi.rcMonitor));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static List<(string DeviceName, Rect Bounds)> GetMonitorWorkRects()
    {
        var list = new List<(string, Rect)>();
        foreach (var (dev, rc) in GetMonitorPhysicalRects())
            list.Add((dev, new Rect(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top)));
        return list;
    }

    internal static void MoveWindowPhysical(Window window, Rect physBounds)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */,
                (int)physBounds.X, (int)physBounds.Y,
                (int)physBounds.Width, (int)physBounds.Height,
                0x0040 /* SWP_SHOWWINDOW */);
        }
    }
}

internal sealed class ColorMatchWindow : Window
{
    private readonly PortalEngine _engine;
    private readonly string _deviceName;
    private readonly DisplayMonitorInfo? _info;
    private readonly Rect _physBounds;
    private readonly string[] _patternNames;
    private readonly Grid _canvasHost = new();
    private readonly List<Button> _tabButtons = new();
    private readonly TextBlock _lblInfo = new();
    private readonly TextBlock _lblBri = new();
    private Slider? _briSlider;
    private int _patternIndex;

    public event Action<int>? PatternSelected;
    public event Action? CloseAllRequested;

    public ColorMatchWindow(
        PortalEngine engine,
        string deviceName,
        DisplayMonitorInfo? info,
        Rect physBounds,
        int initialPattern,
        string[] patternNames)
    {
        _engine = engine;
        _deviceName = deviceName;
        _info = info;
        _physBounds = physBounds;
        _patternIndex = initialPattern;
        _patternNames = patternNames;

        Title = $"色差校准 · {info?.FriendlyName ?? deviceName}";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.White;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        var root = new Grid();
        root.Children.Add(_canvasHost);
        root.Children.Add(BuildFloatingBar());
        Content = root;

        SourceInitialized += (_, _) => ColorMatchCoordinator.MoveWindowPhysical(this, _physBounds);
        Loaded += (_, _) =>
        {
            ColorMatchCoordinator.MoveWindowPhysical(this, _physBounds);
            ApplyPattern(_patternIndex);
            Focus();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseAllRequested?.Invoke();
            }
            else if (e.Key == Key.Right || e.Key == Key.Space)
            {
                e.Handled = true;
                PatternSelected?.Invoke(_patternIndex + 1);
            }
            else if (e.Key == Key.Left)
            {
                e.Handled = true;
                PatternSelected?.Invoke(_patternIndex - 1);
            }
            else if (e.Key >= Key.D1 && e.Key <= Key.D6)
            {
                e.Handled = true;
                PatternSelected?.Invoke(e.Key - Key.D1);
            }
        };

        MouseWheel += (_, e) =>
        {
            if (_briSlider != null && _info?.SupportsBrightness == true)
            {
                int next = Math.Clamp((int)_briSlider.Value + (e.Delta > 0 ? 2 : -2), 0, 100);
                _briSlider.Value = next;
                e.Handled = true;
            }
        };
    }

    private Border BuildFloatingBar()
    {
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(228, 18, 22, 31)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(20, 0, 20, 22),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var stack = new StackPanel { Orientation = Orientation.Vertical };

        // Top row: monitor name + brightness slider + close
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        var btnClose = new Button
        {
            Content = "退出校准 (Esc)",
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(140, 220, 68, 68)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 11.5,
            Cursor = Cursors.Hand
        };
        btnClose.Click += (_, _) => CloseAllRequested?.Invoke();
        DockPanel.SetDock(btnClose, Dock.Right);
        topRow.Children.Add(btnClose);

        string hdrText = _info?.SupportsHdr == true
            ? (_info.HdrEnabled ? " · HDR 开（建议先关）" : " · SDR")
            : "";
        _lblInfo.Text = $"{_info?.FriendlyName ?? _deviceName}  ({_info?.Width ?? (int)_physBounds.Width}×{_info?.Height ?? (int)_physBounds.Height} · {_info?.CurrentHz ?? 0}Hz{hdrText})";
        _lblInfo.Foreground = new SolidColorBrush(Color.FromRgb(236, 240, 248));
        _lblInfo.FontSize = 12;
        _lblInfo.FontWeight = FontWeights.SemiBold;
        _lblInfo.VerticalAlignment = VerticalAlignment.Center;
        _lblInfo.Margin = new Thickness(0, 0, 14, 0);
        topRow.Children.Add(_lblInfo);

        if (_info?.SupportsBrightness == true)
        {
            var briPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 14, 0) };
            var briLabel = new TextBlock { Text = "亮度", Foreground = new SolidColorBrush(Color.FromRgb(180, 190, 210)), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            _briSlider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                Value = _info.Brightness,
                Width = 140,
                VerticalAlignment = VerticalAlignment.Center,
                IsSnapToTickEnabled = true,
                TickFrequency = 1
            };
            _lblBri.Text = $"{_info.Brightness}%";
            _lblBri.Foreground = new SolidColorBrush(Color.FromRgb(110, 175, 255));
            _lblBri.FontSize = 11.5;
            _lblBri.FontWeight = FontWeights.SemiBold;
            _lblBri.Width = 36;
            _lblBri.Margin = new Thickness(6, 0, 0, 0);
            _lblBri.VerticalAlignment = VerticalAlignment.Center;

            _briSlider.ValueChanged += (_, e) =>
            {
                int val = (int)Math.Round(e.NewValue);
                _lblBri.Text = $"{val}%";
                _engine.Display.QueueSetBrightness(_deviceName, val, linkAll: false);
            };

            briPanel.Children.Add(briLabel);
            briPanel.Children.Add(_briSlider);
            briPanel.Children.Add(_lblBri);
            topRow.Children.Add(briPanel);
        }

        stack.Children.Add(topRow);

        // Bottom row: synchronized pattern tabs
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        for (int i = 0; i < _patternNames.Length; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Content = _patternNames[i],
                FontSize = 11.5,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) => PatternSelected?.Invoke(idx);
            _tabButtons.Add(btn);
            tabRow.Children.Add(btn);
        }

        stack.Children.Add(tabRow);
        bar.Child = stack;
        return bar;
    }

    public void ApplyPattern(int index)
    {
        _patternIndex = index;
        for (int i = 0; i < _tabButtons.Count; i++)
        {
            bool active = i == index;
            _tabButtons[i].Background = active
                ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
                : new SolidColorBrush(Color.FromArgb(35, 255, 255, 255));
            _tabButtons[i].Foreground = active
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(215, 222, 236));
            _tabButtons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        _canvasHost.Children.Clear();
        UIElement view = index switch
        {
            0 => BuildPureWhiteCard(),
            1 => BuildGrayRampCard(),
            2 => BuildBlackWhiteClippingCard(),
            3 => BuildColorCheckerCard(),
            4 => BuildWhiteBalanceCompareCard(),
            5 => BuildGamma22Card(),
            _ => BuildPureWhiteCard()
        };
        _canvasHost.Children.Add(view);
    }

    private static UIElement BuildPureWhiteCard()
    {
        var g = new Grid { Background = Brushes.White };
        var hint = new TextBlock
        {
            Text = "纯白白点对齐卡\n先拖亮度滑块让两块屏亮度一致，再用外接屏 OSD 自定义 RGB 微调冷暖\n偏黄 → 降 R / 加 B   ·   偏蓝 → 降 B / 加 R   ·   偏绿 → 降 G   ·   偏粉 → 加 G",
            Foreground = new SolidColorBrush(Color.FromArgb(120, 40, 40, 40)),
            FontSize = 14,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        g.Children.Add(hint);
        return g;
    }

    private static UIElement BuildGrayRampCard()
    {
        var g = new Grid { Background = new SolidColorBrush(Color.FromRgb(128, 128, 128)) };
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.4, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.9, GridUnitType.Star) });

        // Top: smooth 0->255 neutral gradient
        var smooth = new Rectangle
        {
            Fill = new LinearGradientBrush(Colors.Black, Colors.White, 0)
        };
        Grid.SetRow(smooth, 0);
        g.Children.Add(smooth);

        // Middle: 11 discrete neutral steps (0%, 10%, ..., 100%)
        var steps = new Grid();
        for (int i = 0; i <= 10; i++)
        {
            steps.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            byte v = (byte)Math.Round(i * 25.5);
            var cell = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(v, v, v)),
                Child = new TextBlock
                {
                    Text = $"{i * 10}%\n({v})",
                    Foreground = v > 135 ? new SolidColorBrush(Color.FromRgb(40, 40, 40)) : new SolidColorBrush(Color.FromRgb(220, 220, 220)),
                    FontSize = 12,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(cell, i);
            steps.Children.Add(cell);
        }
        Grid.SetRow(steps, 1);
        g.Children.Add(steps);

        // Bottom: reverse smooth 255->0 gradient to spot banding
        var rev = new Rectangle
        {
            Fill = new LinearGradientBrush(Colors.White, Colors.Black, 0)
        };
        Grid.SetRow(rev, 2);
        g.Children.Add(rev);

        return g;
    }

    private static UIElement BuildBlackWhiteClippingCard()
    {
        var g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top: Black level test (0, 2, 4, 6, 8, 10, 12, 16, 20, 24, 32)
        var blkRow = new Grid { Background = Brushes.Black };
        byte[] blacks = { 0, 2, 4, 6, 8, 10, 12, 16, 20, 24, 32 };
        for (int i = 0; i < blacks.Length; i++)
        {
            blkRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            byte v = blacks[i];
            var box = new Border
            {
                Margin = new Thickness(10, 36, 10, 36),
                Background = new SolidColorBrush(Color.FromRgb(v, v, v)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"{v}",
                    Foreground = new SolidColorBrush(Color.FromArgb(170, 220, 220, 220)),
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 8)
                }
            };
            Grid.SetColumn(box, i);
            blkRow.Children.Add(box);
        }
        Grid.SetRow(blkRow, 0);
        g.Children.Add(blkRow);

        // Bottom: White level test (223, 231, 235, 239, 243, 245, 247, 249, 251, 253, 255)
        var whtRow = new Grid { Background = Brushes.White };
        byte[] whites = { 223, 231, 235, 239, 243, 245, 247, 249, 251, 253, 255 };
        for (int i = 0; i < whites.Length; i++)
        {
            whtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            byte v = whites[i];
            var box = new Border
            {
                Margin = new Thickness(10, 36, 10, 36),
                Background = new SolidColorBrush(Color.FromRgb(v, v, v)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(30, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"{v}",
                    Foreground = new SolidColorBrush(Color.FromArgb(180, 40, 40, 40)),
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 8, 0, 0)
                }
            };
            Grid.SetColumn(box, i);
            whtRow.Children.Add(box);
        }
        Grid.SetRow(whtRow, 1);
        g.Children.Add(whtRow);

        return g;
    }

    private static UIElement BuildColorCheckerCard()
    {
        var bg = new Grid { Background = new SolidColorBrush(Color.FromRgb(28, 28, 30)) };
        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Rows = 4,
            Columns = 6,
            Margin = new Thickness(56, 44, 56, 110)
        };

        // Classic 24-patch sRGB reference palette (skin tones, sky, foliage, primaries, neutral ramp)
        (string Name, Color Col)[] patches =
        {
            ("暗肤色", Color.FromRgb(115, 82, 68)),   ("浅肤色", Color.FromRgb(194, 150, 130)),
            ("蓝天",   Color.FromRgb(98, 122, 157)),  ("树叶",   Color.FromRgb(87, 108, 67)),
            ("蓝花",   Color.FromRgb(133, 128, 177)), ("蓝绿",   Color.FromRgb(103, 189, 170)),

            ("橙色",   Color.FromRgb(214, 126, 44)),  ("紫蓝",   Color.FromRgb(80, 91, 166)),
            ("淡红",   Color.FromRgb(193, 90, 99)),   ("紫罗兰", Color.FromRgb(94, 60, 108)),
            ("黄绿",   Color.FromRgb(157, 188, 64)),  ("橙黄",   Color.FromRgb(224, 163, 46)),

            ("蓝",     Color.FromRgb(56, 61, 150)),   ("绿",     Color.FromRgb(70, 148, 73)),
            ("红",     Color.FromRgb(175, 54, 60)),   ("黄",     Color.FromRgb(231, 199, 31)),
            ("品红",   Color.FromRgb(187, 86, 149)),  ("青",     Color.FromRgb(8, 133, 161)),

            ("白",     Color.FromRgb(243, 243, 242)), ("灰 8",   Color.FromRgb(200, 200, 200)),
            ("灰 6.5", Color.FromRgb(160, 160, 160)), ("灰 5",   Color.FromRgb(122, 122, 121)),
            ("灰 3.5", Color.FromRgb(85, 85, 85)),    ("黑",     Color.FromRgb(52, 52, 52))
        };

        foreach (var (name, col) in patches)
        {
            double lum = 0.299 * col.R + 0.587 * col.G + 0.114 * col.B;
            grid.Children.Add(new Border
            {
                Margin = new Thickness(7),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(col),
                Child = new TextBlock
                {
                    Text = name,
                    Foreground = lum > 145 ? new SolidColorBrush(Color.FromArgb(180, 30, 30, 30)) : new SolidColorBrush(Color.FromArgb(200, 245, 245, 245)),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(10, 0, 0, 8)
                }
            });
        }

        bg.Children.Add(grid);
        return bg;
    }

    private static UIElement BuildWhiteBalanceCompareCard()
    {
        var g = new Grid();
        (string Title, Color Col)[] strips =
        {
            ("暖白 (~5800K)", Color.FromRgb(255, 241, 224)),
            ("标准 D65 (6500K)", Color.FromRgb(255, 255, 255)),
            ("偏冷 (~7000K)", Color.FromRgb(242, 247, 255)),
            ("冷白 (~7500K)", Color.FromRgb(231, 240, 255))
        };

        for (int i = 0; i < strips.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var b = new Border
            {
                Background = new SolidColorBrush(strips[i].Col),
                Child = new TextBlock
                {
                    Text = strips[i].Title,
                    Foreground = new SolidColorBrush(Color.FromArgb(145, 45, 50, 60)),
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(b, i);
            g.Children.Add(b);
        }
        return g;
    }

    private static UIElement BuildGamma22Card()
    {
        // Classic Lagom-style horizontal alternating black/white lines vs solid target gray (Gamma 2.2)
        var g = new Grid { Background = new SolidColorBrush(Color.FromRgb(128, 128, 128)) };

        var stripeBmp = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Bgr32, null);
        byte[] px = { 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255 };
        stripeBmp.WritePixels(new Int32Rect(0, 0, 2, 2), px, 8, 0);
        stripeBmp.Freeze();

        var tileBrush = new ImageBrush(stripeBmp)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 2, 2)
        };
        RenderOptions.SetBitmapScalingMode(tileBrush, BitmapScalingMode.NearestNeighbor);
        tileBrush.Freeze();

        var center = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        (double Gamma, byte Gray)[] targets =
        {
            (1.8, (byte)Math.Round(255 * Math.Pow(0.5, 1.0 / 1.8))),
            (2.0, (byte)Math.Round(255 * Math.Pow(0.5, 1.0 / 2.0))),
            (2.2, (byte)Math.Round(255 * Math.Pow(0.5, 1.0 / 2.2))),
            (2.4, (byte)Math.Round(255 * Math.Pow(0.5, 1.0 / 2.4)))
        };

        foreach (var (gamma, gray) in targets)
        {
            var col = new Border
            {
                Width = 130,
                Height = 280,
                Margin = new Thickness(12, 0, 12, 40),
                Background = tileBrush,
                BorderBrush = gamma == 2.2 ? Brushes.DeepSkyBlue : new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                BorderThickness = new Thickness(gamma == 2.2 ? 3 : 1),
                Child = new Grid
                {
                    Children =
                    {
                        new Border
                        {
                            Height = 96,
                            VerticalAlignment = VerticalAlignment.Center,
                            Background = new SolidColorBrush(Color.FromRgb(gray, gray, gray)),
                            Child = new TextBlock
                            {
                                Text = $"γ {gamma:F1}\n({gray})",
                                Foreground = Brushes.White,
                                FontSize = 13,
                                FontWeight = FontWeights.SemiBold,
                                TextAlignment = TextAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    }
                }
            };
            center.Children.Add(col);
        }

        g.Children.Add(center);
        g.Children.Add(new TextBlock
        {
            Text = "眯眼看条纹与中间纯灰块：哪个方块几乎融为一体，显示器当前 Gamma 就是多少（标准为 2.2）",
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            Padding = new Thickness(12, 6, 12, 6),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 32, 0, 0)
        });
        return g;
    }
}
