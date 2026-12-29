using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WallpaperApp.Models;
using WallpaperApp.Services;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using DragEventArgs = System.Windows.DragEventArgs;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.IO.Path;

namespace WallpaperApp;

public partial class MainWindow : Window
{
    private readonly PlaylistEngine _engine;
    private readonly UrlScraperService _scraper;
    private readonly StorageService _storage;
    private readonly Action _requestExit;

    // Bounded LRU in-memory cache + persistent disk thumbnail cache (cache\thumbs\*.jpg)
    // Cuts folder load from ~160 MB of 4K/8K decodes down to <1 MB of tiny thumbs & keeps RAM minimal!
    private const int MaxThumbCacheEntries = 28;
    private readonly Dictionary<string, BitmapImage?> _thumbCache = new();
    private readonly LinkedList<string> _thumbLru = new();
    private readonly SemaphoreSlim _thumbDecodeGate = new(2, 2);
    private readonly string _diskThumbDir = Path.Combine(AppContext.BaseDirectory, "cache", "thumbs");
    private int _renderGeneration;
    private int _pendingDecodes;
    private readonly DispatcherTimer _scrapeDismissTimer;
    private readonly DispatcherTimer _singleClickTimer;
    private Action? _pendingSingleClickAction;
    private CancellationTokenSource? _scrapeCts;
    private bool _isInitializing = true;
    private bool _isScraping;
    private string? _renamingFolderId;

    private WallpaperFolder? _openFolder;
    private WallpaperFolder? _selectedFolder;
    private WallpaperItem? _selectedItem;

    // Multi-select state
    private bool _isMultiSelectMode;
    private readonly HashSet<string> _selectedFolderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedItemIds = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow(
        PlaylistEngine engine,
        UrlScraperService scraper,
        StorageService storage,
        Action requestExit)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyObsidianFrame(this, 0x0C, 0x0C, 0x0E);

        _engine = engine;
        _scraper = scraper;
        _storage = storage;
        _requestExit = requestExit;

        _engine.StateChanged += () => Dispatcher.BeginInvoke(RefreshAllUi);
        _engine.Notification += msg => Dispatcher.BeginInvoke(() =>
            System.Windows.MessageBox.Show(this, msg, "Wallpaper 1.0", MessageBoxButton.OK, MessageBoxImage.Information));

        _scrapeDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _scrapeDismissTimer.Tick += (_, _) =>
        {
            _scrapeDismissTimer.Stop();
            if (!_isScraping)
            {
                ScrapeStatusPanel.Visibility = Visibility.Collapsed;
            }
        };

