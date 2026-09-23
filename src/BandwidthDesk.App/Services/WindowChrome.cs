using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MediaColor = System.Windows.Media.Color;

namespace BandwidthDesk.App.Services;

/// <summary>
/// Title-bar / window chrome is drawn by DWM, not by WPF. When the app runs elevated, Windows
/// prepends "Administrator: " to the title and the chrome is the most visible part of the window;
/// without this, the title bar stays light on a Dark/OLED body. <see cref="ApplyTheme"/> calls
/// the documented DWM attributes to swap the immersive title-bar mode and (on Win11) tint the
/// caption and border to match.
/// </summary>
public static class WindowChrome
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;     // Win10 20H1+ / Win11
    private const int DWMWA_CAPTION_COLOR = 35;               // Win11
    private const int DWMWA_BORDER_COLOR = 34;                // Win11
    private const int DWMWA_TEXT_COLOR = 36;                  // Win11

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyTheme(Window window, AppTheme theme)
    {
        if (window is null) return;

        void Apply()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            bool dark = theme != AppTheme.Light;
            int useDark = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

            // Match the caption + border + text to the palette where possible. Failures are
            // ignored (older Windows builds simply won't honor these attribute IDs).
            int caption = ToBgrInt(LookupPaletteColor("Brush.Bg", LookupColor(theme, captionForBg: true)));
            int border = ToBgrInt(LookupPaletteColor("Brush.Border", LookupColor(theme, captionForBg: false)));
            int text = ToBgrInt(LookupPaletteColor("Brush.Text", LookupTextColor(theme)));
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
        }

        if (new WindowInteropHelper(window).Handle == IntPtr.Zero)
            window.SourceInitialized += (_, _) => Apply();
        else
            Apply();
    }

    private static MediaColor LookupColor(AppTheme theme, bool captionForBg) => theme switch
    {
        AppTheme.Light => captionForBg ? MediaColor.FromRgb(0xF1, 0xF2, 0xEC) : MediaColor.FromRgb(0xD0, 0xD7, 0xC9),
        AppTheme.Oled  => captionForBg ? MediaColor.FromRgb(0x00, 0x00, 0x00) : MediaColor.FromRgb(0x2D, 0x35, 0x29),
        _              => captionForBg ? MediaColor.FromRgb(0x17, 0x18, 0x17) : MediaColor.FromRgb(0x3D, 0x42, 0x39),
    };

    private static MediaColor LookupTextColor(AppTheme theme) => theme switch
    {
        AppTheme.Light => MediaColor.FromRgb(0x22, 0x27, 0x20),
        _              => MediaColor.FromRgb(0xF4, 0xF1, 0xE8),
    };

    private static MediaColor LookupPaletteColor(string key, MediaColor fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush brush
            ? brush.Color
            : fallback;

    /// <summary>DWM caption/border/text attributes take a COLORREF (0x00BBGGRR), not ARGB.</summary>
    private static int ToBgrInt(MediaColor c) => (c.B << 16) | (c.G << 8) | c.R;
}
