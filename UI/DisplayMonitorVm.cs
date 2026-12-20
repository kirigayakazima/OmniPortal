using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using OmniPortal.Core.Display;

namespace OmniPortal.UI;

public sealed class HzOptionVm : INotifyPropertyChanged
{
    public required string DeviceName { get; init; }
    public required int Hz { get; init; }
    public string Label => $"{Hz}Hz";

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            _isActive = value;
            OnPropertyChanged(nameof(IsActive));
            RefreshBrushes();
        }
    }

    public Brush PillBg => _isActive ? ThemeManager.GetBrush("AccentBlue") : ThemeManager.GetBrush("ControlBg");
    public Brush PillFg => _isActive ? Brushes.White : ThemeManager.GetBrush("TextSecondary");
    public FontWeight PillWeight => _isActive ? FontWeights.SemiBold : FontWeights.Normal;

    public void RefreshBrushes()
    {
        OnPropertyChanged(nameof(PillBg));
        OnPropertyChanged(nameof(PillFg));
        OnPropertyChanged(nameof(PillWeight));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DisplayMonitorVm : INotifyPropertyChanged
{
    private readonly Action<string, int> _onUserBrightness;
    private bool _suppress;
    private int _brightness;
    private int _currentHz;

    public string DeviceName { get; }
    public string FriendlyName { get; }
    public bool IsInternal { get; }
    public bool SupportsBrightness { get; }
    public int Width { get; }
    public int Height { get; }
    public ObservableCollection<HzOptionVm> HzOptions { get; } = new();

    public string SpecText => $"{Width}×{Height}";
    public string IconGlyph => IsInternal ? "💻" : "🖥";
    public Visibility SliderVis => SupportsBrightness ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnsupportedVis => SupportsBrightness ? Visibility.Collapsed : Visibility.Visible;
    public Visibility HzVis => HzOptions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public int Brightness
    {
        get => _brightness;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_brightness == clamped) return;
            _brightness = clamped;
            OnPropertyChanged(nameof(Brightness));
            OnPropertyChanged(nameof(BrightnessText));
            if (!_suppress)
                _onUserBrightness(DeviceName, clamped);
        }
    }

    public string BrightnessText => SupportsBrightness ? $"{_brightness}%" : "不支持 DDC";

    public DisplayMonitorVm(DisplayMonitorInfo info, Action<string, int> onUserBrightness)
    {
        _onUserBrightness = onUserBrightness;
        DeviceName = info.DeviceName;
        FriendlyName = info.FriendlyName;
        IsInternal = info.IsInternal;
        SupportsBrightness = info.SupportsBrightness;
        Width = info.Width;
        Height = info.Height;
        _brightness = info.Brightness;
        _currentHz = info.CurrentHz;

        foreach (int hz in info.SupportedHz)
        {
            HzOptions.Add(new HzOptionVm
            {
                DeviceName = info.DeviceName,
                Hz = hz,
                IsActive = hz == _currentHz
            });
        }
    }

    public void SyncBrightnessFromEngine(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (_brightness == clamped) return;
        _suppress = true;
        try
        {
            _brightness = clamped;
            OnPropertyChanged(nameof(Brightness));
            OnPropertyChanged(nameof(BrightnessText));
        }
        finally
        {
            _suppress = false;
        }
    }

    public void SyncCurrentHz(int activeHz)
    {
        _currentHz = activeHz;
        foreach (var opt in HzOptions)
            opt.IsActive = opt.Hz == activeHz;
    }

    public void RefreshTheme()
    {
        foreach (var opt in HzOptions)
            opt.RefreshBrushes();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