        // Use full Windows DoubleClickTime (never divided by 2) so normal human double-clicks never trigger single-click first
        int clickDelayMs = Math.Clamp(System.Windows.Forms.SystemInformation.DoubleClickTime, 380, 500);
        _singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(clickDelayMs) };
        _singleClickTimer.Tick += (_, _) =>
        {
            _singleClickTimer.Stop();
            var action = _pendingSingleClickAction;
            _pendingSingleClickAction = null;
            action?.Invoke();
        };

        PopulateFontFamilies();
        LoadSettingsIntoControls();
        _isInitializing = false;
        IsVisibleChanged += MainWindow_IsVisibleChanged;
        RefreshAllUi();
    }

    private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            // Hidden to system tray: drop card visuals & thumbnail cache so background RAM plunges dramatically
            Interlocked.Increment(ref _renderGeneration);
            ContentPanel.Children.Clear();
            ImgInspector.Source = null;
            _thumbCache.Clear();
            _thumbLru.Clear();
            TrimProcessMemory(aggressive: true);
        }
        else if (IsLoaded && ViewLibrary.Visibility == Visibility.Visible)
        {
            RenderLibraryContent();
            RefreshInspector();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    private static void TrimProcessMemory(bool aggressive = false)
    {
        try
        {
            if (aggressive)
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: false, compacting: true);
            else
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSizeEx(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch { }
    }

    private void PopulateFontFamilies()
    {
        var preferred = new[] { "Segoe UI Variable Text", "Segoe UI", "Roboto", "Inter", "Arial", "Calibri", "Consolas" };
        var installed = Fonts.SystemFontFamilies.Select(f => f.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var list = new List<string>();
        foreach (string p in preferred)
            if (installed.Contains(p)) list.Add(p);
        foreach (string n in installed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            if (!list.Contains(n, StringComparer.OrdinalIgnoreCase)) list.Add(n);

        CmbFontFamily.ItemsSource = list;
    }

    private void LoadSettingsIntoControls()
    {
        var s = _engine.Data.Settings;
        CmbFitStyle.SelectedIndex = (int)s.FitStyle;
        CmbMinResolution.SelectedIndex = (s.MinScrapeWidth, s.MinScrapeHeight) switch
        {
            (300, 200) => 0,
            (1280, 720) => 2,
            (1920, 1080) => 3,
            _ => 1
        };
        ChkLandscapeOnly.IsChecked = s.ScrapeLandscapeOnly;
        ChkDynamicEdge.IsChecked = s.EnableDynamicBrowserScrape;
        ChkMinToTray.IsChecked = s.MinimizeToTrayOnClose;
        ChkAutoStart.IsChecked = StartupService.IsAutoStartEnabled();
        TxtStoragePath.Text = $"Wallpaper folder: {_storage.WarehouseDirectory}";

        SldFontSize.Value = Math.Clamp(s.BaseFontSize, 11, 18);
        TxtFontSizeValue.Text = $"{SldFontSize.Value:0.#} px";

        var fonts = CmbFontFamily.ItemsSource as IEnumerable<string>;
        CmbFontFamily.SelectedItem = fonts?.FirstOrDefault(f => string.Equals(f, s.FontFamilyName, StringComparison.OrdinalIgnoreCase))
                                     ?? fonts?.FirstOrDefault()
                                     ?? "Segoe UI";
    }

    private void RefreshAllUi()
    {
        RefreshTopBar();
        if (ViewLibrary.Visibility == Visibility.Visible)
        {
            RenderLibraryContent();
            RefreshInspector();
        }
    }

    private void RefreshTopBar()
    {
        var cur = _engine.GetCurrentWallpaper();
        bool isShuffle = _engine.Data.Settings.Mode == PlayMode.FolderShuffle;

        if (cur != null && cur.FileExists)
        {
            TxtTopTitle.Text = cur.FileName;
            TxtTopSub.Text = $"{cur.ResolutionText}  ·  {cur.FileSizeDetailedText}";
            AssignThumbnailAsync(ImgTopCurrent, cur, 320, Volatile.Read(ref _renderGeneration));
        }
        else
        {
            TxtTopTitle.Text = "No wallpaper active";
            TxtTopSub.Text = "Select a folder to shuffle or a single wallpaper to fix";
            ImgTopCurrent.Source = null;
        }

        TxtStatusLabel.Text = _engine.StatusLabel;
        TopShuffleControls.Visibility = isShuffle && _engine.GetActiveFolder() != null ? Visibility.Visible : Visibility.Collapsed;
        IconPauseResume.Data = (Geometry)FindResource(_engine.IsPaused ? "IconPlay" : "IconPause");
    }

    private BitmapImage? GetOrLoadThumbnail(WallpaperItem item, int decodeWidth = 360)
    {
        string key = $"{item.Id}_{decodeWidth}";
        if (_thumbCache.TryGetValue(key, out var cached))
        {
            TouchThumbLru(key);
            return cached;
        }
        var bmp = WindowsWallpaperService.LoadBitmap(item.FullPath, decodeWidth);
        PutThumbCache(key, bmp);
        return bmp;
    }

    private BitmapImage? LoadOrBuildDiskThumb(string itemId, string fullPath, int decodeWidth)
    {
        try
        {
            Directory.CreateDirectory(_diskThumbDir);
            string cacheFile = Path.Combine(_diskThumbDir, $"{itemId}.jpg");
            if (File.Exists(cacheFile))
            {
                var fast = WindowsWallpaperService.LoadBitmap(cacheFile, decodePixelWidth: 0);
                if (fast != null) return fast;
            }

            var bmp = WindowsWallpaperService.LoadBitmap(fullPath, decodeWidth > 0 ? decodeWidth : 320);
            if (bmp == null) return null;

            // Save tiny ~15 KB JPEG thumbnail so next app launch / folder open is near-instant
            try
            {
                var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = new FileStream(cacheFile, FileMode.Create, FileAccess.Write, FileShare.None);
                encoder.Save(fs);
            }
            catch { }

            return bmp;
        }
        catch
        {
            return WindowsWallpaperService.LoadBitmap(fullPath, decodeWidth);
        }
    }

    private void AssignThumbnailAsync(Image target, WallpaperItem item, int decodeWidth, int generation)
    {
        // Single unified cache key per wallpaper (item.Id) so cards, top bar, and Archive Details share one BitmapImage
        string key = item.Id;
        if (_thumbCache.TryGetValue(key, out var cached))
        {
            TouchThumbLru(key);
            target.Source = cached;
            return;
        }

        string itemId = item.Id;
        string fullPath = item.FullPath;
        Interlocked.Increment(ref _pendingDecodes);
        _ = Task.Run(async () =>
        {
            await _thumbDecodeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (generation != Volatile.Read(ref _renderGeneration)) return;
                var bmp = LoadOrBuildDiskThumb(itemId, fullPath, 280);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (generation != _renderGeneration) return;
                    PutThumbCache(key, bmp);
                    target.Source = bmp;
                }, DispatcherPriority.Background);
            }
            finally
            {
                _thumbDecodeGate.Release();
                if (Interlocked.Decrement(ref _pendingDecodes) == 0)
                {
                    // Release temporary 4K/8K decode buffers back to Windows once the batch finishes
                    TrimProcessMemory(aggressive: false);
                }
            }
        });
    }

    private void TouchThumbLru(string key)
    {
        _thumbLru.Remove(key);
        _thumbLru.AddLast(key);
    }

    private void PutThumbCache(string key, BitmapImage? bmp)
    {
        if (_thumbCache.ContainsKey(key))
        {
            _thumbCache[key] = bmp;
            TouchThumbLru(key);
            return;
        }
        _thumbCache[key] = bmp;
        _thumbLru.AddLast(key);
        while (_thumbLru.Count > MaxThumbCacheEntries && _thumbLru.First != null)
        {
            string oldest = _thumbLru.First.Value;
            _thumbLru.RemoveFirst();
            _thumbCache.Remove(oldest);
        }
    }

    private void TrimThumbnailCacheToRoot()
    {
        _thumbCache.Clear();
        _thumbLru.Clear();
        TrimProcessMemory(aggressive: true);
    }

    private void EvictThumbnailCache(string id)
    {
        if (_thumbCache.Remove(id)) _thumbLru.Remove(id);
        foreach (string key in _thumbCache.Keys.Where(k => k.StartsWith(id + "_")).ToList())
        {
            _thumbCache.Remove(key);
            _thumbLru.Remove(key);
        }
        try
        {
            string cacheFile = Path.Combine(_diskThumbDir, $"{id}.jpg");
            if (File.Exists(cacheFile)) File.Delete(cacheFile);
        }
        catch { }
    }

    // ==================== NAVIGATION ====================

    private void NavTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ViewLibrary.Visibility = NavLibrary.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (ViewLibrary.Visibility == Visibility.Visible)
        {
            RenderLibraryContent();
            RefreshInspector();
        }
    }

    private void BtnNextWallpaper_Click(object sender, RoutedEventArgs e) => _engine.NextWallpaper();
    private void BtnPauseResume_Click(object sender, RoutedEventArgs e) => _engine.TogglePause();

    private void CurrentThumb_Click(object sender, MouseButtonEventArgs e)
    {
        var cur = _engine.GetCurrentWallpaper();
        if (cur == null) return;
        var preview = new PreviewWindow([cur], 0, _engine) { Owner = this };
        preview.ShowDialog();
        RefreshAllUi();
    }

    // ==================== URL AUTO-DOWNLOAD ====================

    private void TxtUrlInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtUrlPlaceholder.Visibility = string.IsNullOrEmpty(TxtUrlInput.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TxtUrlInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnDownloadUrl_Click(sender, e);
    }

    private async void BtnDownloadUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_isScraping) return;
        var urls = UrlScraperService.ParseUrlsFromText(TxtUrlInput.Text);
        if (urls.Count == 0)
        {
            System.Windows.MessageBox.Show(this, "Please paste a valid website URL first.", "Invalid URL", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // If inside an open folder, download into it; otherwise auto-create a folder named after the website domain
        WallpaperFolder targetFolder;
        bool createdNewFolder = false;
        if (_openFolder != null)
        {
            targetFolder = _openFolder;
        }
        else
        {
            string folderName = StorageService.SuggestFolderNameFromUrl(urls[0]);
            if (string.IsNullOrEmpty(folderName)) folderName = $"collection_{DateTime.Now:yyyyMMdd_HHmm}";
            targetFolder = _engine.CreateFolder(folderName, urls[0]);
            createdNewFolder = true;
        }

        _scrapeDismissTimer.Stop();
        _isScraping = true;
        BtnDownloadUrl.IsEnabled = false;
        BtnCancelScrape.Visibility = Visibility.Visible;
        ApplyScrapeBannerState("scanning", null, $"Analyzing {urls[0]}...", "0 / 0  (0%)  ·  0.0 / 0.0 MB");
        ScrapeStatusPanel.Visibility = Visibility.Visible;
        ScrapeProgressBar.IsIndeterminate = true;
        ScrapeProgressBar.Value = 0;
        _scrapeCts = new CancellationTokenSource();

        var existingHashes = _engine.Data.Wallpapers.Select(w => w.ContentHash).Where(h => !string.IsNullOrEmpty(h)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        try
        {
            var report = await _scraper.ImportUrlsIntoFolderAsync(
                urls,
                targetFolder,
                _engine.Data.Settings,
                existingHashes,
                progress => Dispatcher.BeginInvoke(() =>
                {
                    TxtScrapeStatus.Text = progress.StatusText;
                    if (progress.TotalCandidates > 0)
                    {
                        ScrapeProgressBar.IsIndeterminate = false;
                        ScrapeProgressBar.Value = progress.Percent;
                        double dlMb = progress.DownloadedBytes / (1024.0 * 1024.0);
                        double totMb = Math.Max(progress.KnownTotalBytes, progress.DownloadedBytes) / (1024.0 * 1024.0);
                        TxtScrapeStats.Text = $"{progress.CompletedCandidates} / {progress.TotalCandidates}  ({progress.Percent:F0}%)  ·  {dlMb:F1} / {totMb:F1} MB  ·  Saved {progress.SavedCount}";
                    }
                    else if (!string.IsNullOrEmpty(progress.StatusText) && progress.StatusText.StartsWith("Unable to access", StringComparison.OrdinalIgnoreCase))
                    {
                        ScrapeProgressBar.IsIndeterminate = false;
                        ScrapeProgressBar.Value = 0;
                    }
                    else
                    {
                        ScrapeProgressBar.IsIndeterminate = true;
                    }
                }),
                item => Dispatcher.BeginInvoke(() => _engine.AddDownloadedItems([item])),
                _scrapeCts.Token);

            double finalMb = report.TotalDownloadedBytes / (1024.0 * 1024.0);
            ScrapeProgressBar.IsIndeterminate = false;

            if (report.DownloadedCount == 0 && (report.FailedCount > 0 || !string.IsNullOrEmpty(report.LastErrorMessage)))
            {
                ScrapeProgressBar.Value = 0;
                string errText = report.LastErrorMessage ?? "Unable to access this website.";
                ApplyScrapeBannerState("error", "ACCESS DENIED", errText, "UNAVAILABLE");

                // Clean up empty folder that was auto-created for a blocked/unreachable URL
                if (createdNewFolder && _engine.GetFolderItems(targetFolder.Id).Count == 0)
                {
                    _engine.DeleteFolder(targetFolder);
                }
                RenderLibraryContent();
                return;
            }

            if (report.DownloadedCount == 0 && report.CandidatesFound == 0)
            {
                ScrapeProgressBar.Value = 0;
                const string emptyMsg = "No wallpapers found on this page.";
                ApplyScrapeBannerState("empty", "ARCHIVE EMPTY", emptyMsg, "0 / 0");

                if (createdNewFolder && _engine.GetFolderItems(targetFolder.Id).Count == 0)
                {
                    _engine.DeleteFolder(targetFolder);
                }
                RenderLibraryContent();
                return;
            }

            ScrapeProgressBar.Value = 100;
            ApplyScrapeBannerState(
                "success",
                "COMPLETE",
                $"Saved {report.DownloadedCount} to \"{targetFolder.Name}\" (filtered {report.SkippedFiltered}, dup {report.SkippedDuplicate})",
                $"{report.CandidatesFound} / {report.CandidatesFound}  (100%)  ·  {finalMb:F1} MB");
            TxtUrlInput.Clear();

            // Open the folder so the user can review downloaded wallpapers right away
            _openFolder = targetFolder;
            RenderLibraryContent();
        }
        catch (OperationCanceledException)
        {
            ScrapeProgressBar.IsIndeterminate = false;
            ScrapeProgressBar.Value = 0;
            ApplyScrapeBannerState("empty", "CANCELLED", "Download cancelled by user.", "STOPPED");
            if (createdNewFolder && _engine.GetFolderItems(targetFolder.Id).Count == 0)
            {
                _engine.DeleteFolder(targetFolder);
                RenderLibraryContent();
            }
        }
        catch (Exception ex)
        {
            ScrapeProgressBar.IsIndeterminate = false;
            ScrapeProgressBar.Value = 0;
            string errText = $"Unable to access: {ex.Message}";
            ApplyScrapeBannerState("error", "UNAVAILABLE", errText, "FAILED");
            if (createdNewFolder && _engine.GetFolderItems(targetFolder.Id).Count == 0)
            {
                _engine.DeleteFolder(targetFolder);
                RenderLibraryContent();
            }
        }
        finally
        {
            _isScraping = false;
            BtnDownloadUrl.IsEnabled = true;
            BtnCancelScrape.Visibility = Visibility.Collapsed;
            _scrapeCts?.Dispose();
            _scrapeCts = null;
            _scrapeDismissTimer.Stop();
            _scrapeDismissTimer.Start();
        }
    }

    private void BtnCancelScrape_Click(object sender, RoutedEventArgs e) => _scrapeCts?.Cancel();

    private void ApplyScrapeBannerState(string state, string? title, string message, string stats)
    {
        TxtScrapeStatus.Text = message;
        TxtScrapeStats.Text = stats;
        TxtScrapeStatus.ToolTip = message;

        if (!string.IsNullOrEmpty(title))
        {
            TxtScrapeTitle.Text = title;
            TxtScrapeTitle.Visibility = Visibility.Visible;
        }
        else
        {
            TxtScrapeTitle.Visibility = Visibility.Collapsed;
        }

        switch (state)
        {
            case "error":
                // Restrained Minimalist Dark obsidian + tarnished silver + muted bordeaux (no loud red block)
                ScrapeStatusPanel.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x12, 0x14));
                ScrapeStatusPanel.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x26, 0x29));
                ScrapeAccentBar.Fill = new SolidColorBrush(Color.FromRgb(0x7E, 0x35, 0x3D));
                ScrapeStateCrest.Fill = new SolidColorBrush(Color.FromRgb(0x9E, 0x5A, 0x60));
                TxtScrapeTitle.Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xA8, 0xAA));
                TxtScrapeStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xBE, 0xBB, 0xAE));
                ScrapeStatsPill.Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x16, 0x18));
                ScrapeStatsPill.BorderBrush = new SolidColorBrush(Color.FromRgb(0x42, 0x2C, 0x30));
                TxtScrapeStats.Foreground = new SolidColorBrush(Color.FromRgb(0xC2, 0x9C, 0x9F));
                ScrapeProgressBar.Visibility = Visibility.Collapsed;
                break;

            case "empty":
                // Tarnished silver / pewter archive dossier
                ScrapeStatusPanel.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x13, 0x17));
                ScrapeStatusPanel.BorderBrush = new SolidColorBrush(Color.FromRgb(0x36, 0x34, 0x3C));
                ScrapeAccentBar.Fill = new SolidColorBrush(Color.FromRgb(0x72, 0x70, 0x78));
                ScrapeStateCrest.Fill = new SolidColorBrush(Color.FromRgb(0x9E, 0x9B, 0x95));
                TxtScrapeTitle.Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC5, 0xBD));
                TxtScrapeStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xA6, 0xA3, 0x9C));
                ScrapeStatsPill.Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1D, 0x22));
                ScrapeStatsPill.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0x3B, 0x42));
                TxtScrapeStats.Foreground = new SolidColorBrush(Color.FromRgb(0xBE, 0xBB, 0xAE));
                ScrapeProgressBar.Visibility = Visibility.Collapsed;
                break;

            case "success":
                // Antique brass / gaslamp obsidian confirmation
                ScrapeStatusPanel.Background = new LinearGradientBrush(
                    Color.FromRgb(0x1B, 0x17, 0x11),
                    Color.FromRgb(0x12, 0x10, 0x0D),
                    0);
                ScrapeStatusPanel.BorderBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x5A, 0x32));
                ScrapeAccentBar.Fill = (System.Windows.Media.Brush)FindResource("GoldBrush");
                ScrapeStateCrest.Fill = (System.Windows.Media.Brush)FindResource("GoldBrush");
                TxtScrapeTitle.Foreground = (System.Windows.Media.Brush)FindResource("GoldBrush");
                TxtScrapeStatus.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
                ScrapeStatsPill.Background = new SolidColorBrush(Color.FromRgb(0x26, 0x20, 0x14));
                ScrapeStatsPill.BorderBrush = new SolidColorBrush(Color.FromRgb(0x7D, 0x68, 0x3A));
                TxtScrapeStats.Foreground = (System.Windows.Media.Brush)FindResource("GoldBrush");
                ScrapeProgressBar.Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x1B, 0x18));
                ScrapeProgressBar.Foreground = (System.Windows.Media.Brush)FindResource("GoldBrush");
                ScrapeProgressBar.Visibility = Visibility.Visible;
                break;

            default: // "scanning"
                ScrapeStatusPanel.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x12, 0x15));
                ScrapeStatusPanel.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2D, 0x2B, 0x31));
                ScrapeAccentBar.Fill = (System.Windows.Media.Brush)FindResource("GoldBrush");
                ScrapeStateCrest.Fill = (System.Windows.Media.Brush)FindResource("GoldBrush");
                TxtScrapeStatus.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
                ScrapeStatsPill.Background = Brushes.Transparent;
                ScrapeStatsPill.BorderBrush = Brushes.Transparent;
                TxtScrapeStats.SetResourceReference(ForegroundProperty, "GoldBrush");
                ScrapeProgressBar.Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x1B, 0x18));
                ScrapeProgressBar.Foreground = (System.Windows.Media.Brush)FindResource("GoldBrush");
                ScrapeProgressBar.Visibility = Visibility.Visible;
                break;
        }
    }

    // ==================== LIBRARY: FOLDERS & FILES ====================

    private DateTime _inspectorOpenedAtUtc = DateTime.MinValue;
    private bool _inspectorPreviewPointerDown;

    private void SyncGridColumns()
    {
        bool inspectorOpen = DetailsInspectorPanel.Visibility == Visibility.Visible;
        int cols = inspectorOpen ? 3 : 4;
        ContentPanel.Columns = cols;
        UpdateGridMaxWidth();
    }

    private void LibraryScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateGridMaxWidth();
    }

    private void UpdateGridMaxWidth()
    {
        int cols = Math.Max(1, ContentPanel.Columns);
        double vh = LibraryScrollViewer.ViewportHeight > 40
            ? LibraryScrollViewer.ViewportHeight
            : LibraryScrollViewer.ActualHeight;
        double vw = LibraryScrollViewer.ViewportWidth > 40
            ? LibraryScrollViewer.ViewportWidth
            : LibraryScrollViewer.ActualWidth;

        if (vh <= 40 || vw <= 40)
        {
            ContentPanel.MaxWidth = double.PositiveInfinity;
            return;
        }

        // Compute the exact 3-column / 4-column max width so 3 FULL rows FILL the viewport height
        // (leaving zero room for a 4th row to peek in) and never clip left/right edges when narrower.
        double maxRowHeight = Math.Max(100, vh / 3.0);
        double maxImgHeight = Math.Max(60, maxRowHeight - 36.0);
        double maxImgWidth = maxImgHeight * (3840.0 / 2160.0);
        double maxColWidth = maxImgWidth + 14.0; // card margin (8) + padding (4) + border (2)
        double maxGridWidth = maxColWidth * cols;

        ContentPanel.Width = double.NaN; // Auto: never exceed ScrollViewer viewport (prevents left/right clipping)
        ContentPanel.MaxWidth = maxGridWidth;
    }

    private void BtnBackToRoot_Click(object sender, RoutedEventArgs e)
    {
        _openFolder = null;
        _selectedFolder = null;
        _selectedItem = null;
        _renamingFolderId = null;
        ClearMultiSelectState();
        DetailsInspectorPanel.Visibility = Visibility.Collapsed;
        TrimThumbnailCacheToRoot();
        SyncGridColumns();
        RenderLibraryContent();
    }

    private void ClearMultiSelectState()
    {
        _isMultiSelectMode = false;
        _selectedFolderIds.Clear();
        _selectedItemIds.Clear();
        BtnSelectAll.Visibility = Visibility.Collapsed;
        BtnMultiSelect.Style = (Style)FindResource("GhostBtn");
        TxtMultiSelectLabel.Text = "Select";
    }

    private void BtnMultiSelect_Click(object sender, RoutedEventArgs e)
    {
        _isMultiSelectMode = !_isMultiSelectMode;
        if (!_isMultiSelectMode)
        {
            _selectedFolderIds.Clear();
            _selectedItemIds.Clear();
            BtnSelectAll.Visibility = Visibility.Collapsed;
            BtnMultiSelect.Style = (Style)FindResource("GhostBtn");
            TxtMultiSelectLabel.Text = "Select";
        }
        else
        {
            // Seed with currently selected single item/folder if any
            if (_selectedFolder != null) _selectedFolderIds.Add(_selectedFolder.Id);
            if (_selectedItem != null) _selectedItemIds.Add(_selectedItem.Id);
            BtnSelectAll.Visibility = Visibility.Visible;
            BtnMultiSelect.Style = (Style)FindResource("GoldBtn");
        }
        RenderLibraryContent();
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_isMultiSelectMode) return;

        var visibleFolders = _openFolder == null ? _engine.Data.Folders : new List<WallpaperFolder>();
        var visibleItems = _openFolder == null ? _engine.GetFolderItems(null) : _engine.GetFolderItems(_openFolder.Id);
        int totalVisible = visibleFolders.Count + visibleItems.Count;
        int currentlyChecked = _selectedFolderIds.Count + _selectedItemIds.Count;

        if (totalVisible > 0 && currentlyChecked >= totalVisible)
        {
            _selectedFolderIds.Clear();
            _selectedItemIds.Clear();
        }
        else
        {
            _selectedFolderIds.Clear();
            _selectedItemIds.Clear();
            foreach (var f in visibleFolders) _selectedFolderIds.Add(f.Id);
            foreach (var w in visibleItems) _selectedItemIds.Add(w.Id);
        }

        UpdateSelectionHighlights();
        UpdateCommandBarState();
    }

    private void UpdateCommandBarState()
    {
        if (_isMultiSelectMode)
        {
            int count = _selectedFolderIds.Count + _selectedItemIds.Count;
            TxtMultiSelectLabel.Text = count > 0 ? $"Select ({count})" : "Select";
            BtnCmdPlay.IsEnabled = count > 0;
            BtnCmdRename.IsEnabled = count == 1;
            BtnCmdDelete.IsEnabled = count > 0;

            var visibleFolders = _openFolder == null ? _engine.Data.Folders : new List<WallpaperFolder>();
            var visibleItems = _openFolder == null ? _engine.GetFolderItems(null) : _engine.GetFolderItems(_openFolder.Id);
            int totalVisible = visibleFolders.Count + visibleItems.Count;
            TxtSelectAllLabel.Text = (totalVisible > 0 && count >= totalVisible) ? "None" : "All";
            return;
        }

        TxtMultiSelectLabel.Text = "Select";
        bool hasTarget = _selectedItem != null || _selectedFolder != null || _openFolder != null;
        BtnCmdPlay.IsEnabled = hasTarget;
        BtnCmdRename.IsEnabled = hasTarget;
        BtnCmdDelete.IsEnabled = hasTarget;
    }

    private void BtnCmdPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            if (_selectedFolderIds.Count > 0)
            {
                var f = _engine.Data.Folders.FirstOrDefault(x => _selectedFolderIds.Contains(x.Id));
                if (f != null) _engine.PlayFolder(f);
            }
            else if (_selectedItemIds.Count > 0)
            {
                var w = _engine.Data.Wallpapers.FirstOrDefault(x => _selectedItemIds.Contains(x.Id));
                if (w != null) _engine.PlaySingleFixed(w);
            }
            return;
        }

        if (_selectedItem != null)
        {
            _engine.PlaySingleFixed(_selectedItem);
        }
        else if (_openFolder == null)
        {
            if (_selectedFolder != null) _engine.PlayFolder(_selectedFolder);
        }
        else
        {
            _engine.PlayFolder(_openFolder);
        }
    }

    private void BtnCmdRename_Click(object sender, RoutedEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            if (_selectedFolderIds.Count == 1 && _selectedItemIds.Count == 0)
            {
                var f = _engine.Data.Folders.FirstOrDefault(x => _selectedFolderIds.Contains(x.Id));
                if (f != null)
                {
                    ClearMultiSelectState();
                    _selectedFolder = f;
                    RenameFolderPrompt(f);
                }
            }
            else if (_selectedItemIds.Count == 1 && _selectedFolderIds.Count == 0)
            {
                var w = _engine.Data.Wallpapers.FirstOrDefault(x => _selectedItemIds.Contains(x.Id));
                if (w != null)
                {
                    ClearMultiSelectState();
                    _selectedItem = w;
                    DetailsInspectorPanel.Visibility = Visibility.Visible;
                    RefreshInspector();
                    TxtInspectorName.Focus();
                    TxtInspectorName.SelectAll();
                }
            }
            return;
        }

        if (_selectedItem != null)
        {
            DetailsInspectorPanel.Visibility = Visibility.Visible;
            TxtInspectorName.Focus();
            TxtInspectorName.SelectAll();
        }
        else if (_openFolder == null)
        {
            if (_selectedFolder != null) RenameFolderPrompt(_selectedFolder);
        }
        else
        {
            var folder = _openFolder;
            _openFolder = null;
            _selectedFolder = folder;
            RenameFolderPrompt(folder);
        }
    }

    private void BtnCmdDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            DeleteMultiSelected();
            return;
        }

        if (_selectedItem != null)
        {
            BtnInspectorDelete_Click(sender, e);
        }
        else if (_openFolder == null)
        {
            if (_selectedFolder != null) DeleteFolderPrompt(_selectedFolder);
        }
        else
        {
            DeleteFolderPrompt(_openFolder);
        }
    }

    private void DeleteMultiSelected()
    {
        var itemsToDelete = _engine.Data.Wallpapers.Where(w => _selectedItemIds.Contains(w.Id)).ToList();
        var foldersToDelete = _engine.Data.Folders.Where(f => _selectedFolderIds.Contains(f.Id)).ToList();
        if (itemsToDelete.Count == 0 && foldersToDelete.Count == 0) return;

        foreach (var item in itemsToDelete)
        {
            EvictThumbnailCache(item.Id);
            _engine.DeleteWallpaper(item);
        }

        foreach (var folder in foldersToDelete)
        {
            foreach (var item in _engine.GetFolderItems(folder.Id)) EvictThumbnailCache(item.Id);
            _engine.DeleteFolder(folder);
            if (_openFolder?.Id == folder.Id) _openFolder = null;
        }

        _selectedItemIds.Clear();
        _selectedFolderIds.Clear();
        _selectedItem = null;
        _selectedFolder = null;
        DetailsInspectorPanel.Visibility = Visibility.Collapsed;
        RefreshAllUi();
    }

    private void RenderLibraryContent()
    {
        _singleClickTimer.Stop();
        _pendingSingleClickAction = null;
        int gen = Interlocked.Increment(ref _renderGeneration);
        ContentPanel.Children.Clear();

        if (_openFolder == null)
        {
            BtnBackToRoot.Visibility = Visibility.Collapsed;
            TxtCurrentSectionTitle.Text = "Library";

            var folders = _engine.Data.Folders
                .OrderBy(f => f.CreatedAt)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var rootItems = _engine.GetFolderItems(null);

            if (_selectedFolder != null && !folders.Contains(_selectedFolder))
                _selectedFolder = null;
            if (_selectedItem != null && !rootItems.Contains(_selectedItem))
                _selectedItem = null;

            foreach (var folder in folders)
            {
                ContentPanel.Children.Add(BuildFolderCard(folder));
            }

            for (int i = 0; i < rootItems.Count; i++)
            {
                ContentPanel.Children.Add(BuildWallpaperCard(rootItems[i], rootItems, i));
            }

            EmptyState.Visibility = (folders.Count == 0 && rootItems.Count == 0) ? Visibility.Visible : Visibility.Collapsed;
            TxtEmptyTitle.Text = "Library is empty";
            TxtEmptySub.Text = "Paste a website URL above to download wallpapers, or drop images into the wallpaper folder.";
        }
        else
        {
            if (!_engine.Data.Folders.Contains(_openFolder))
            {
                _openFolder = null;
                RenderLibraryContent();
                return;
            }

            BtnBackToRoot.Visibility = Visibility.Visible;
            TxtCurrentSectionTitle.Text = _openFolder.Name;

            var items = _engine.GetFolderItems(_openFolder.Id);

            for (int i = 0; i < items.Count; i++)
            {
                ContentPanel.Children.Add(BuildWallpaperCard(items[i], items, i));
            }

            EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TxtEmptyTitle.Text = "This folder is empty";
            TxtEmptySub.Text = "Paste a URL above or drop images into this folder.";
        }

        UpdateCommandBarState();
        SyncGridColumns();
    }

    // Frozen shared brushes eliminate per-card DependencyObject allocations during render/resize
    private static readonly SolidColorBrush BadgeDarkBrush = CreateFrozenBrush(185, 9, 12, 18);
    private static readonly SolidColorBrush BadgeFixedBrush = CreateFrozenBrush(225, 138, 112, 48);
    private static readonly SolidColorBrush BadgeActiveBrush = CreateFrozenBrush(225, 58, 58, 66);
    private static readonly SolidColorBrush CheckBgCheckedBrush = CreateFrozenBrush(235, 168, 134, 62);
    private static readonly SolidColorBrush CheckBgUncheckedBrush = CreateFrozenBrush(170, 12, 12, 15);
    private static readonly SolidColorBrush CheckBorderCheckedBrush = CreateFrozenBrush(255, 242, 224, 178);
    private static readonly SolidColorBrush CheckBorderUncheckedBrush = CreateFrozenBrush(200, 200, 196, 188);
    private static readonly SolidColorBrush CheckGlyphBrush = CreateFrozenBrush(255, 20, 16, 10);

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static void AttachRoundedClip(FrameworkElement element, double radius)
    {
        // Reuse a single RectangleGeometry per card instead of allocating a new geometry on every resize frame
        var geo = new RectangleGeometry(new Rect(0, 0, 0, 0), radius, radius);
        double lastW = -1;
        double lastH = -1;
        element.Clip = geo;
        element.SizeChanged += (_, e) =>
        {
            double nw = e.NewSize.Width;
            double nh = e.NewSize.Height;
            if (nw > 0 && nh > 0 && (Math.Abs(nw - lastW) >= 0.5 || Math.Abs(nh - lastH) >= 0.5))
            {
                lastW = nw;
                lastH = nh;
                geo.Rect = new Rect(0, 0, nw, nh);
            }
        };
    }

    private Border BuildFolderCard(WallpaperFolder folder)
    {
        var items = _engine.GetFolderItems(folder.Id);
        bool isPlayingFolder = _engine.Data.Settings.Mode == PlayMode.FolderShuffle && _engine.Data.Settings.ActiveFolderId == folder.Id;
        bool isSelectedFolder = _isMultiSelectMode
            ? _selectedFolderIds.Contains(folder.Id)
            : _selectedFolder?.Id == folder.Id;

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Tag = folder
        };
        card.SetResourceReference(Border.BackgroundProperty, isSelectedFolder ? "AccentTintBrush" : "CardSurfaceBrush");

        card.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (_isMultiSelectMode)
            {
                if (!_selectedFolderIds.Add(folder.Id)) _selectedFolderIds.Remove(folder.Id);
                UpdateSelectionHighlights();
                UpdateCommandBarState();
                return;
            }

            if (e.ClickCount >= 2)
            {
                _singleClickTimer.Stop();
                _pendingSingleClickAction = null;
                _openFolder = folder;
                _selectedFolder = null;
                _selectedItem = null;
                ClearMultiSelectState();
                DetailsInspectorPanel.Visibility = Visibility.Collapsed;
                RenderLibraryContent();
            }
            else
            {
                _selectedFolder = folder;
                _selectedItem = null;
                UpdateSelectionHighlights();
                UpdateCommandBarState();
                if (DetailsInspectorPanel.Visibility == Visibility.Visible)
                {
                    // Inspector is already open (no 4x3->3x3 layout shift): update instantly in 0ms!
                    RefreshInspector();
                }
                else
                {
                    _pendingSingleClickAction = () =>
                    {
                        if (_selectedFolder?.Id == folder.Id && _openFolder == null && !_isMultiSelectMode)
                            RefreshInspector();
                    };
                    _singleClickTimer.Stop();
                    _singleClickTimer.Start();
                }
            }
        };

        var root = new StackPanel();

        // Cover preview or sleek icon box (native 4K 16:9 Aspect4KBox with count badge so height matches Wallpaper cards identically)
        var coverBox = new Grid();
        var cover = new Border
        {
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            ClipToBounds = true
        };
        cover.SetResourceReference(Border.BackgroundProperty, "BgCardBrush");
        if (items.Count > 0)
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            AssignThumbnailAsync(img, items[0], 320, Volatile.Read(ref _renderGeneration));
            cover.Child = img;
        }
        else
        {
            var icon = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource("IconFolder"),
                Width = 38,
                Height = 38,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "BorderMetalBrush");
            cover.Child = icon;
        }
        coverBox.Children.Add(cover);

        var countBadge = new Border
        {
            Background = BadgeDarkBrush,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = $"{items.Count} wallpaper(s)", FontSize = 10.5, Foreground = Brushes.White }
        };
        coverBox.Children.Add(countBadge);

        if (_isMultiSelectMode)
        {
            coverBox.Children.Add(BuildSelectCheckBadge(isSelectedFolder));
        }

        root.Children.Add(new Aspect4KBox { Child = coverBox });

        if (_renamingFolderId == folder.Id)
        {
            var renameBox = new System.Windows.Controls.TextBox
            {
                Text = folder.Name,
                Style = (Style)FindResource("AppTextBox"),
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 0, 2)
            };
            bool committed = false;
            void CommitRename()
            {
                if (committed) return;
                committed = true;
                string newName = renameBox.Text.Trim();
                _renamingFolderId = null;
                if (!string.IsNullOrEmpty(newName) && !string.Equals(newName, folder.Name, StringComparison.Ordinal))
                {
                    if (!_engine.RenameFolder(folder, newName, out string? error) && !string.IsNullOrEmpty(error))
                    {
                        System.Windows.MessageBox.Show(this, error, "Rename Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                RenderLibraryContent();
            }
            renameBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter) { ke.Handled = true; CommitRename(); }
                else if (ke.Key == Key.Escape) { committed = true; _renamingFolderId = null; RenderLibraryContent(); }
            };
            renameBox.LostFocus += (_, _) => CommitRename();
            renameBox.Loaded += (_, _) =>
            {
                renameBox.Focus();
                renameBox.SelectAll();
            };
            root.Children.Add(renameBox);
        }
        else
        {
            var titleTb = new TextBlock
            {
                Text = folder.Name + (isPlayingFolder ? "  (Playing)" : ""),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(9, 6, 9, 7)
            };
            titleTb.SetResourceReference(TextBlock.FontSizeProperty, "AppFontSizeSm");
            titleTb.SetResourceReference(ForegroundProperty, isPlayingFolder ? "GoldBrush" : "TextPrimaryBrush");
            root.Children.Add(titleTb);
        }

        // Layer 1 (bottom): wallpaper + title clipped with exact vector rounded corners
        AttachRoundedClip(root, 10);

        // Layer 2 (top): rounded border frame drawn ABOVE the clipped image so corners are razor-sharp
        var frameOverlay = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(isPlayingFolder || isSelectedFolder ? 1.5 : 1),
            IsHitTestVisible = false,
            Tag = "FrameOverlay"
        };
        frameOverlay.SetResourceReference(Border.BorderBrushProperty, isPlayingFolder ? "GoldBrush" : isSelectedFolder ? "GoldBorderBrush" : "BorderSubtleBrush");

        var layers = new Grid();
        layers.Children.Add(root);
        layers.Children.Add(frameOverlay);
        card.Child = layers;
        return card;
    }

    private Border BuildWallpaperCard(WallpaperItem item, List<WallpaperItem> folderItems, int index)
    {
        bool isSelected = _isMultiSelectMode
            ? _selectedItemIds.Contains(item.Id)
            : _selectedItem?.Id == item.Id;

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Tag = item
        };
        card.SetResourceReference(Border.BackgroundProperty, isSelected ? "AccentTintBrush" : "CardSurfaceBrush");

        card.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (_isMultiSelectMode)
            {
                if (!_selectedItemIds.Add(item.Id)) _selectedItemIds.Remove(item.Id);
                UpdateSelectionHighlights();
                UpdateCommandBarState();
                return;
            }

            _selectedItem = item;
            _selectedFolder = null;
            if (e.ClickCount >= 2)
            {
                _singleClickTimer.Stop();
                _pendingSingleClickAction = null;
                bool inspectorWasOpen = DetailsInspectorPanel.Visibility == Visibility.Visible;
                var preview = new PreviewWindow(new List<WallpaperItem>(folderItems), index, _engine) { Owner = this };
                preview.ShowDialog();
                _singleClickTimer.Stop();
                _pendingSingleClickAction = null;
                if (!inspectorWasOpen)
                {
                    _selectedItem = null;
                    DetailsInspectorPanel.Visibility = Visibility.Collapsed;
                }
                RefreshAllUi();
                TrimProcessMemory(aggressive: false);
            }
            else
            {
                UpdateSelectionHighlights();
                UpdateCommandBarState();
                if (DetailsInspectorPanel.Visibility == Visibility.Visible)
                {
                    // Inspector is already open (no 4x3->3x3 layout shift): update instantly in 0ms!
                    RefreshInspector();
                }
                else
                {
                    _pendingSingleClickAction = () =>
                    {
                        if (_selectedItem?.Id == item.Id && !_isMultiSelectMode)
                            RefreshInspector();
                    };
                    _singleClickTimer.Stop();
                    _singleClickTimer.Start();
                }
            }
        };

        var root = new StackPanel();
        var thumbBox = new Grid();
        var clip = new Border { CornerRadius = new CornerRadius(9, 9, 0, 0), ClipToBounds = true };
        clip.SetResourceReference(Border.BackgroundProperty, "BgCardBrush");
        var thumbImg = new Image { Stretch = Stretch.UniformToFill };
        AssignThumbnailAsync(thumbImg, item, 280, Volatile.Read(ref _renderGeneration));
        clip.Child = thumbImg;
        thumbBox.Children.Add(clip);

        // Spec badge (W×H · KB)
        var badge = new Border
        {
            Background = BadgeDarkBrush,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = new TextBlock { Text = $"{item.ResolutionText} · {item.FileSizeKbText}", FontSize = 10.5, Foreground = Brushes.White }
        };
        thumbBox.Children.Add(badge);

        if (item.IsCurrent)
        {
            var curBadge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock { Text = item.IsFixed ? "Fixed" : "Active", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
            };
            curBadge.Background = item.IsFixed ? BadgeFixedBrush : BadgeActiveBrush;
            thumbBox.Children.Add(curBadge);
        }

        if (_isMultiSelectMode)
        {
            thumbBox.Children.Add(BuildSelectCheckBadge(isSelected));
        }

        root.Children.Add(new Aspect4KBox { Child = thumbBox });

        var nameTb = new TextBlock
        {
            Text = item.FileName,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(9, 6, 9, 7)
        };
        nameTb.SetResourceReference(TextBlock.FontSizeProperty, "AppFontSizeSm");
        root.Children.Add(nameTb);

        // Layer 1 (bottom): wallpaper + title clipped with exact vector rounded corners
        AttachRoundedClip(root, 10);

        // Layer 2 (top): rounded border frame drawn ABOVE the clipped image so corners are razor-sharp
        var frameOverlay = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(isSelected || item.IsCurrent ? 1.5 : 1),
            IsHitTestVisible = false,
            Tag = "FrameOverlay"
        };
        frameOverlay.SetResourceReference(Border.BorderBrushProperty,
            item.IsFixed ? "GoldBrush" : isSelected || item.IsCurrent ? "GoldBorderBrush" : "BorderSubtleBrush");

        var layers = new Grid();
        layers.Children.Add(root);
        layers.Children.Add(frameOverlay);
        card.Child = layers;
        return card;
    }

    private static Border BuildSelectCheckBadge(bool isChecked)
    {
        var check = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(1.5),
            IsHitTestVisible = false,
            Tag = "SelectCheck",
            Background = isChecked ? CheckBgCheckedBrush : CheckBgUncheckedBrush,
            BorderBrush = isChecked ? CheckBorderCheckedBrush : CheckBorderUncheckedBrush,
            Child = new TextBlock
            {
                Text = isChecked ? "✓" : "",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = CheckGlyphBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        return check;
    }

    private void UpdateSelectionHighlights()
    {
        foreach (var child in ContentPanel.Children.OfType<Border>())
        {
            var layers = child.Child as Grid;
            var frameOverlay = layers?.Children
                .OfType<Border>()
                .FirstOrDefault(b => Equals(b.Tag, "FrameOverlay"));

            Border? checkBadge = null;
            if (layers?.Children.OfType<StackPanel>().FirstOrDefault()?.Children.OfType<Aspect4KBox>().FirstOrDefault()?.Child is Grid mediaGrid)
            {
                checkBadge = mediaGrid.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, "SelectCheck"));
            }

            if (child.Tag is WallpaperFolder f)
            {
                bool isSel = _isMultiSelectMode ? _selectedFolderIds.Contains(f.Id) : _selectedFolder?.Id == f.Id;
                bool isPlaying = _engine.Data.Settings.Mode == PlayMode.FolderShuffle && _engine.Data.Settings.ActiveFolderId == f.Id;
                child.SetResourceReference(Border.BackgroundProperty, isSel ? "AccentTintBrush" : "CardSurfaceBrush");
                if (frameOverlay != null)
                {
                    frameOverlay.BorderThickness = new Thickness(isPlaying || isSel ? 1.5 : 1);
                    frameOverlay.SetResourceReference(Border.BorderBrushProperty, isPlaying || (isSel && _isMultiSelectMode) ? "GoldBrush" : isSel ? "GoldBorderBrush" : "BorderSubtleBrush");
                }
                if (checkBadge != null) UpdateCheckBadgeVisual(checkBadge, isSel);
            }
            else if (child.Tag is WallpaperItem w)
            {
                bool isSel = _isMultiSelectMode ? _selectedItemIds.Contains(w.Id) : _selectedItem?.Id == w.Id;
                child.SetResourceReference(Border.BackgroundProperty, isSel ? "AccentTintBrush" : "CardSurfaceBrush");
                if (frameOverlay != null)
                {
                    frameOverlay.BorderThickness = new Thickness(isSel || w.IsCurrent ? 1.5 : 1);
                    frameOverlay.SetResourceReference(Border.BorderBrushProperty, w.IsFixed || (isSel && _isMultiSelectMode) ? "GoldBrush" : isSel || w.IsCurrent ? "GoldBorderBrush" : "BorderSubtleBrush");
                }
                if (checkBadge != null) UpdateCheckBadgeVisual(checkBadge, isSel);
            }
        }
    }

    private static void UpdateCheckBadgeVisual(Border check, bool isChecked)
    {
        check.Background = isChecked ? CheckBgCheckedBrush : CheckBgUncheckedBrush;
        check.BorderBrush = isChecked ? CheckBorderCheckedBrush : CheckBorderUncheckedBrush;
        if (check.Child is TextBlock tb) tb.Text = isChecked ? "✓" : "";
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (ViewLibrary.Visibility != Visibility.Visible) return;
        // Ignore shortcuts while typing in a TextBox
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox) return;

        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            if (_isMultiSelectMode)
            {
                DeleteMultiSelected();
            }
            else if (_selectedItem != null)
            {
                BtnInspectorDelete_Click(sender, e);
            }
            else if (_openFolder == null && _selectedFolder != null)
            {
                DeleteFolderPrompt(_selectedFolder);
            }
        }
        else if (e.Key == Key.F2)
        {
            e.Handled = true;
            BtnCmdRename_Click(sender, e);
        }
        else if (e.Key == Key.Enter)
        {
            // Enter is strictly reserved for saving while renaming inside a TextBox;
            // swallow it outside TextBoxes so it never activates focused buttons like Multi-Select.
            e.Handled = true;
        }
    }

    // ==================== RIGHT DETAILS INSPECTOR ====================

    private void RefreshInspector()
    {
        bool wasCollapsed = DetailsInspectorPanel.Visibility != Visibility.Visible;

        if (_selectedItem != null && _engine.Data.Wallpapers.Contains(_selectedItem) && _selectedItem.FileExists)
        {
            DetailsInspectorPanel.Visibility = Visibility.Visible;
            if (wasCollapsed)
            {
                _inspectorOpenedAtUtc = DateTime.UtcNow;
                _inspectorPreviewPointerDown = false;
            }
            SyncGridColumns();

            AssignThumbnailAsync(ImgInspector, _selectedItem, 320, Volatile.Read(ref _renderGeneration));
            TxtInspectorNameLabel.Text = "File Name";
            TxtInspectorName.Text = Path.GetFileNameWithoutExtension(_selectedItem.FileName);
            TxtInspectorRow1Label.Text = "Dimensions";
            TxtInspectorDim.Text = _selectedItem.ResolutionText;
            TxtInspectorSize.Text = _selectedItem.FileSizeDetailedText;
            TxtInspectorRow3Label.Text = "Format";
            TxtInspectorFormat.Text = _selectedItem.FormatText;
            InspectorRowFolder.Visibility = Visibility.Visible;
            var folder = _engine.Data.Folders.FirstOrDefault(f => f.Id == _selectedItem.FolderId);
            TxtInspectorFolder.Text = folder?.Name ?? "Root";
            TxtInspectorDateLabel.Text = "Added";
            TxtInspectorDate.Text = _selectedItem.DownloadedAt.ToString("yyyy-MM-dd HH:mm");
            string? itemUrl = !string.IsNullOrWhiteSpace(_selectedItem.SourceUrl)
                ? _selectedItem.SourceUrl
                : folder?.SourceUrl;
            SetInspectorSourceUrl(itemUrl);

            BtnInspectorPrimary.Content = "Play This Wallpaper (Fixed)";
            BtnInspectorSecondary.Content = "Open Full Preview";
            TxtInspectorDeleteLabel.Text = "Delete File";
            return;
        }

        if (_selectedFolder != null && _engine.Data.Folders.Contains(_selectedFolder))
        {
            DetailsInspectorPanel.Visibility = Visibility.Visible;
            if (wasCollapsed)
            {
                _inspectorOpenedAtUtc = DateTime.UtcNow;
                _inspectorPreviewPointerDown = false;
            }
            SyncGridColumns();

            var items = _engine.GetFolderItems(_selectedFolder.Id);
            long totalBytes = items.Sum(w => w.FileSizeBytes);
            long totalKb = (long)Math.Round(totalBytes / 1024.0);
            double totalMb = totalBytes / (1024.0 * 1024.0);

            if (items.Count > 0)
                AssignThumbnailAsync(ImgInspector, items[0], 320, Volatile.Read(ref _renderGeneration));
            else
                ImgInspector.Source = null;
            TxtInspectorNameLabel.Text = "Folder Name";
            TxtInspectorName.Text = _selectedFolder.Name;
            TxtInspectorRow1Label.Text = "Wallpapers";
            TxtInspectorDim.Text = $"{items.Count} image(s)";
            TxtInspectorSize.Text = totalBytes < 1024
                ? $"{totalBytes} B"
                : $"{totalKb:N0} KB  ({totalMb:F2} MB)";
            TxtInspectorRow3Label.Text = "Type";
            TxtInspectorFormat.Text = "Folder";
            InspectorRowFolder.Visibility = Visibility.Collapsed;
            TxtInspectorDateLabel.Text = "Created";
            TxtInspectorDate.Text = _selectedFolder.CreatedAt.ToString("yyyy-MM-dd HH:mm");
            SetInspectorSourceUrl(_selectedFolder.SourceUrl);

            BtnInspectorPrimary.Content = "Play Folder (Shuffle)";
            BtnInspectorSecondary.Content = "Open Folder";
            TxtInspectorDeleteLabel.Text = "Delete Folder";
            return;
        }

        DetailsInspectorPanel.Visibility = Visibility.Collapsed;
        SyncGridColumns();
    }

    private string _currentInspectorSourceUrl = string.Empty;

    private void SetInspectorSourceUrl(string? rawUrl)
    {
        string url = rawUrl?.Trim() ?? string.Empty;
        // Only treat http:// or https:// addresses as download URLs; never show local disk paths here
        bool isWebUrl = Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        if (!isWebUrl)
        {
            _currentInspectorSourceUrl = string.Empty;
            TxtInspectorSource.Text = "Local";
            TxtInspectorSource.SetResourceReference(ForegroundProperty, "TextMutedBrush");
            TxtInspectorSource.Cursor = System.Windows.Input.Cursors.Arrow;
            TxtInspectorSource.ToolTip = null;
        }
        else
        {
            _currentInspectorSourceUrl = url;
            TxtInspectorSource.Text = url;
            TxtInspectorSource.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
            TxtInspectorSource.Cursor = System.Windows.Input.Cursors.Hand;
            TxtInspectorSource.ToolTip = url;
        }
    }

    private void TxtInspectorSource_Click(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentInspectorSourceUrl)) return;
        try
        {
            // Silently copy URL to clipboard without replacing displayed text with "Copied!"
            System.Windows.Clipboard.SetText(_currentInspectorSourceUrl);
        }
        catch { }
    }

    private void TxtInspectorName_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            BtnRenameFile_Click(sender, e);
            Keyboard.ClearFocus();
        }
    }

    private void BtnCloseInspector_Click(object sender, RoutedEventArgs e)
    {
        _selectedItem = null;
        _selectedFolder = null;
        DetailsInspectorPanel.Visibility = Visibility.Collapsed;
        SyncGridColumns();
        RenderLibraryContent();
    }

    private void BtnRenameFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            if (!_engine.RenameWallpaper(_selectedItem, TxtInspectorName.Text, out string? error))
            {
                if (!string.IsNullOrEmpty(error))
                    System.Windows.MessageBox.Show(this, error, "Rename Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            EvictThumbnailCache(_selectedItem.Id);
            RefreshAllUi();
        }
        else if (_selectedFolder != null)
        {
            if (!_engine.RenameFolder(_selectedFolder, TxtInspectorName.Text.Trim(), out string? error) && !string.IsNullOrEmpty(error))
            {
                System.Windows.MessageBox.Show(this, error, "Rename Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            RefreshAllUi();
        }
    }

    private void BtnInspectorPlayFixed_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            _engine.PlaySingleFixed(_selectedItem);
        }
        else if (_selectedFolder != null)
        {
            _engine.PlayFolder(_selectedFolder);
        }
    }

    private void InspectorPreview_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _inspectorPreviewPointerDown = true;
    }

    private void InspectorPreview_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _inspectorPreviewPointerDown = false;
    }

    private void InspectorPreview_Click(object sender, RoutedEventArgs e)
    {
        bool validPress = _inspectorPreviewPointerDown;
        _inspectorPreviewPointerDown = false;

        // Ignore mouse-up that leaked from clicking a 4th-column card right before the inspector opened underneath the cursor
        if (e is MouseButtonEventArgs && (!validPress || (DateTime.UtcNow - _inspectorOpenedAtUtc).TotalMilliseconds < 300))
            return;

        if (_selectedItem != null)
        {
            var list = _engine.GetFolderItems(_selectedItem.FolderId);
            if (list.Count == 0) list = new List<WallpaperItem> { _selectedItem };
            int idx = Math.Max(0, list.FindIndex(x => x.Id == _selectedItem.Id));
            var preview = new PreviewWindow(list, idx, _engine) { Owner = this };
            preview.ShowDialog();
            RefreshAllUi();
        }
        else if (_selectedFolder != null)
        {
            _openFolder = _selectedFolder;
            _selectedFolder = null;
            _selectedItem = null;
            DetailsInspectorPanel.Visibility = Visibility.Collapsed;
            RenderLibraryContent();
        }
    }

    private void BtnInspectorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem != null)
        {
            var target = _selectedItem;
            _selectedItem = null;
            EvictThumbnailCache(target.Id);
            _engine.DeleteWallpaper(target);
            RefreshAllUi();
        }
        else if (_selectedFolder != null)
        {
            DeleteFolderPrompt(_selectedFolder);
        }
    }

    // ==================== FOLDER MANAGEMENT ====================

    private void BtnNewFolder_Click(object sender, RoutedEventArgs e)
    {
        // File Explorer behavior: immediately create folder & enter inline rename mode
        _openFolder = null;
        _selectedItem = null;
        DetailsInspectorPanel.Visibility = Visibility.Collapsed;
        var created = _engine.CreateFolder("New Folder");
        _renamingFolderId = created.Id;
        RenderLibraryContent();
    }

    private void RenameFolderPrompt(WallpaperFolder folder)
    {
        _renamingFolderId = folder.Id;
        RenderLibraryContent();
    }

    private void DeleteFolderPrompt(WallpaperFolder folder)
    {
        foreach (var item in _engine.GetFolderItems(folder.Id)) EvictThumbnailCache(item.Id);
        _engine.DeleteFolder(folder);
        if (_openFolder?.Id == folder.Id) _openFolder = null;
        if (_selectedFolder?.Id == folder.Id) _selectedFolder = null;
        RefreshAllUi();
    }

    private void ImportLocalFilesIntoFolder(IEnumerable<string> paths, WallpaperFolder? folder)
    {
        var hashes = _engine.Data.Wallpapers.Select(w => w.ContentHash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<WallpaperItem>();

        foreach (string src in paths)
        {
            try
            {
                if (!File.Exists(src)) continue;
                byte[] bytes = File.ReadAllBytes(src);
                string hash = StorageService.ComputeSha256(bytes);
                if (!hashes.Add(hash)) continue;

                var (w, h, ext) = WindowsWallpaperService.InspectImageBytes(bytes);
                if (string.IsNullOrEmpty(ext)) ext = Path.GetExtension(src);
                string baseName = Path.GetFileNameWithoutExtension(src);

                string destPath;
                if (folder != null)
                {
                    destPath = _storage.AllocateUniqueFilePath(folder, baseName, ext);
                }
                else
                {
                    string cleanBase = StorageService.SanitizeFileName(baseName);
                    string e2 = ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
                    destPath = Path.Combine(_storage.WarehouseDirectory, cleanBase + e2);
                    int c = 1;
                    while (File.Exists(destPath)) destPath = Path.Combine(_storage.WarehouseDirectory, $"{cleanBase}_{c++}{e2}");
                }

                File.WriteAllBytes(destPath, bytes);
                string fn = Path.GetFileName(destPath);

                added.Add(new WallpaperItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FileName = fn,
                    Title = Path.GetFileNameWithoutExtension(fn),
                    FolderId = folder?.Id,
                    RelativePath = folder != null ? Path.Combine(folder.RelativePath, fn) : fn,
                    FullPath = destPath,
                    SourceUrl = src,
                    PageUrl = "Local",
                    Width = w,
                    Height = h,
                    FileSizeBytes = bytes.Length,
                    ContentHash = hash,
                    DownloadedAt = DateTime.Now
                });
            }
            catch { }
        }
        if (added.Count > 0) _engine.AddDownloadedItems(added);
    }

    private void UrlDropBar_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            UrlDropBar.SetResourceReference(Border.BorderBrushProperty, "GoldBorderBrush");
            e.Handled = true;
        }
    }

    private void UrlDropBar_DragLeave(object sender, DragEventArgs e)
    {
        UrlDropBar.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2D, 0x2B, 0x31));
    }

    private void UrlDropBar_Drop(object sender, DragEventArgs e)
    {
        UrlDropBar.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2D, 0x2B, 0x31));
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
            var imgs = files.Where(f => exts.Contains(Path.GetExtension(f))).ToList();
            if (imgs.Count > 0)
            {
                e.Handled = true;
                ImportLocalFilesIntoFolder(imgs, _openFolder);
                RenderLibraryContent();
            }
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
            var imgs = files.Where(f => exts.Contains(Path.GetExtension(f))).ToList();
            if (imgs.Count > 0)
            {
                var target = _openFolder ?? _engine.CreateFolder($"Local_{DateTime.Now:yyyyMMdd}");
                ImportLocalFilesIntoFolder(imgs, target);
                _openFolder = target;
                NavLibrary.IsChecked = true;
                RenderLibraryContent();
            }
        }
        else if (e.Data.GetDataPresent(System.Windows.DataFormats.UnicodeText))
        {
            string txt = e.Data.GetData(System.Windows.DataFormats.UnicodeText)?.ToString() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(txt))
            {
                TxtUrlInput.Text = txt.Trim();
                NavLibrary.IsChecked = true;
            }
        }
    }

    // ==================== SETTINGS ====================

    private void CmbFontFamily_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;
        if (CmbFontFamily.SelectedItem is string name)
        {
            _engine.Data.Settings.FontFamilyName = name;
            App.ApplyTypography(name, _engine.Data.Settings.BaseFontSize);
            _engine.SaveAndNotify();
        }
    }

    private void SldFontSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        double val = Math.Round(SldFontSize.Value);
        TxtFontSizeValue.Text = $"{(int)val} px";
        if (_isInitializing) return;
        _engine.Data.Settings.BaseFontSize = val;
        App.ApplyTypography(_engine.Data.Settings.FontFamilyName, val);
        _engine.SaveAndNotify();
    }

    private void CmbFitStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;
        if (CmbFitStyle.SelectedIndex >= 0 && CmbFitStyle.SelectedIndex <= 5)
            _engine.SetFitStyle((WallpaperFitStyle)CmbFitStyle.SelectedIndex);
    }

    private void ScrapeOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;
        var s = _engine.Data.Settings;
        (s.MinScrapeWidth, s.MinScrapeHeight) = CmbMinResolution.SelectedIndex switch
        {
            0 => (300, 200),
            2 => (1280, 720),
            3 => (1920, 1080),
            _ => (800, 450)
        };
        s.ScrapeLandscapeOnly = ChkLandscapeOnly.IsChecked == true;
        s.EnableDynamicBrowserScrape = ChkDynamicEdge.IsChecked == true;
        _engine.SaveAndNotify();
    }

    private void SystemOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;
        _engine.Data.Settings.MinimizeToTrayOnClose = ChkMinToTray.IsChecked == true;
        _engine.SaveAndNotify();
    }

    private void ChkAutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;
        StartupService.SetAutoStart(ChkAutoStart.IsChecked == true);
    }

    private void BtnOpenWallpaperFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_storage.WarehouseDirectory) { UseShellExecute = true }); } catch { }
    }

    private void BtnMinimizeToTray_Click(object sender, RoutedEventArgs e) => Hide();
    private void BtnExitApp_Click(object sender, RoutedEventArgs e) => _requestExit();

    private double _lastRootScale = 1.0;

    private const double LockedWindowAspect = 1310.0 / 790.0;
    private const int WM_SIZING = 0x0214;
    private const int WMSZ_LEFT = 1;
    private const int WMSZ_RIGHT = 2;
    private const int WMSZ_TOP = 3;
    private const int WMSZ_TOPLEFT = 4;
    private const int WMSZ_TOPRIGHT = 5;
    private const int WMSZ_BOTTOM = 6;
    private const int WMSZ_BOTTOMLEFT = 7;
    private const int WMSZ_BOTTOMRIGHT = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(AspectLockWndProc);
        }
    }

    private IntPtr AspectLockWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SIZING && WindowState == WindowState.Normal)
        {
            var rect = Marshal.PtrToStructure<NativeRect>(lParam);
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            int edge = wParam.ToInt32();

            switch (edge)
            {
                case WMSZ_LEFT:
                case WMSZ_RIGHT:
                    rect.Bottom = rect.Top + (int)Math.Round(width / LockedWindowAspect);
                    break;
                case WMSZ_TOP:
                case WMSZ_BOTTOM:
                    rect.Right = rect.Left + (int)Math.Round(height * LockedWindowAspect);
                    break;
                case WMSZ_TOPLEFT:
                    rect.Top = rect.Bottom - (int)Math.Round(width / LockedWindowAspect);
                    break;
                case WMSZ_TOPRIGHT:
                    rect.Top = rect.Bottom - (int)Math.Round(width / LockedWindowAspect);
                    break;
                case WMSZ_BOTTOMLEFT:
                case WMSZ_BOTTOMRIGHT:
                    rect.Bottom = rect.Top + (int)Math.Round(width / LockedWindowAspect);
                    break;
            }

            Marshal.StructureToPtr(rect, lParam, true);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private bool _gridUpdateQueued;

    private void QueueGridMaxWidthUpdate()
    {
        if (_gridUpdateQueued) return;
        _gridUpdateQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _gridUpdateQueued = false;
            UpdateGridMaxWidth();
        }, DispatcherPriority.Loaded);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double baseWidth = 1310.0;
        const double baseHeight = 790.0;
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;
        if (w <= 0 || h <= 0) return;

        // Uniform proportional scale based on baseline 1310x790 with deadband to avoid redundant full-tree layout passes
        double scale = Math.Clamp(Math.Min(w / baseWidth, h / baseHeight), 0.72, 2.2);
        if (Math.Abs(scale - _lastRootScale) > 0.008)
        {
            _lastRootScale = scale;
            RootScale.ScaleX = scale;
            RootScale.ScaleY = scale;
        }
        QueueGridMaxWidthUpdate();
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        QueueGridMaxWidthUpdate();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_engine.Data.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
        }
        else
        {
            _requestExit();
        }
    }
}

/// <summary>
/// Synchronously enforces an exact 4K UHD (3840 x 2160 = 16:9) aspect ratio inside WPF's Measure/Arrange pass
/// so cards scale instantaneously at full framerate during window resize with zero lag.
/// </summary>
internal sealed class Aspect4KBox : Decorator
{
    private const double Ratio = 2160.0 / 3840.0;

    protected override System.Windows.Size MeasureOverride(System.Windows.Size constraint)
    {
        if (Child == null) return new System.Windows.Size(0, 0);
        double w = double.IsInfinity(constraint.Width) ? 220 : Math.Max(0, constraint.Width);
        double h = w * Ratio;
        Child.Measure(new System.Windows.Size(w, h));
        return new System.Windows.Size(w, h);
    }

    protected override System.Windows.Size ArrangeOverride(System.Windows.Size arrangeSize)
    {
        if (Child == null) return arrangeSize;
        double w = arrangeSize.Width;
        double h = w * Ratio;
        Child.Arrange(new Rect(0, 0, w, h));
        return new System.Windows.Size(w, h);
    }
}
