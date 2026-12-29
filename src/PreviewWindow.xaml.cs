using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using WallpaperApp.Models;
using WallpaperApp.Services;

namespace WallpaperApp;

public partial class PreviewWindow : Window
{
    private readonly List<WallpaperItem> _items;
    private readonly PlaylistEngine _engine;
    private int _index;

    public PreviewWindow(List<WallpaperItem> items, int startIndex, PlaylistEngine engine)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyObsidianFrame(this, 0x0C, 0x0C, 0x0E);
        _items = items;
        _index = Math.Clamp(startIndex, 0, Math.Max(0, items.Count - 1));
        _engine = engine;
        LoadCurrent();
    }

    private WallpaperItem? CurrentItem =>
        (_index >= 0 && _index < _items.Count) ? _items[_index] : null;

    private void LoadCurrent()
    {
        var item = CurrentItem;
        if (item == null) { Close(); return; }

        TxtTitle.Text = item.FileName;
        TxtMeta.Text = $"{item.ResolutionText} ({item.OrientationText})  ·  {item.FileSizeDetailedText}  ·  {item.FormatText}";
        TxtSourceUrl.Text = string.IsNullOrWhiteSpace(item.PageUrl) ? item.SourceUrl : item.PageUrl;
        ImgPreview.Source = null;
        ImgPreview.Source = WindowsWallpaperService.LoadBitmap(item.FullPath, decodePixelWidth: 1920);
    }

    protected override void OnClosed(EventArgs e)
    {
        // Immediately release full-res 1920px preview texture so RAM drops right back down
        ImgPreview.Source = null;
        base.OnClosed(e);
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count <= 1) return;
        _index = (_index - 1 + _items.Count) % _items.Count;
        LoadCurrent();
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count <= 1) return;
        _index = (_index + 1) % _items.Count;
        LoadCurrent();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Left) BtnPrev_Click(sender, e);
        else if (e.Key == Key.Right) BtnNext_Click(sender, e);
        else if (e.Key == Key.Escape) Close();
    }

    private void BtnSetFixed_Click(object sender, RoutedEventArgs e)
    {
        var item = CurrentItem;
        if (item == null) return;
        _engine.PlaySingleFixed(item);
        LoadCurrent();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var item = CurrentItem;
        if (item == null) return;
        _engine.DeleteWallpaper(item);
        _items.RemoveAt(_index);
        if (_items.Count == 0) { Close(); return; }
        if (_index >= _items.Count) _index = _items.Count - 1;
        LoadCurrent();
    }

    private void BtnOpenUrl_Click(object sender, RoutedEventArgs e)
    {
        var item = CurrentItem;
        string? url = !string.IsNullOrWhiteSpace(item?.PageUrl) ? item.PageUrl : item?.SourceUrl;
        if (string.IsNullOrWhiteSpace(url) || url == "Local") return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
