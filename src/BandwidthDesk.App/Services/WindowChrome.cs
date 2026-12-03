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
            ApplyColor(hwnd, DWMWA_CAPTION_COLOR, "Brush.Bg");
            ApplyColor(hwnd, DWMWA_BORDER_COLOR, "Brush.Border");
            ApplyColor(hwnd, DWMWA_TEXT_COLOR, "Brush.Text");
        }

        if (new WindowInteropHelper(window).Handle == IntPtr.Zero)
            window.SourceInitialized += (_, _) => Apply();
        else
            Apply();
    }

    private static void ApplyColor(IntPtr hwnd, int attribute, string key)
    {
        if (System.Windows.Application.Current?.TryFindResource(key) is not System.Windows.Media.SolidColorBrush brush) return;
        int color = ToBgrInt(brush.Color);
        DwmSetWindowAttribute(hwnd, attribute, ref color, sizeof(int));
    }

    /// <summary>DWM caption/border/text attributes take a COLORREF (0x00BBGGRR), not ARGB.</summary>
    private static int ToBgrInt(MediaColor c) => (c.B << 16) | (c.G << 8) | c.R;
}
