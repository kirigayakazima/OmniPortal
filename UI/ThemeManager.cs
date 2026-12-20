using System.Windows;
using System.Windows.Media;

namespace OmniPortal.UI;

public sealed record ThemeOption(string Key, string DisplayName)
{
    public override string ToString() => DisplayName;
}

internal static class ThemeManager
{
    public static readonly IReadOnlyList<ThemeOption> Themes = new[]
    {
        new ThemeOption("Obsidian", "曜石深黑"),
        new ThemeOption("Daylight", "晨光浅白"),
        new ThemeOption("Nord",     "极光深蓝"),
        new ThemeOption("Cyber",    "赛博霓虹"),
        new ThemeOption("Paper",    "暖沙护眼")
    };

    private sealed record Palette(
        bool IsDarkChrome,
        string WindowBg,
        string CardBg,
        string CardBgSubtle,
        string CardBorder,
        string InputBg,
        string ControlBg,
        string ControlBgHover,
        string ControlBorder,
        string PopupBg,
        string ItemBg,
        string ItemBgHover,
        string ItemSelectedBg,
        string ItemSelectedBorder,
        string ScrollThumb,
        string ScrollThumbHover,
        string TrackBg,
        string ToggleTrackOff,
        string ToggleKnobOff,
        string TextPrimary,
        string TextSecondary,
        string TextMuted,
        string PrimaryBtnFg,
        string AccentBlue,
        string AccentGreen,
        string AccentAmber,
        string AccentRed,
        string DangerBg,
        string DangerBgHover,
        string DangerFg,
        string BadgeGameBg,
        string BadgeNormBg,
        string BtnRestoreBg,
        string RightRunBg,
        string RightRunFg,
        string RightOffBg,
        string VramHighBg,
        string VramHighFg,
        string VramLowBg,
        string VramLowFg,
        string CaptionHex,
        string BorderHex);

