using System.Drawing;
using System.Windows;
using WallpaperApp.Services;
using FontFamily = System.Windows.Media.FontFamily;
using Forms = System.Windows.Forms;

namespace WallpaperApp;

public partial class App : System.Windows.Application
{
    private const string MutexName = "WallpaperApp_SingleInstance_Mutex";
    private const string ActivateEventName = "WallpaperApp_ActivateWindow_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private PlaylistEngine? _engine;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ActivateEventName);
                evt.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        StartActivationListener();

        var storage = new StorageService();
        var wallpaperService = new WindowsWallpaperService(storage.CacheDirectory);
        _engine = new PlaylistEngine(storage, wallpaperService);
        var scraper = new UrlScraperService(storage);

        ApplyTypography(_engine.Data.Settings.FontFamilyName, _engine.Data.Settings.BaseFontSize);

        _mainWindow = new MainWindow(_engine, scraper, storage, RequestExit);
        InitializeTrayIcon();

        _engine.ApplyOnStartupIfNeeded();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
                              || _engine.Data.Settings.StartMinimized;

        if (!startMinimized) _mainWindow.Show();
        else _mainWindow.Hide();
    }

    public static void ApplyTypography(string fontFamilyName, double baseFontSize)
    {
        var res = Current.Resources;
        double clamped = Math.Clamp(baseFontSize, 11.0, 18.0);
        string safeFont = string.IsNullOrWhiteSpace(fontFamilyName) ? "Segoe UI Variable Text" : fontFamilyName;

        res["AppFontFamily"] = new FontFamily($"{safeFont}, Segoe UI Variable Text, Roboto, Arial, sans-serif");
        res["AppFontSize"] = clamped;
        res["AppFontSizeSm"] = Math.Max(10.5, clamped - 2.0);
        res["AppFontSizeMd"] = clamped + 1.5;
        res["AppFontSizeLg"] = clamped + 5.5;
    }

    private void StartActivationListener()
    {
        var thread = new Thread(() =>
        {
            while (!_isExiting && _activateEvent != null)
            {
                try
                {
                    if (_activateEvent.WaitOne())
                    {
                        if (_isExiting) break;
                        Dispatcher.BeginInvoke(ShowMainWindow);
                    }
                }
                catch { break; }
            }
        })
        { IsBackground = true };
        thread.Start();
    }

    private void InitializeTrayIcon()
    {
        Icon? icon = null;
        try
        {
            var streamInfo = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo != null) icon = new Icon(streamInfo.Stream);
        }
        catch { icon = SystemIcons.Application; }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Wallpaper 1.0", null, (_, _) => Dispatcher.Invoke(ShowMainWindow));
        menu.Items.Add("Next Random Wallpaper", null, (_, _) => Dispatcher.Invoke(() => _engine?.NextWallpaper()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(RequestExit));

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "Wallpaper 1.0",
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);

        if (_engine != null)
        {
            _engine.StateChanged += UpdateTrayTooltip;
            UpdateTrayTooltip();
        }
    }

    private void UpdateTrayTooltip()
    {
        if (_trayIcon == null || _engine == null) return;
        string text = $"Wallpaper 1.0 · {_engine.StatusLabel}";
        _trayIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    public void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        _mainWindow.Focus();
    }

    public void RequestExit()
    {
        _isExiting = true;
        try
        {
            _activateEvent?.Set();
            _activateEvent?.Dispose();
        }
        catch { }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        base.OnExit(e);
    }
}
