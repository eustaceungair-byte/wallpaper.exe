using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using WallpaperApp.Models;

namespace WallpaperApp.Services;

public sealed class StorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<string> SupportedImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    };

    private readonly object _saveLock = new();

    public string AppDirectory { get; }
    public string WarehouseDirectory { get; } // Sibling "wallpaper" folder inside WallpaperApp
    public string CacheDirectory { get; }
    public string LibraryFilePath { get; }

    public StorageService()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        AppDirectory = baseDir;

        // Place wallpaper folder right beside app\ inside WallpaperApp\wallpaper\
        string? parentDir = Directory.GetParent(baseDir)?.FullName;
        if (!string.IsNullOrEmpty(parentDir) &&
            string.Equals(Path.GetFileName(baseDir), "app", StringComparison.OrdinalIgnoreCase))
        {
            WarehouseDirectory = Path.Combine(parentDir, "wallpaper");
        }
        else
        {
            WarehouseDirectory = Path.Combine(baseDir, "wallpaper");
        }

        CacheDirectory = Path.Combine(AppDirectory, "cache");
        LibraryFilePath = Path.Combine(AppDirectory, "library.json");

        Directory.CreateDirectory(AppDirectory);
        Directory.CreateDirectory(WarehouseDirectory);
        Directory.CreateDirectory(CacheDirectory);
    }

    public LibraryData Load()
    {
        LibraryData data;
        if (File.Exists(LibraryFilePath))
        {
            try
            {
                string json = File.ReadAllText(LibraryFilePath);
                data = JsonSerializer.Deserialize<LibraryData>(json, JsonOptions) ?? new LibraryData();
            }
            catch
            {
                data = new LibraryData();
            }
        }
        else
        {
            data = new LibraryData();
        }

        data.Settings ??= new AppSettings();
        data.Folders ??= new List<WallpaperFolder>();
        data.Wallpapers ??= new List<WallpaperItem>();

        SyncWithDisk(data);
        return data;
    }

    public void SyncWithDisk(LibraryData data)
    {
        // 1. Validate existing folders on disk
        data.Folders.RemoveAll(f =>
        {
            if (string.IsNullOrWhiteSpace(f.RelativePath))
                f.RelativePath = SanitizeFolderName(f.Name);
            string full = Path.Combine(WarehouseDirectory, f.RelativePath);
            return !Directory.Exists(full);
        });

        // 2. Discover any manually added top-level folders in wallpaper\
        foreach (string dir in Directory.GetDirectories(WarehouseDirectory))
        {
            string dirName = Path.GetFileName(dir);
            if (!data.Folders.Any(f => string.Equals(f.RelativePath, dirName, StringComparison.OrdinalIgnoreCase)))
            {
                data.Folders.Add(new WallpaperFolder
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = dirName,
                    RelativePath = dirName,
                    CreatedAt = Directory.GetCreationTime(dir)
                });
            }
        }

        // 3. Resolve & prune missing wallpaper files
        foreach (var item in data.Wallpapers)
        {
            if (string.IsNullOrWhiteSpace(item.RelativePath))
            {
                var folder = data.Folders.FirstOrDefault(f => f.Id == item.FolderId);
                item.RelativePath = folder != null
                    ? Path.Combine(folder.RelativePath, item.FileName)
                    : item.FileName;
            }
            item.FullPath = Path.Combine(WarehouseDirectory, item.RelativePath);
        }
        data.Wallpapers.RemoveAll(w => !File.Exists(w.FullPath));

        // 4. Discover any manually dropped images in root wallpaper\ AND inside folders
        var knownPaths = data.Wallpapers.Select(w => w.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        void ScanDirectoryForImages(string dirPath, string? folderId, string relativePrefix)
        {
            if (!Directory.Exists(dirPath)) return;
            foreach (string file in Directory.GetFiles(dirPath))
            {
                if (!SupportedImageExts.Contains(Path.GetExtension(file))) continue;
                if (knownPaths.Contains(file)) continue;

                try
                {
                    var fi = new FileInfo(file);
                    var (w, h) = WindowsWallpaperService.InspectImageFile(file);
                    data.Wallpapers.Add(new WallpaperItem
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        FileName = fi.Name,
                        Title = Path.GetFileNameWithoutExtension(fi.Name),
                        FolderId = folderId,
                        RelativePath = string.IsNullOrEmpty(relativePrefix) ? fi.Name : Path.Combine(relativePrefix, fi.Name),
                        FullPath = file,
                        PageUrl = "Local",
                        SourceUrl = file,
                        Width = w,
                        Height = h,
                        FileSizeBytes = fi.Length,
                        ContentHash = ComputeSha256File(file),
                        DownloadedAt = fi.CreationTime
                    });
                    knownPaths.Add(file);
                }
                catch { }
            }
        }

        // Scan root wallpaper\ folder (loose images alongside folders)
        ScanDirectoryForImages(WarehouseDirectory, folderId: null, relativePrefix: string.Empty);

        // Scan each subfolder
        foreach (var folder in data.Folders)
        {
            ScanDirectoryForImages(Path.Combine(WarehouseDirectory, folder.RelativePath), folder.Id, folder.RelativePath);
        }
    }

    public void Save(LibraryData data)
    {
        lock (_saveLock)
        {
            string json = JsonSerializer.Serialize(data, JsonOptions);
            string tmp = LibraryFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, LibraryFilePath, overwrite: true);
        }
    }

    public string EnsureFolderDirectory(WallpaperFolder folder)
    {
        if (string.IsNullOrWhiteSpace(folder.RelativePath))
        {
            folder.RelativePath = AllocateUniqueFolderName(folder.Name);
        }
        string full = Path.Combine(WarehouseDirectory, folder.RelativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    public string AllocateUniqueFolderName(string rawName)
    {
        string clean = SanitizeFolderName(rawName);
        string candidate = clean;
        int i = 1;
        while (Directory.Exists(Path.Combine(WarehouseDirectory, candidate)))
        {
            candidate = $"{clean} ({i++})";
        }
        return candidate;
    }

    public string AllocateUniqueFilePath(WallpaperFolder folder, string desiredBaseName, string extension)
    {
        string folderDir = EnsureFolderDirectory(folder);
        string cleanBase = SanitizeFileName(desiredBaseName);
        string ext = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        string candidate = Path.Combine(folderDir, cleanBase + ext);
        int counter = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folderDir, $"{cleanBase}_{counter}{ext}");
            counter++;
        }
        return candidate;
    }

    public bool TryRenameFolder(WallpaperFolder folder, string newName, List<WallpaperItem> items, out string? error)
    {
        error = null;
        string clean = SanitizeFolderName(newName);
        string oldDir = Path.Combine(WarehouseDirectory, folder.RelativePath);
        string newRel = clean;
        string newDir = Path.Combine(WarehouseDirectory, newRel);

        if (string.Equals(folder.RelativePath, newRel, StringComparison.OrdinalIgnoreCase))
        {
            folder.Name = newName.Trim();
            return true;
        }

        if (Directory.Exists(newDir))
        {
            error = $"A folder named \"{clean}\" already exists.";
            return false;
        }

        try
        {
            if (Directory.Exists(oldDir))
            {
                Directory.Move(oldDir, newDir);
            }
            else
            {
                Directory.CreateDirectory(newDir);
            }
            folder.Name = clean;
            folder.RelativePath = newRel;

            foreach (var item in items.Where(w => w.FolderId == folder.Id))
            {
                item.RelativePath = Path.Combine(newRel, item.FileName);
                item.FullPath = Path.Combine(WarehouseDirectory, item.RelativePath);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool TryRenameWallpaper(WallpaperItem item, string newTitleOrName, out string? error)
    {
        error = null;
        string ext = Path.GetExtension(item.FileName);
        string rawBase = Path.GetFileNameWithoutExtension(newTitleOrName.Trim());
        string cleanBase = SanitizeFileName(rawBase);
        string newFileName = cleanBase + ext;

        if (string.Equals(item.FileName, newFileName, StringComparison.OrdinalIgnoreCase))
        {
            item.Title = cleanBase;
            return true;
        }

        string? dir = Path.GetDirectoryName(item.FullPath);
        if (string.IsNullOrEmpty(dir)) return false;

        string newFullPath = Path.Combine(dir, newFileName);
        if (File.Exists(newFullPath))
        {
            error = $"A file named \"{newFileName}\" already exists in this folder.";
            return false;
        }

        try
        {
            File.Move(item.FullPath, newFullPath);
            item.FileName = newFileName;
            item.Title = cleanBase;
            item.FullPath = newFullPath;
            item.RelativePath = Path.GetRelativePath(WarehouseDirectory, newFullPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void DeleteFolderOnDisk(WallpaperFolder folder)
    {
        try
        {
            string full = Path.Combine(WarehouseDirectory, folder.RelativePath);
            if (Directory.Exists(full))
            {
                Directory.Delete(full, recursive: true);
            }
        }
        catch { }
    }

    public void DeleteWallpaperFile(WallpaperItem item)
    {
        try
        {
            if (!string.IsNullOrEmpty(item.FullPath) && File.Exists(item.FullPath))
            {
                File.Delete(item.FullPath);
            }
        }
        catch { }
    }

    public static string ComputeSha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string ComputeSha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    public static string SanitizeFolderName(string rawName)
    {
        string invalid = new string(Path.GetInvalidFileNameChars());
        string cleaned = new string(rawName.Where(c => !invalid.Contains(c)).ToArray()).Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = $"collection_{DateTime.Now:yyyyMMdd_HHmmss}";
        if (cleaned.Length > 60) cleaned = cleaned[..60];
        return cleaned;
    }

    public static string SanitizeFileName(string rawName, string fallbackPrefix = "wallpaper")
    {
        string invalid = new string(Path.GetInvalidFileNameChars());
        string cleaned = new string(rawName.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = $"{fallbackPrefix}_{DateTime.Now:yyyyMMdd_HHmmss}";
        if (cleaned.Length > 80) cleaned = cleaned[..80];
        return cleaned;
    }

    public static string SuggestFolderNameFromUrl(string urlText)
    {
        string trimmed = urlText.Trim();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            string host = uri.Host;
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
            return SanitizeFolderName(host);
        }
        return string.Empty;
    }
}
