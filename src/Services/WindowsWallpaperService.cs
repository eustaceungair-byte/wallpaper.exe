using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using WallpaperApp.Models;

namespace WallpaperApp.Services;

public sealed class WindowsWallpaperService
{
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    private readonly string _cacheDirectory;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    public WindowsWallpaperService(string cacheDirectory)
    {
        _cacheDirectory = cacheDirectory;
        Directory.CreateDirectory(_cacheDirectory);
    }

    public bool ApplyWallpaper(string imagePath, WallpaperFitStyle fitStyle, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            error = "Wallpaper image file not found.";
            return false;
        }

        try
        {
            SetDesktopStyleRegistry(fitStyle);

            string effectivePath = EnsureWindowsCompatibleFormat(imagePath);
            bool ok = SystemParametersInfo(
                SPI_SETDESKWALLPAPER,
                0,
                effectivePath,
                SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);

            if (!ok)
            {
                // Fallback: convert any format cleanly to PNG and retry
                string fallbackPng = Path.Combine(_cacheDirectory, "active_wallpaper_fallback.png");
                ConvertToPng(imagePath, fallbackPng);
                ok = SystemParametersInfo(
                    SPI_SETDESKWALLPAPER,
                    0,
                    fallbackPng,
                    SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                if (!ok)
                {
                    int errCode = Marshal.GetLastWin32Error();
                    error = $"Windows API failed to apply wallpaper (code: {errCode})";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private string EnsureWindowsCompatibleFormat(string imagePath)
    {
        string ext = Path.GetExtension(imagePath).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp")
        {
            return imagePath;
        }

        // Convert .webp / others to PNG so Windows SystemParametersInfo always renders properly
        string cachedPng = Path.Combine(_cacheDirectory, "active_wallpaper.png");
        ConvertToPng(imagePath, cachedPng);
        return cachedPng;
    }

    private static void ConvertToPng(string sourcePath, string destPngPath)
    {
        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));

        string tmp = destPngPath + ".tmp";
        using (var outStream = File.Create(tmp))
        {
            encoder.Save(outStream);
        }
        File.Move(tmp, destPngPath, overwrite: true);
    }

    private static void SetDesktopStyleRegistry(WallpaperFitStyle fitStyle)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true);
        if (key == null) return;

        var (style, tile) = fitStyle switch
        {
            WallpaperFitStyle.Fill => ("10", "0"),
            WallpaperFitStyle.Fit => ("6", "0"),
            WallpaperFitStyle.Stretch => ("2", "0"),
            WallpaperFitStyle.Tile => ("0", "1"),
            WallpaperFitStyle.Center => ("0", "0"),
            WallpaperFitStyle.Span => ("22", "0"),
            _ => ("10", "0")
        };

        key.SetValue("WallpaperStyle", style, RegistryValueKind.String);
        key.SetValue("TileWallpaper", tile, RegistryValueKind.String);
    }

    public static (int Width, int Height, string DetectedExt) InspectImageBytes(byte[] bytes)
    {
        string ext = DetectImageExtension(bytes);
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                return (frame.PixelWidth, frame.PixelHeight, ext);
            }
        }
        catch
        {
            // Fallback to GDI+ System.Drawing
            try
            {
                using var ms2 = new MemoryStream(bytes, writable: false);
                using var img = System.Drawing.Image.FromStream(ms2, useEmbeddedColorManagement: false, validateImageData: false);
                return (img.Width, img.Height, ext);
            }
            catch
            {
                // Unknown or corrupted image
            }
        }
        return (0, 0, ext);
    }

    public static (int Width, int Height) InspectImageFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                return (frame.PixelWidth, frame.PixelHeight);
            }
        }
        catch
        {
            try
            {
                using var fs2 = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var img = System.Drawing.Image.FromStream(fs2, useEmbeddedColorManagement: false, validateImageData: false);
                return (img.Width, img.Height);
            }
            catch
            {
                // Ignore
            }
        }
        return (0, 0);
    }

    public static byte[] ConvertBytesToPng(byte[] sourceBytes)
    {
        using var inMs = new MemoryStream(sourceBytes, writable: false);
        var decoder = BitmapDecoder.Create(inMs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
        using var outMs = new MemoryStream();
        encoder.Save(outMs);
        return outMs.ToArray();
    }

    public static string DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ".png";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return ".webp";
        if (bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M')
            return ".bmp";
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
            return ".gif";
        return string.Empty;
    }

    public static BitmapImage? LoadBitmap(string path, int decodePixelWidth = 360)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodePixelWidth > 0)
            {
                bmp.DecodePixelWidth = decodePixelWidth;
            }
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
