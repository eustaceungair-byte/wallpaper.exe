using System.IO;
using System.Text.Json.Serialization;

namespace WallpaperApp.Models;

public enum PlayMode
{
    Fixed = 0,        // Single wallpaper selected -> fixed forever
    FolderShuffle = 1 // Folder selected -> randomized humanized loop
}

public enum WallpaperFitStyle
{
    Fill = 0,
    Fit = 1,
    Stretch = 2,
    Tile = 3,
    Center = 4,
    Span = 5
}

public sealed class WallpaperFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Folder";
    public string RelativePath { get; set; } = string.Empty; // folder name on disk inside wallpaper\
    public string? SourceUrl { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public sealed class WallpaperItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FileName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? FolderId { get; set; }
    public string RelativePath { get; set; } = string.Empty; // relative to wallpaper\ root
    public string SourceUrl { get; set; } = string.Empty;
    public string PageUrl { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public long FileSizeBytes { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public DateTime DownloadedAt { get; set; } = DateTime.Now;
    public DateTime? LastAppliedAt { get; set; }

    [JsonIgnore]
    public string FullPath { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsCurrent { get; set; }

    [JsonIgnore]
    public bool IsFixed { get; set; }

    [JsonIgnore]
    public bool FileExists => !string.IsNullOrEmpty(FullPath) && File.Exists(FullPath);

    [JsonIgnore]
    public bool IsLandscape => Width > Height;

    [JsonIgnore]
    public string ResolutionText => (Width > 0 && Height > 0) ? $"{Width} × {Height}" : "Unknown";

    [JsonIgnore]
    public string FormatText => Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant() switch
    {
        "" => "IMG",
        var ext => ext
    };

    [JsonIgnore]
    public string OrientationText
    {
        get
        {
            if (Width <= 0 || Height <= 0) return "Unknown";
            double ratio = (double)Width / Height;
            if (ratio >= 1.65) return "Wide";
            if (ratio >= 1.15) return "Landscape";
            if (ratio <= 0.85) return "Portrait";
            return "Square";
        }
    }

    [JsonIgnore]
    public string FileSizeKbText
    {
        get
        {
            long kb = Math.Max(1, (long)Math.Round(FileSizeBytes / 1024.0));
            return $"{kb:N0} KB";
        }
    }

    [JsonIgnore]
    public string FileSizeMbText => $"{FileSizeBytes / (1024.0 * 1024.0):F2} MB";

    [JsonIgnore]
    public string FileSizeDetailedText
    {
        get
        {
            if (FileSizeBytes < 1024) return $"{FileSizeBytes} B";
            return $"{FileSizeKbText}  ({FileSizeMbText})";
        }
    }

    [JsonIgnore]
    public string SourceHost
    {
        get
        {
            if (Uri.TryCreate(PageUrl, UriKind.Absolute, out var pageUri)) return pageUri.Host;
            if (Uri.TryCreate(SourceUrl, UriKind.Absolute, out var srcUri)) return srcUri.Host;
            return "Local";
        }
    }
}

public sealed class AppSettings
{
    public PlayMode Mode { get; set; } = PlayMode.Fixed;
    public string? ActiveFolderId { get; set; }
    public string? FixedWallpaperId { get; set; }
    public string? CurrentWallpaperId { get; set; }
    public WallpaperFitStyle FitStyle { get; set; } = WallpaperFitStyle.Fill;

    public int MinScrapeWidth { get; set; } = 800;
    public int MinScrapeHeight { get; set; } = 450;
    public bool ScrapeLandscapeOnly { get; set; } = false;
    public bool EnableDynamicBrowserScrape { get; set; } = true;

    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; } = false;

    public string FontFamilyName { get; set; } = "Segoe UI Variable Text";
    public double BaseFontSize { get; set; } = 13.5;
}

public sealed class LibraryData
{
    public AppSettings Settings { get; set; } = new();
    public List<WallpaperFolder> Folders { get; set; } = new();
    public List<WallpaperItem> Wallpapers { get; set; } = new();
}

public sealed class ScrapeReport
{
    public int UrlsProcessed { get; set; }
    public int CandidatesFound { get; set; }
    public int DownloadedCount { get; set; }
    public int SkippedDuplicate { get; set; }
    public int SkippedFiltered { get; set; }
    public int FailedCount { get; set; }
    public long TotalDownloadedBytes { get; set; }
    public string? LastErrorMessage { get; set; }
    public List<WallpaperItem> NewItems { get; } = new();
}

public sealed class ScrapeProgress
{
    public int CompletedCandidates { get; set; }
    public int TotalCandidates { get; set; }
    public int SavedCount { get; set; }
    public int SkippedCount { get; set; }
    public long DownloadedBytes { get; set; }
    public long KnownTotalBytes { get; set; }
    public string StatusText { get; set; } = string.Empty;

    public double Percent => TotalCandidates > 0
        ? Math.Clamp((double)CompletedCandidates / TotalCandidates * 100.0, 0, 100)
        : 0;
}