    private static readonly Dictionary<string, Palette> Palettes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Obsidian"] = new(
            true, "#FF11141B", "#FF191D27", "#FF151821", "#1FFFFFFF", "#FF12151E", "#FF232836", "#FF2D3446",
            "#2EFFFFFF", "#FF1E2330", "#0DFFFFFF", "#1CFFFFFF", "#294F8CFF", "#804F8CFF", "#33FFFFFF", "#66FFFFFF",
            "#1FFFFFFF", "#FF32394B", "#FFD9E0EC", "#FFF1F4F9", "#FF98A3B8", "#FF6D778B", "#FF0B1912",
            "#FF4F8CFF", "#FF28C07C", "#FFF0B44C", "#FFE55B5B", "#2EE55B5B", "#52E55B5B", "#FFFF9494",
            "#3028C07C", "#20FFFFFF", "#FF343C50", "#284F8CFF", "#FF88B4FF", "#18FFFFFF",
            "#36F0B44C", "#FFF5C469", "#284F8CFF", "#FF88B4FF", "#11141B", "#2A3142"),

        ["Daylight"] = new(
            false, "#FFF3F5F9", "#FFFFFFFF", "#FFFAFBFD", "#180F172A", "#FFF4F6FA", "#FFEBEFF6", "#FFE0E6F0",
            "#240F172A", "#FFFFFFFF", "#FFF7F9FC", "#FFEEF2F8", "#222563EB", "#882563EB", "#300F172A", "#580F172A",
            "#160F172A", "#FFCBD5E1", "#FFFFFFFF", "#FF111827", "#FF4B5563", "#FF7C8596", "#FFFFFFFF",
            "#FF2563EB", "#FF109E62", "#FFD97706", "#FFDC2626", "#1ADC2626", "#33DC2626", "#FFDC2626",
            "#20109E62", "#120F172A", "#FFE2E8F0", "#1C2563EB", "#FF1D4ED8", "#100F172A",
            "#22D97706", "#FFB45309", "#1C2563EB", "#FF1D4ED8", "#F3F5F9", "#CBD5E1"),

        ["Nord"] = new(
            true, "#FF1B212C", "#FF242C3B", "#FF1F2633", "#24D8DEE9", "#FF1C222E", "#FF2E384A", "#FF39465C",
            "#30D8DEE9", "#FF283142", "#12D8DEE9", "#22D8DEE9", "#3388C0D0", "#8888C0D0", "#38D8DEE9", "#68D8DEE9",
            "#20D8DEE9", "#FF3B475C", "#FFECEFF4", "#FFECEFF4", "#FFAAB6C9", "#FF7D8AA1", "#FF13221A",
            "#FF7CC4DD", "#FF76C893", "#FFEBCB8B", "#FFBF616A", "#30BF616A", "#55BF616A", "#FFEB9BA3",
            "#3076C893", "#1CD8DEE9", "#FF3B475C", "#2A7CC4DD", "#FF9AD8ED", "#18D8DEE9",
            "#33EBCB8B", "#FFF2DA9D", "#2A7CC4DD", "#FF9AD8ED", "#1B212C", "#3B475C"),

        ["Cyber"] = new(
            true, "#FF0E0B18", "#FF171326", "#FF120F1F", "#26C084FC", "#FF0F0C1A", "#FF231D38", "#FF30274D",
            "#38C084FC", "#FF1D1730", "#12C084FC", "#24C084FC", "#36A855F7", "#99C084FC", "#40C084FC", "#78C084FC",
            "#20FFFFFF", "#FF2E2647", "#FFE9D5FF", "#FFF5F0FF", "#FFB3A5CE", "#FF7B6C99", "#FF081A19",
            "#FFA86BFF", "#FF22E5C3", "#FFFFB84D", "#FFFF5C8A", "#30FF5C8A", "#55FF5C8A", "#FFFF94B2",
            "#3022E5C3", "#20C084FC", "#FF2F264A", "#2EA86BFF", "#FFD0B0FF", "#18FFFFFF",
            "#33FFB84D", "#FFFFCA7A", "#2EA86BFF", "#FFD0B0FF", "#0E0B18", "#3E2D6B"),

        ["Paper"] = new(
            false, "#FFF4EFE4", "#FFFFFCF5", "#FFFAF6EC", "#1E5C4B37", "#FFF3EDE0", "#FFEBE3D3", "#FFE1D6C2",
            "#2A5C4B37", "#FFFFFCF5", "#FFF8F3E8", "#FFEFE8D8", "#242A8F6B", "#882A8F6B", "#345C4B37", "#605C4B37",
            "#1A5C4B37", "#FFD0C5B2", "#FFFFFCF5", "#FF2B241D", "#FF635648", "#FF8C7E6E", "#FFFFFFFF",
            "#FF3B7A9E", "#FF2A8F6B", "#FFC97A22", "#FFC84B4B", "#1EC84B4B", "#38C84B4B", "#FFB83B3B",
            "#242A8F6B", "#145C4B37", "#FFE4DBC9", "#223B7A9E", "#FF2A6282", "#125C4B37",
            "#24C97A22", "#FFA35F14", "#223B7A9E", "#FF2A6282", "#F4EFE4", "#D1C5B0")
    };

    public static string NormalizeKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && Palettes.ContainsKey(key) ? key : "Obsidian";

    public static void Apply(string? themeKey, params Window?[] windows)
    {
        var key = NormalizeKey(themeKey);
        var p = Palettes[key];
        var res = Application.Current.Resources;

        SetBrush(res, "WindowBg", p.WindowBg);
        SetBrush(res, "CardBg", p.CardBg);
        SetBrush(res, "CardBgSubtle", p.CardBgSubtle);
        SetBrush(res, "CardBorder", p.CardBorder);
        SetBrush(res, "InputBg", p.InputBg);
        SetBrush(res, "ControlBg", p.ControlBg);
        SetBrush(res, "ControlBgHover", p.ControlBgHover);
        SetBrush(res, "ControlBorder", p.ControlBorder);
        SetBrush(res, "PopupBg", p.PopupBg);
        SetBrush(res, "ItemBg", p.ItemBg);
        SetBrush(res, "ItemBgHover", p.ItemBgHover);
        SetBrush(res, "ItemSelectedBg", p.ItemSelectedBg);
        SetBrush(res, "ItemSelectedBorder", p.ItemSelectedBorder);
        SetBrush(res, "ScrollThumb", p.ScrollThumb);
        SetBrush(res, "ScrollThumbHover", p.ScrollThumbHover);
        SetBrush(res, "TrackBg", p.TrackBg);
        SetBrush(res, "ToggleTrackOff", p.ToggleTrackOff);
        SetBrush(res, "ToggleKnobOff", p.ToggleKnobOff);
        SetBrush(res, "TextPrimary", p.TextPrimary);
        SetBrush(res, "TextSecondary", p.TextSecondary);
        SetBrush(res, "TextMuted", p.TextMuted);
        SetBrush(res, "PrimaryBtnFg", p.PrimaryBtnFg);
        SetBrush(res, "AccentBlue", p.AccentBlue);
        SetBrush(res, "AccentGreen", p.AccentGreen);
        SetBrush(res, "AccentAmber", p.AccentAmber);
        SetBrush(res, "AccentRed", p.AccentRed);
        SetBrush(res, "DangerBg", p.DangerBg);
        SetBrush(res, "DangerBgHover", p.DangerBgHover);
        SetBrush(res, "DangerFg", p.DangerFg);
        SetBrush(res, "BadgeGameBg", p.BadgeGameBg);
        SetBrush(res, "BadgeNormBg", p.BadgeNormBg);
        SetBrush(res, "BtnRestoreBg", p.BtnRestoreBg);
        SetBrush(res, "RightRunBg", p.RightRunBg);
        SetBrush(res, "RightRunFg", p.RightRunFg);
        SetBrush(res, "RightOffBg", p.RightOffBg);
        SetBrush(res, "VramHighBg", p.VramHighBg);
        SetBrush(res, "VramHighFg", p.VramHighFg);
        SetBrush(res, "VramLowBg", p.VramLowBg);
        SetBrush(res, "VramLowFg", p.VramLowFg);

        int capRef = HexToColorRef(p.CaptionHex);
        int bdrRef = HexToColorRef(p.BorderHex);
        foreach (var w in windows)
        {
            if (w != null)
                NativeWindowHelper.ApplyWin11ThemeChrome(w, p.IsDarkChrome, capRef, bdrRef);
        }
    }

    public static Brush GetBrush(string key) =>
        Application.Current.Resources[key] as Brush ?? Brushes.White;

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        res[key] = brush;
    }

    private static int HexToColorRef(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        return c.R | (c.G << 8) | (c.B << 16);
    }
}
