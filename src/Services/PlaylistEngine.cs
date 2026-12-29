using System.IO;
using System.Windows.Threading;
using WallpaperApp.Models;

namespace WallpaperApp.Services;

public sealed class PlaylistEngine
{
    // Humanized random interval bounds (in minutes): calm, natural, never too frequent
    private const int MinRandomMinutes = 15;
    private const int MaxRandomMinutes = 45;

    private readonly StorageService _storage;
    private readonly WindowsWallpaperService _wallpaperService;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _watchDebounceTimer;
    private readonly FileSystemWatcher _watcher;
    private readonly Random _rng = new();

    private int _remainingSeconds;
    private bool _isPaused;
    private bool _isRescanning;

    public LibraryData Data { get; }

    public event Action? StateChanged;
    public event Action<string>? Notification;

    public bool IsPaused => _isPaused;

    public string StatusLabel
    {
        get
        {
            if (Data.Settings.Mode == PlayMode.Fixed)
            {
                return GetCurrentWallpaper() != null ? "Fixed" : "Idle";
            }
            var folder = GetActiveFolder();
            if (folder == null) return "Idle";
            if (_isPaused) return $"Paused · {folder.Name}";
            var items = GetFolderItems(folder.Id);
            if (items.Count <= 1) return $"Fixed · {folder.Name}";
            int minsLeft = Math.Max(1, (int)Math.Ceiling(_remainingSeconds / 60.0));
            return $"Shuffle · {folder.Name} · Next ~{minsLeft} min";
        }
    }

