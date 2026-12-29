using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WallpaperApp.Services;

public static class WindowChromeHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    // Converts #RRGGBB to Win32 COLORREF (0x00BBGGRR)
    private static int ToColorRef(byte r, byte g, byte b) => (b << 16) | (g << 8) | r;

    public static void ApplyObsidianFrame(Window window, byte bgR = 0x0C, byte bgG = 0x0C, byte bgB = 0x0E)
    {
        window.SourceInitialized += (_, _) => Apply(window, bgR, bgG, bgB);
        if (window.IsLoaded) Apply(window, bgR, bgG, bgB);
    }

    private static void Apply(Window window, byte bgR, byte bgG, byte bgB)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkMode = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

            int bgColor = ToColorRef(bgR, bgG, bgB);
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref bgColor, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref bgColor, sizeof(int));

            int textColor = ToColorRef(0xE8, 0xE8, 0xEC);
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
        }
        catch
        {
            // Older Windows builds gracefully ignore unsupported DWM attributes
        }
    }
}
