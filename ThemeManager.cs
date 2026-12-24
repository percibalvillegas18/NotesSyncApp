using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace NotesSyncApp;

public static class ThemeManager
{
    public static bool IsDark { get; private set; }

    private static readonly Dictionary<string, string> LightColors = new()
    {
        ["Window"]      = "#FFFFFF",
        ["WindowText"]  = "#1F1F1F",
        ["Control"]     = "#F0F0F0",
        ["ControlText"] = "#1F1F1F",
        ["Subtle"]      = "#666666",
        ["Highlight"]   = "#0078D7",
        ["Border"]      = "#C8C8C8"
    };

    private static readonly Dictionary<string, string> DarkColors = new()
    {
        ["Window"]      = "#2B2B2B",
        ["WindowText"]  = "#EDEDED",
        ["Control"]     = "#202020",
        ["ControlText"] = "#EDEDED",
        ["Subtle"]      = "#A0A0A0",
        ["Highlight"]   = "#3B6EA8",
        ["Border"]      = "#4A4A4A"
    };

    public static void Apply(string mode)
    {
        bool dark = mode == "Dark" || (mode == "System" && IsWindowsDarkMode());
        IsDark = dark;
        var c = dark ? DarkColors : LightColors;

        SetBrush(SystemColors.WindowBrushKey, c["Window"]);
        SetBrush(SystemColors.WindowTextBrushKey, c["WindowText"]);
        SetBrush(SystemColors.ControlBrushKey, c["Control"]);
        SetBrush(SystemColors.ControlTextBrushKey, c["ControlText"]);
        SetBrush(SystemColors.MenuBarBrushKey, c["Control"]);
        SetBrush(SystemColors.MenuBrushKey, c["Window"]);
        SetBrush(SystemColors.MenuTextBrushKey, c["WindowText"]);
        SetBrush(SystemColors.HighlightBrushKey, c["Highlight"]);
        SetBrush(SystemColors.HighlightTextBrushKey, "#FFFFFF");
        SetBrush(SystemColors.GrayTextBrushKey, c["Subtle"]);
        SetBrush(SystemColors.ControlDarkBrushKey, c["Border"]);
        SetBrush("SubtleFg", c["Subtle"]);
    }

    private static void SetBrush(object key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }

    private static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }
}