    public PlaylistEngine(StorageService storage, WindowsWallpaperService wallpaperService)
    {
        _storage = storage;
        _wallpaperService = wallpaperService;
        Data = _storage.Load();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;

        _watchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _watchDebounceTimer.Tick += (_, _) =>
        {
            _watchDebounceTimer.Stop();
            RescanDisk();
        };

        Directory.CreateDirectory(_storage.WarehouseDirectory);
        _watcher = new FileSystemWatcher(_storage.WarehouseDirectory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        _watcher.Created += OnWarehouseChanged;
        _watcher.Deleted += OnWarehouseChanged;
        _watcher.Renamed += OnWarehouseRenamed;
        _watcher.Changed += OnWarehouseChanged;
        _watcher.Error += (_, _) => ScheduleWatcherRescan();

        ScheduleNextHumanizedInterval();
        SyncCurrentFlags();
        _timer.Start();
    }

    private static bool IsTemporaryDownloadFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".part", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".crdownload", StringComparison.OrdinalIgnoreCase);
    }

    private void OnWarehouseChanged(object sender, FileSystemEventArgs e)
    {
        if (IsTemporaryDownloadFile(e.FullPath)) return;
        ScheduleWatcherRescan();
    }

    private void OnWarehouseRenamed(object sender, RenamedEventArgs e)
    {
        if (IsTemporaryDownloadFile(e.FullPath) && IsTemporaryDownloadFile(e.OldFullPath)) return;
        ScheduleWatcherRescan();
    }

    private void ScheduleWatcherRescan()
    {
        var app = System.Windows.Application.Current;
        if (app == null || app.Dispatcher.HasShutdownStarted) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            _watchDebounceTimer.Stop();
            _watchDebounceTimer.Start();
        });
    }

    public WallpaperFolder? GetActiveFolder()
    {
        if (string.IsNullOrEmpty(Data.Settings.ActiveFolderId)) return null;
        return Data.Folders.FirstOrDefault(f => f.Id == Data.Settings.ActiveFolderId);
    }

    public List<WallpaperItem> GetFolderItems(string? folderId)
    {
        if (string.IsNullOrEmpty(folderId))
        {
            return Data.Wallpapers
                .Where(w => string.IsNullOrEmpty(w.FolderId) && w.FileExists)
                .OrderBy(w => w.DownloadedAt)
                .ToList();
        }
        return Data.Wallpapers
            .Where(w => w.FolderId == folderId && w.FileExists)
            .OrderBy(w => w.DownloadedAt)
            .ToList();
    }

    public void RescanDisk()
    {
        if (_isRescanning) return;
        _isRescanning = true;
        try
        {
            _storage.SyncWithDisk(Data);
            SyncCurrentFlags();
            _storage.Save(Data);
            StateChanged?.Invoke();
        }
        finally
        {
            _isRescanning = false;
        }
    }

    public WallpaperItem? GetCurrentWallpaper()
    {
        if (!string.IsNullOrEmpty(Data.Settings.CurrentWallpaperId))
        {
            return Data.Wallpapers.FirstOrDefault(w => w.Id == Data.Settings.CurrentWallpaperId && w.FileExists);
        }
        return null;
    }

    private void ScheduleNextHumanizedInterval()
    {
        // Random calm delay between 15 and 45 minutes (plus jittered seconds)
        int mins = _rng.Next(MinRandomMinutes, MaxRandomMinutes + 1);
        int jitterSec = _rng.Next(0, 60);
        _remainingSeconds = mins * 60 + jitterSec;
    }

    public void PlayFolder(WallpaperFolder folder)
    {
        var items = GetFolderItems(folder.Id);
        if (items.Count == 0)
        {
            Notification?.Invoke($"Folder \"{folder.Name}\" has no wallpapers yet.");
            return;
        }

        Data.Settings.Mode = PlayMode.FolderShuffle;
        Data.Settings.ActiveFolderId = folder.Id;
        Data.Settings.FixedWallpaperId = null;
        _isPaused = false;

        var pick = PickRandomItem(items, Data.Settings.CurrentWallpaperId);
        ApplyWallpaperInternal(pick);
        ScheduleNextHumanizedInterval();
        SaveAndNotify();
    }

    public void PlaySingleFixed(WallpaperItem item)
    {
        if (!item.FileExists)
        {
            Notification?.Invoke($"File not found: {item.FileName}");
            return;
        }

        Data.Settings.Mode = PlayMode.Fixed;
        Data.Settings.ActiveFolderId = null;
        Data.Settings.FixedWallpaperId = item.Id;
        _isPaused = false;

        ApplyWallpaperInternal(item);
        SaveAndNotify();
    }

    public void NextWallpaper()
    {
        if (Data.Settings.Mode != PlayMode.FolderShuffle)
        {
            return;
        }
        var items = GetFolderItems(Data.Settings.ActiveFolderId);
        if (items.Count == 0) return;

        var next = PickRandomItem(items, Data.Settings.CurrentWallpaperId);
        ApplyWallpaperInternal(next);
        ScheduleNextHumanizedInterval();
        SaveAndNotify();
    }

    public void TogglePause()
    {
        if (Data.Settings.Mode != PlayMode.FolderShuffle) return;
        _isPaused = !_isPaused;
        StateChanged?.Invoke();
    }

    public void SetFitStyle(WallpaperFitStyle style)
    {
        Data.Settings.FitStyle = style;
        var cur = GetCurrentWallpaper();
        if (cur != null) ApplyWallpaperInternal(cur);
        SaveAndNotify();
    }

    public WallpaperFolder CreateFolder(string name, string? sourceUrl = null)
    {
        string rel = _storage.AllocateUniqueFolderName(name);
        var folder = new WallpaperFolder
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = rel,
            RelativePath = rel,
            SourceUrl = sourceUrl,
            CreatedAt = DateTime.Now
        };
        _storage.EnsureFolderDirectory(folder);
        Data.Folders.Add(folder);
        SaveAndNotify();
        return folder;
    }

    public bool RenameFolder(WallpaperFolder folder, string newName, out string? error)
    {
        bool ok = _storage.TryRenameFolder(folder, newName, Data.Wallpapers, out error);
        if (ok) SaveAndNotify();
        return ok;
    }

    public void DeleteFolder(WallpaperFolder folder)
    {
        if (Data.Settings.ActiveFolderId == folder.Id)
        {
            Data.Settings.ActiveFolderId = null;
            Data.Settings.Mode = PlayMode.Fixed;
        }

        var itemsInFolder = Data.Wallpapers.Where(w => w.FolderId == folder.Id).ToList();
        foreach (var item in itemsInFolder)
        {
            if (Data.Settings.CurrentWallpaperId == item.Id) Data.Settings.CurrentWallpaperId = null;
            if (Data.Settings.FixedWallpaperId == item.Id) Data.Settings.FixedWallpaperId = null;
            Data.Wallpapers.Remove(item);
        }

        _storage.DeleteFolderOnDisk(folder);
        Data.Folders.Remove(folder);
        SaveAndNotify();
    }

    public void AddDownloadedItems(IEnumerable<WallpaperItem> items)
    {
        foreach (var item in items)
        {
            Data.Wallpapers.Insert(0, item);
        }
        SaveAndNotify();
    }

    public bool RenameWallpaper(WallpaperItem item, string newName, out string? error)
    {
        bool ok = _storage.TryRenameWallpaper(item, newName, out error);
        if (ok) SaveAndNotify();
        return ok;
    }

    public void DeleteWallpaper(WallpaperItem item)
    {
        bool wasCurrent = Data.Settings.CurrentWallpaperId == item.Id;
        Data.Wallpapers.Remove(item);
        _storage.DeleteWallpaperFile(item);

        if (Data.Settings.FixedWallpaperId == item.Id) Data.Settings.FixedWallpaperId = null;
        if (wasCurrent)
        {
            Data.Settings.CurrentWallpaperId = null;
            if (Data.Settings.Mode == PlayMode.FolderShuffle)
            {
                var remaining = GetFolderItems(Data.Settings.ActiveFolderId);
                if (remaining.Count > 0)
                {
                    ApplyWallpaperInternal(PickRandomItem(remaining, null));
                }
            }
        }
        SaveAndNotify();
    }

    public void ApplyOnStartupIfNeeded()
    {
        if (Data.Settings.Mode == PlayMode.Fixed && !string.IsNullOrEmpty(Data.Settings.FixedWallpaperId))
        {
            var item = Data.Wallpapers.FirstOrDefault(w => w.Id == Data.Settings.FixedWallpaperId && w.FileExists);
            if (item != null) ApplyWallpaperInternal(item);
        }
        else if (Data.Settings.Mode == PlayMode.FolderShuffle && !string.IsNullOrEmpty(Data.Settings.ActiveFolderId))
        {
            var items = GetFolderItems(Data.Settings.ActiveFolderId);
            if (items.Count > 0)
            {
                var cur = items.FirstOrDefault(w => w.Id == Data.Settings.CurrentWallpaperId) ?? PickRandomItem(items, null);
                ApplyWallpaperInternal(cur);
            }
        }
    }

    public void SaveAndNotify()
    {
        SyncCurrentFlags();
        _storage.Save(Data);
        StateChanged?.Invoke();
    }

    private WallpaperItem PickRandomItem(List<WallpaperItem> items, string? excludeId)
    {
        if (items.Count == 1) return items[0];
        var pool = string.IsNullOrEmpty(excludeId)
            ? items
            : items.Where(w => w.Id != excludeId).ToList();
        if (pool.Count == 0) pool = items;
        return pool[_rng.Next(pool.Count)];
    }

    private void ApplyWallpaperInternal(WallpaperItem item)
    {
        if (_wallpaperService.ApplyWallpaper(item.FullPath, Data.Settings.FitStyle, out string? error))
        {
            item.LastAppliedAt = DateTime.Now;
            Data.Settings.CurrentWallpaperId = item.Id;
        }
        else if (!string.IsNullOrEmpty(error))
        {
            Notification?.Invoke(error);
        }
    }

    private void SyncCurrentFlags()
    {
        foreach (var w in Data.Wallpapers)
        {
            w.IsCurrent = w.Id == Data.Settings.CurrentWallpaperId;
            w.IsFixed = Data.Settings.Mode == PlayMode.Fixed && w.Id == Data.Settings.FixedWallpaperId;
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (Data.Settings.Mode != PlayMode.FolderShuffle || _isPaused) return;
        var items = GetFolderItems(Data.Settings.ActiveFolderId);
        if (items.Count <= 1) return;

        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            NextWallpaper();
        }
        else if (_remainingSeconds % 30 == 0)
        {
            // Gentle UI refresh every 30s (no frantic ticking countdown!)
            StateChanged?.Invoke();
        }
    }
}
