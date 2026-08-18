using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Policies;
using QQPlayer.Data;
using QQPlayer.Data.Entities;

namespace QQPlayer.Core.Services;

/// <summary>
/// Media library: folder management, directory scanning, live file watching
/// and the query surface for the UI. Business rules (whitelist, title cleaning,
/// resume policy) live in <see cref="QQPlayer.Core.Policies"/>.
/// </summary>
public sealed class MediaLibraryService : IAsyncDisposable
{
    private readonly Func<QplayerDbContext> _dbFactory;
    private readonly IMediaProbe? _probe;
    private readonly IThumbnailExtractor? _extractor;
    private readonly ThumbnailService _thumbnails;
    private readonly ILogger? _logger;
    private readonly Dictionary<int, FileSystemWatcher> _watchers = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _changedCts;
    private volatile bool _thumbsRunning;

    /// <summary>Raised when the library content changed (scan or watcher event).</summary>
    public event EventHandler? LibraryChanged;

    /// <summary>Progress of a scan: (processedCount, totalCount, currentFilePath).</summary>
    public event Action<int, int, string>? ScanProgress;

    public MediaLibraryService(Func<QplayerDbContext> dbFactory, ThumbnailService thumbnails,
        IMediaProbe? probe = null, IThumbnailExtractor? extractor = null, ILogger? logger = null)
    {
        _dbFactory = dbFactory;
        _thumbnails = thumbnails;
        _probe = probe;
        _extractor = extractor;
        _logger = logger;
    }

    // ---------- Libraries ----------

    public async Task<List<Library>> GetLibrariesAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.Libraries.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
    }

    /// <summary>Returns summary metrics and continue-watching rows grouped for each library.</summary>
    public async Task<List<LibrarySummary>> GetLibrarySummariesWithContinueWatchingAsync(int continueWatchingTake = 12, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var libraries = await db.Libraries.AsNoTracking().Include(l => l.Folders).OrderBy(l => l.Id).ToListAsync(ct);
        var result = new List<LibrarySummary>();

        foreach (var lib in libraries)
        {
            var mediaCount = await db.MediaFiles.CountAsync(m => m.LibraryId == lib.Id, ct);
            var folderCount = lib.Folders?.Count ?? 0;
            var totalDuration = await db.MediaFiles
                .Where(m => m.LibraryId == lib.Id && m.Duration != null)
                .SumAsync(m => m.Duration!.Value, ct);

            var cwRows = await db.MediaFiles.AsNoTracking()
                .Include(x => x.History)
                .Include(x => x.Thumbnail)
                .Where(x => x.LibraryId == lib.Id && x.History != null && !x.History.Completed)
                .OrderByDescending(x => x.History!.LastPlayedAt)
                .Take(continueWatchingTake * 2)
                .ToListAsync(ct);

            var cwItems = cwRows
                .Where(m => ResumePolicy.GetResumePoint(m.History!.Position, m.History.Duration, m.History.Completed) is not null)
                .Take(continueWatchingTake)
                .Select(ToItem)
                .ToList();

            result.Add(new LibrarySummary(lib.Id, lib.Name, mediaCount, folderCount, totalDuration, cwItems));
        }

        return result;
    }

    public async Task<Library?> AddLibraryAsync(string name, CancellationToken ct = default)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        await using var db = _dbFactory();
        if (await db.Libraries.AnyAsync(x => x.Name == trimmed, ct)) return null;
        var library = new Library { Name = trimmed, CreatedAt = DateTime.Now };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);
        return library;
    }

    public async Task RenameLibraryAsync(int id, string name, CancellationToken ct = default)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        await using var db = _dbFactory();
        var library = await db.Libraries.FindAsync(new object?[] { id }, ct);
        if (library is null) return;
        library.Name = trimmed;
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveLibraryAsync(int id, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var library = await db.Libraries.Include(x => x.Folders).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (library is null) return;
        foreach (var folder in library.Folders) StopWatcher(folder.Id);

        var media = await db.MediaFiles.Where(x => x.LibraryId == id).ToListAsync(ct);
        db.MediaFiles.RemoveRange(media);
        db.Libraries.Remove(library);
        await db.SaveChangesAsync(ct);
        NotifyLibraryChanged();
    }

    // ---------- Folders ----------

    public async Task<List<LibraryFolder>> GetFoldersAsync(int libraryId, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.LibraryFolders.AsNoTracking().Where(x => x.LibraryId == libraryId).ToListAsync(ct);
    }

    /// <summary>All folders across all libraries (for the settings page).</summary>
    public async Task<List<LibraryFolder>> GetAllFoldersAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.LibraryFolders.AsNoTracking()
            .Include(x => x.Library)
            .OrderBy(x => x.Library.Name)
            .ThenBy(x => x.Path)
            .ToListAsync(ct);
    }

    public async Task<LibraryFolder?> AddFolderAsync(int libraryId, string path, bool recursive = true, CancellationToken ct = default)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!Directory.Exists(full)) return null;

        await using var db = _dbFactory();
        var existing = await db.LibraryFolders.FirstOrDefaultAsync(x => x.Path == full, ct);
        if (existing is not null) return existing;

        var folder = new LibraryFolder { LibraryId = libraryId, Path = full, Recursive = recursive, IsActive = true, AddedAt = DateTime.Now };
        db.LibraryFolders.Add(folder);
        await db.SaveChangesAsync(ct);

        await StartWatcherAsync(folder, ct);
        _logger?.LogInformation("Library folder added: {Path}", full);
        return folder;
    }

    public async Task RemoveFolderAsync(int id, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var folder = await db.LibraryFolders.FindAsync(new object?[] { id }, ct);
        if (folder is null) return;

        var prefix = folder.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        var media = await db.MediaFiles
            .Where(x => x.LibraryId == folder.LibraryId && (x.Path.StartsWith(prefix) || x.Path == folder.Path))
            .ToListAsync(ct);
        db.MediaFiles.RemoveRange(media);
        db.LibraryFolders.Remove(folder);
        await db.SaveChangesAsync(ct);

        StopWatcher(id);
        _logger?.LogInformation("Library folder removed: {Path}", folder.Path);
        NotifyLibraryChanged();
    }

    public async Task SetFolderActiveAsync(int id, bool active, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var folder = await db.LibraryFolders.FindAsync(new object?[] { id }, ct);
        if (folder is null) return;
        folder.IsActive = active;
        await db.SaveChangesAsync(ct);

        if (active) await StartWatcherAsync(folder, ct);
        else StopWatcher(id);
    }

    public async Task SetFolderRecursiveAsync(int id, bool recursive, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var folder = await db.LibraryFolders.FindAsync(new object?[] { id }, ct);
        if (folder is null) return;
        folder.Recursive = recursive;
        await db.SaveChangesAsync(ct);

        StopWatcher(id);
        if (folder.IsActive) await StartWatcherAsync(folder, ct);
    }

    // ---------- Hidden folders ----------

    public async Task<List<HiddenFolder>> GetHiddenFoldersAsync(int libraryId = 0, CancellationToken ct = default)
    {
        try
        {
            await using var db = _dbFactory();
            var query = db.HiddenFolders.AsNoTracking().AsQueryable();
            if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);
            return await query.OrderBy(x => x.Path).ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to read hidden folders");
            return new List<HiddenFolder>();
        }
    }

    public async Task<HashSet<string>> GetHiddenPathsAsync(int libraryId, CancellationToken ct = default)
    {
        var rows = await GetHiddenFoldersAsync(libraryId, ct);
        return rows.Select(x => x.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task HideFolderAsync(int libraryId, string path, CancellationToken ct = default)
    {
        var full = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(full)) return;
        await using var db = _dbFactory();
        var exists = await db.HiddenFolders.AnyAsync(x => x.LibraryId == libraryId && x.Path == full, ct);
        if (exists) return;
        db.HiddenFolders.Add(new HiddenFolder { LibraryId = libraryId, Path = full, HiddenAt = DateTime.Now });
        await db.SaveChangesAsync(ct);
        NotifyLibraryChanged();
    }

    public async Task UnhideFolderAsync(int libraryId, string path, CancellationToken ct = default)
    {
        var full = NormalizeDirectory(path);
        await using var db = _dbFactory();
        var rows = await db.HiddenFolders
            .Where(x => x.LibraryId == libraryId && x.Path == full)
            .ToListAsync(ct);
        if (rows.Count == 0) return;
        db.HiddenFolders.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        NotifyLibraryChanged();
    }

    public async Task RemoveDirectoryFromLibraryAsync(int libraryId, string path, CancellationToken ct = default)
    {
        var full = NormalizeDirectory(path);
        await using var db = _dbFactory();

        var root = await db.LibraryFolders.FirstOrDefaultAsync(x => x.LibraryId == libraryId && x.Path == full, ct);
        if (root is not null)
        {
            await RemoveFolderAsync(root.Id, ct);
            return;
        }

        var prefix = full.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        var media = await db.MediaFiles
            .Where(x => x.LibraryId == libraryId && (x.Path.StartsWith(prefix) || x.Directory == full))
            .ToListAsync(ct);
        if (media.Count > 0) db.MediaFiles.RemoveRange(media);

        if (!await db.HiddenFolders.AnyAsync(x => x.LibraryId == libraryId && x.Path == full, ct))
            db.HiddenFolders.Add(new HiddenFolder { LibraryId = libraryId, Path = full, HiddenAt = DateTime.Now });

        await db.SaveChangesAsync(ct);
        NotifyLibraryChanged();
    }

    public static bool IsHiddenPath(string path, IReadOnlyCollection<string> hidden)
    {
        if (hidden.Count == 0 || string.IsNullOrEmpty(path)) return false;
        foreach (var h in hidden)
        {
            if (string.IsNullOrWhiteSpace(h)) continue;
            if (path.Equals(h, StringComparison.OrdinalIgnoreCase)) return true;
            var prefix = h.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
            if (prefix.Length <= 1) continue;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // ---------- Favorite folders (收藏夹) ----------

    public async Task<List<FavoriteFolder>> GetFavoriteFoldersAsync(int libraryId = 0, CancellationToken ct = default)
    {
        try
        {
            await using var db = _dbFactory();
            var query = db.FavoriteFolders.AsNoTracking().AsQueryable();
            if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);
            return await query.OrderByDescending(x => x.FavoritedAt).ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to read favorite folders");
            return new List<FavoriteFolder>();
        }
    }

    public async Task<HashSet<string>> GetFavoritePathsAsync(int libraryId = 0, CancellationToken ct = default)
    {
        var rows = await GetFavoriteFoldersAsync(libraryId, ct);
        return rows.Select(x => x.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<bool> IsFavoriteFolderAsync(int libraryId, string path, CancellationToken ct = default)
    {
        var full = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(full)) return false;
        try
        {
            await using var db = _dbFactory();
            var query = db.FavoriteFolders.AsNoTracking().AsQueryable();
            if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);
            return await query.AnyAsync(x => x.Path == full, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to check favorite status for {Path}", path);
            return false;
        }
    }

    public async Task<bool> ToggleFavoriteFolderAsync(int libraryId, string path, string name = "", CancellationToken ct = default)
    {
        var full = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(full)) return false;
        await using var db = _dbFactory();

        var existing = await db.FavoriteFolders.FirstOrDefaultAsync(
            x => (libraryId == 0 || x.LibraryId == libraryId) && x.Path == full, ct);

        if (existing is not null)
        {
            db.FavoriteFolders.Remove(existing);
            await db.SaveChangesAsync(ct);
            NotifyLibraryChanged();
            return false; // Removed
        }
        else
        {
            if (string.IsNullOrWhiteSpace(name))
                name = System.IO.Path.GetFileName(full.TrimEnd('\\', '/'));

            db.FavoriteFolders.Add(new FavoriteFolder
            {
                LibraryId = libraryId,
                Path = full,
                Name = string.IsNullOrWhiteSpace(name) ? full : name,
                FavoritedAt = DateTime.Now
            });
            await db.SaveChangesAsync(ct);
            NotifyLibraryChanged();
            return true; // Added
        }
    }

    public async Task<List<FavoriteFolderSummary>> GetFavoriteFolderSummariesAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = _dbFactory();
            var favorites = await db.FavoriteFolders.AsNoTracking().OrderByDescending(x => x.FavoritedAt).ToListAsync(ct);
            if (favorites.Count == 0) return new List<FavoriteFolderSummary>();

            var libraries = await db.Libraries.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, ct);
            var results = new List<FavoriteFolderSummary>();

            foreach (var fav in favorites)
            {
                var libName = libraries.TryGetValue(fav.LibraryId, out var ln) ? ln : "本地媒体库";
                var prefix = fav.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
                var count = await db.MediaFiles.CountAsync(m => m.Path.StartsWith(prefix) || m.Directory == fav.Path, ct);

                results.Add(new FavoriteFolderSummary(
                    fav.Id,
                    fav.LibraryId,
                    libName,
                    fav.Path,
                    string.IsNullOrWhiteSpace(fav.Name) ? System.IO.Path.GetFileName(fav.Path.TrimEnd('\\', '/')) : fav.Name,
                    count,
                    fav.FavoritedAt));
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to load favorite folder summaries");
            return new List<FavoriteFolderSummary>();
        }
    }

    public async Task<List<FavoriteFolderDetail>> GetFavoriteFolderDetailsAsync(CancellationToken ct = default)
    {
        try
        {
            var summaries = await GetFavoriteFolderSummariesAsync(ct);
            var results = new List<FavoriteFolderDetail>();

            foreach (var fav in summaries)
            {
                var items = await GetLibraryItemsInDirectoryAsync(fav.Path, fav.LibraryId, ct);
                results.Add(new FavoriteFolderDetail(
                    fav.Id,
                    fav.LibraryId,
                    fav.LibraryName,
                    fav.Path,
                    fav.Name,
                    fav.MediaCount,
                    fav.FavoritedAt,
                    items));
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to load favorite folder details");
            return new List<FavoriteFolderDetail>();
        }
    }

    // ---------- Queries ----------

    /// <summary>All library rows merged with history progress and thumbnail paths.</summary>
    public Task<List<LibraryItem>> GetLibraryItemsAsync(CancellationToken ct = default) =>
        GetLibraryItemsAsync(libraryId: 0, ct);

    public async Task<List<LibraryItem>> GetLibraryItemsAsync(int libraryId, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var query = db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .AsQueryable();
        if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);

        var rows = await query.OrderBy(x => x.FileName).ToListAsync(ct);
        return rows.Select(ToItem).ToList();
    }

    /// <summary>Library rows directly inside one directory (no recursion).</summary>
    public async Task<List<LibraryItem>> GetLibraryItemsInDirectoryAsync(string directoryPath, int libraryId = 0, CancellationToken ct = default)
    {
        var dir = NormalizeDirectory(directoryPath);
        await using var db = _dbFactory();
        var query = db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .Where(x => x.Directory == dir);
        if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);

        var rows = await query.ToListAsync(ct);
        if (rows.Count == 0)
        {
            var lower = dir.ToLowerInvariant();
            query = db.MediaFiles.AsNoTracking()
                .Include(x => x.History)
                .Include(x => x.Thumbnail)
                .Where(x => x.Directory.ToLower() == lower);
            if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);
            rows = await query.ToListAsync(ct);
        }

        return rows.Select(ToItem).ToList();
    }

    public async Task<List<LibraryItem>> SearchAsync(int libraryId, string query, CancellationToken ct = default)
    {
        var q = query.Trim();
        if (q.Length == 0) return new List<LibraryItem>();

        await using var db = _dbFactory();
        var rows = await db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .Where(x => x.LibraryId == libraryId && (x.FileName.Contains(q) || x.Path.Contains(q)))
            .OrderBy(x => x.FileName)
            .Take(200)
            .ToListAsync(ct);
        return rows.Select(ToItem).ToList();
    }

    public async Task<List<LibraryItem>> GetContinueWatchingAsync(int libraryId, int take = 16, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var rows = await db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .Where(x => x.LibraryId == libraryId && x.History != null && !x.History.Completed)
            .OrderByDescending(x => x.History!.LastPlayedAt)
            .Take(take * 2)
            .ToListAsync(ct);

        return rows
            .Where(m => ResumePolicy.GetResumePoint(m.History!.Position, m.History.Duration, m.History.Completed) is not null)
            .Take(take)
            .Select(ToItem)
            .ToList();
    }

    public async Task<MediaFile?> GetMediaAsync(int id, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    }

    public async Task<MediaFile?> GetMediaByPathAsync(string path, CancellationToken ct = default)
    {
        var full = System.IO.Path.GetFullPath(path);
        await using var db = _dbFactory();
        var media = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Path == full, ct);
        if (media is not null) return media;
        var lower = full.ToLowerInvariant();
        return await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Path.ToLower() == lower, ct);
    }

    /// <summary>Previous/next file in the same directory, ordered naturally by file name.</summary>
    public async Task<MediaFile?> GetAdjacentAsync(int mediaId, int delta, CancellationToken ct = default)
    {
        if (mediaId <= 0) return null;
        var current = await GetMediaAsync(mediaId, ct);
        if (current is not null)
        {
            var adjacent = await GetAdjacentMediaAsync(current, delta, ct);
            if (adjacent is not null) return adjacent;
        }

        // Fallback to database query if disk enumeration didn't find adjacent
        await using var db = _dbFactory();
        var dbCurrent = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == mediaId, ct);
        if (dbCurrent is null) return null;

        var siblings = await db.MediaFiles.AsNoTracking()
            .Where(x => x.LibraryId == dbCurrent.LibraryId && x.Directory == dbCurrent.Directory)
            .ToListAsync(ct);
        siblings.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.FileName, b.FileName));

        var idx = siblings.FindIndex(x => x.Id == mediaId);
        var next = idx + delta;
        if (idx < 0 || next < 0 || next >= siblings.Count) return null;
        return siblings[next];
    }

    /// <summary>Previous/next file in the same directory, ordered naturally by file name.</summary>
    public async Task<MediaFile?> GetAdjacentMediaAsync(MediaFile currentMedia, int delta, CancellationToken ct = default)
    {
        if (currentMedia is null || string.IsNullOrWhiteSpace(currentMedia.Path)) return null;
        return await GetAdjacentByPathAsync(currentMedia.Path, delta, ct);
    }

    /// <summary>Previous/next supported media file in the same physical directory, ordered naturally by file name.</summary>
    public async Task<MediaFile?> GetAdjacentByPathAsync(string currentFilePath, int delta, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(currentFilePath)) return null;

        try
        {
            var fullPath = Path.GetFullPath(currentFilePath);
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            var files = Directory.EnumerateFiles(directory)
                .Where(MediaFilePolicy.IsSupportedFile)
                .OrderBy(f => Path.GetFileName(f), NaturalStringComparer.Instance)
                .ToList();

            if (files.Count <= 1) return null;

            var idx = files.FindIndex(f => string.Equals(f, fullPath, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                var fileName = Path.GetFileName(fullPath);
                idx = files.FindIndex(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
            }

            var targetIdx = idx + delta;
            if (idx < 0 || targetIdx < 0 || targetIdx >= files.Count) return null;

            var targetPath = files[targetIdx];
            var media = await GetMediaByPathAsync(targetPath, ct);
            if (media is not null) return media;

            return new MediaFile
            {
                Id = 0,
                Path = targetPath,
                FileName = Path.GetFileName(targetPath),
                Ext = Path.GetExtension(targetPath)
            };
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to resolve adjacent media for {Path}", currentFilePath);
            return null;
        }
    }

    private static LibraryItem ToItem(MediaFile m)
    {
        var fraction = m.History is null
            ? 0
            : ResumePolicy.GetProgressFraction(m.History.Position, m.History.Duration);
        var thumbPath = m.Thumbnail is not null && File.Exists(m.Thumbnail.Path) ? m.Thumbnail.Path : null;
        return new LibraryItem(
            m.Id, m.Path, m.FileName, TitleCleaner.Clean(m.FileName), m.Ext,
            m.Duration, m.Width, m.Height, fraction, m.History?.Completed ?? false, thumbPath);
    }

    private static string NormalizeDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return string.Empty;
        try
        {
            return System.IO.Path.GetFullPath(directoryPath).TrimEnd('\\', '/');
        }
        catch
        {
            return directoryPath.TrimEnd('\\', '/');
        }
    }

    // ---------- Scanning ----------

    /// <summary>Full rescan of every active library folder (probe + thumbnail pass).</summary>
    public async Task RescanLibraryAsync(CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory();
            var folders = await db.LibraryFolders.AsNoTracking().ToListAsync(ct);
            foreach (var folder in folders.Where(f => f.IsActive))
            {
                await ScanFolderInternalAsync(folder, ct);
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>Rescan a single folder (used after watcher events / settings changes).</summary>
    public async Task RescanFolderAsync(int libraryFolderId, CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory();
            var folder = await db.LibraryFolders.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == libraryFolderId, ct);
            if (folder is null || !folder.IsActive) return;
            await ScanFolderInternalAsync(folder, ct);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task ScanFolderInternalAsync(LibraryFolder folder, CancellationToken ct)
    {
        var files = EnumerateMediaFiles(folder.Path, folder.Recursive).ToList();
        var prefix = folder.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;

        await using var db = _dbFactory();
        var existing = await db.MediaFiles
            .Where(x => x.LibraryId == folder.LibraryId && (x.Path.StartsWith(prefix) || x.Path == folder.Path))
            .ToListAsync(ct);
        var byPath = existing.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);

        var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = 0;
        var dirty = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            onDisk.Add(file);
            ScanProgress?.Invoke(done, files.Count, file);

            if (!TryReadFileInfo(file, out var fi))
            {
                done++;
                continue;
            }

            if (byPath.TryGetValue(file, out var media))
            {
                if (media.ModifiedAt is { } mod && Math.Abs((mod - fi.LastWriteTimeUtc).TotalSeconds) < 2 &&
                    media.Size == fi.Length && media.Duration is not null)
                {
                    if (media.LibraryId != folder.LibraryId || string.IsNullOrEmpty(media.Directory))
                    {
                        media.LibraryId = folder.LibraryId;
                        media.Directory = ParentDirectory(file);
                        dirty++;
                    }
                    done++;
                    continue;
                }
                media.FileName = fi.Name;
                media.Ext = fi.Extension;
                media.Size = fi.Length;
            }
            else
            {
                media = new MediaFile
                {
                    Path = file,
                    FileName = fi.Name,
                    Ext = fi.Extension,
                    Size = fi.Length,
                    AddedAt = DateTime.Now
                };
                db.MediaFiles.Add(media);
                byPath[file] = media;
            }

            media.ModifiedAt = fi.LastWriteTimeUtc;
            media.LibraryId = folder.LibraryId;
            media.Directory = ParentDirectory(file);

            if (media.Duration is null)
            {
                if (string.Equals(media.Ext, ".swf", StringComparison.OrdinalIgnoreCase))
                {
                    var swf = SwfProbe.Probe(file, _logger);
                    if (swf is not null)
                    {
                        media.Duration = swf.Duration;
                        media.Width = swf.Width;
                        media.Height = swf.Height;
                        media.VideoCodec = swf.VideoCodec;
                        media.AudioCodec = swf.AudioCodec;
                    }
                }
                else if (_probe is not null)
                {
                    var probe = await _probe.ProbeAsync(file, ct);
                    if (probe is not null)
                    {
                        media.Duration = probe.Duration;
                        media.Width = probe.Width;
                        media.Height = probe.Height;
                        media.VideoCodec = probe.VideoCodec;
                        media.AudioCodec = probe.AudioCodec;
                    }
                }
            }

            dirty++;
            if (dirty >= 40)
            {
                await db.SaveChangesAsync(ct);
                dirty = 0;
            }
            done++;
        }

        var removed = existing.Where(m => !onDisk.Contains(m.Path)).ToList();
        if (removed.Count > 0) db.MediaFiles.RemoveRange(removed);
        if (dirty > 0 || removed.Count > 0) await db.SaveChangesAsync(ct);

        ScanProgress?.Invoke(done, files.Count, string.Empty);
        NotifyLibraryChanged();
        _logger?.LogInformation("Scanned {Folder}: {Count} files", folder.Path, files.Count);
        StartBackgroundThumbnailGeneration();
    }

    /// <summary>Starts (or continues) background thumbnail generation for files missing one.</summary>
    public void StartBackgroundThumbnailGeneration()
    {
        if (_extractor is null) return;
        if (_thumbsRunning) return;
        _thumbsRunning = true;
        _thumbCts = new CancellationTokenSource();
        _ = Task.Run(() => GenerateMissingThumbnailsAsync(_thumbCts.Token));
    }

    private async Task GenerateMissingThumbnailsAsync(CancellationToken ct)
    {
        var batch = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int? id = null;
                string path = string.Empty;
                await using (var db = _dbFactory())
                {
                    var media = await db.MediaFiles
                        .Where(m => m.Thumbnail == null)
                        .OrderBy(m => m.Id)
                        .FirstOrDefaultAsync(ct);
                    if (media is null) break;
                    id = media.Id;
                    path = media.Path;
                }
                if (id is not { } mid) break;

                if (!File.Exists(path))
                {
                    await RemoveFileAsync(path, ct);
                    continue;
                }

                await _thumbnails.EnsureThumbnailAsync(mid, path, _extractor, ct);
                batch++;
                if (batch % 20 == 0) NotifyLibraryChanged();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background thumbnail generation stopped");
        }
        finally
        {
            _thumbsRunning = false;
            NotifyLibraryChanged();
        }
    }

    /// <summary>Enumerates supported media files, skipping hidden/system entries and inaccessible folders.</summary>
    public static IEnumerable<string> EnumerateMediaFiles(string root, bool recursive)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var f in files)
            {
                var name = System.IO.Path.GetFileName(f);
                if (name.StartsWith('.') || name.StartsWith("~$")) continue;
                if (MediaFilePolicy.IsSupportedFile(f)) yield return f;
            }

            if (!recursive) yield break;

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    pending.Push(sub);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
            {
            }
        }
    }

    // ---------- Incremental file ops (watcher) ----------

    public async Task UpsertFileAsync(string path, CancellationToken ct = default) =>
        await UpsertFileAsync(path, libraryId: 0, ct);

    public async Task UpsertFileAsync(string path, int libraryId, CancellationToken ct = default)
    {
        if (!MediaFilePolicy.IsSupportedFile(path) || !File.Exists(path)) return;
        if (!TryReadFileInfo(path, out var fi)) return;

        if (libraryId == 0) libraryId = await ResolveLibraryIdAsync(path, ct);

        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.Path == path, ct);

        if (media is not null &&
            media.ModifiedAt is { } mod && Math.Abs((mod - fi.LastWriteTimeUtc).TotalSeconds) < 2 &&
            media.Size == fi.Length)
        {
            if (libraryId != 0 && media.LibraryId == 0)
            {
                media.LibraryId = libraryId;
                media.Directory = ParentDirectory(path);
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        if (media is null)
        {
            media = new MediaFile
            {
                Path = path,
                FileName = fi.Name,
                Ext = fi.Extension,
                Size = fi.Length,
                AddedAt = DateTime.Now
            };
            db.MediaFiles.Add(media);
        }
        else
        {
            media.FileName = fi.Name;
            media.Ext = fi.Extension;
            media.Size = fi.Length;
        }
        media.ModifiedAt = fi.LastWriteTimeUtc;
        media.LibraryId = libraryId;
        media.Directory = ParentDirectory(path);

        if (media.Duration is null && _probe is not null)
        {
            var probe = await _probe.ProbeAsync(path, ct);
            if (probe is not null)
            {
                media.Duration = probe.Duration;
                media.Width = probe.Width;
                media.Height = probe.Height;
                media.VideoCodec = probe.VideoCodec;
                media.AudioCodec = probe.AudioCodec;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveFileAsync(string path, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.Path == path, ct);
        if (media is null) return;
        db.MediaFiles.Remove(media);
        await db.SaveChangesAsync(ct);
    }

    public async Task RenameFileAsync(string oldPath, string newPath, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.Path == oldPath, ct);
        if (media is null)
        {
            await UpsertFileAsync(newPath, ct);
            return;
        }
        media.Path = newPath;
        media.FileName = System.IO.Path.GetFileName(newPath);
        media.Ext = System.IO.Path.GetExtension(newPath);
        media.Directory = ParentDirectory(newPath);
        media.ModifiedAt = File.Exists(newPath) ? File.GetLastWriteTimeUtc(newPath) : media.ModifiedAt;
        await db.SaveChangesAsync(ct);
    }

    // ---------- Watchers ----------

    /// <summary>Restores file watchers for every active folder (call on startup; does not rescan).</summary>
    public async Task StartWatchersAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var folders = await db.LibraryFolders.AsNoTracking().Where(f => f.IsActive).ToListAsync(ct);
        foreach (var folder in folders)
            await StartWatcherAsync(folder, ct);
    }

    private async Task StartWatcherAsync(LibraryFolder folder, CancellationToken ct = default)
    {
        if (_watchers.ContainsKey(folder.Id)) return;
        if (!Directory.Exists(folder.Path)) return;

        var watcher = new FileSystemWatcher(folder.Path)
        {
            IncludeSubdirectories = folder.Recursive,
            EnableRaisingEvents = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024
        };
        var libraryId = folder.LibraryId;
        watcher.Created += (_, e) => QueueChange(e.FullPath, token => UpsertFileAsync(e.FullPath, libraryId, token));
        watcher.Changed += (_, e) => QueueChange(e.FullPath, token => UpsertFileAsync(e.FullPath, libraryId, token));
        watcher.Deleted += (_, e) => QueueChange(e.FullPath, token => RemoveFileAsync(e.FullPath, token));
        watcher.Renamed += (_, e) => QueueChange(e.FullPath, token => RenameFileAsync(e.OldFullPath, e.FullPath, token));
        watcher.Error += (_, _) => _logger?.LogWarning("FileSystemWatcher error on {Folder}", folder.Path);

        _watchers[folder.Id] = watcher;
        await Task.CompletedTask;
    }

    private void QueueChange(string path, Func<CancellationToken, Task> action)
    {
        CancellationTokenSource cts;
        lock (_debounceLock)
        {
            if (_debounce.TryGetValue(path, out var prev))
            {
                prev.Cancel();
                prev.Dispose();
            }
            cts = new CancellationTokenSource();
            _debounce[path] = cts;
        }

        _ = HandleChangeAsync(path, action, cts);
    }

    private async Task HandleChangeAsync(string path, Func<CancellationToken, Task> action, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(500, cts.Token);
            await action(cts.Token);
            NotifyLibraryChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Library watcher handler failed");
        }
        finally
        {
            lock (_debounceLock)
            {
                if (_debounce.TryGetValue(path, out var cur) && ReferenceEquals(cur, cts))
                    _debounce.Remove(path);
            }
            cts.Dispose();
        }
    }

    private void StopWatcher(int id)
    {
        if (_watchers.TryGetValue(id, out var watcher))
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            _watchers.Remove(id);
        }
    }

    private void NotifyLibraryChanged()
    {
        _changedCts?.Cancel();
        var cts = new CancellationTokenSource();
        _changedCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, cts.Token);
                LibraryChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private async Task<int> ResolveLibraryIdAsync(string path, CancellationToken ct)
    {
        await using var db = _dbFactory();
        var folders = await db.LibraryFolders.AsNoTracking().ToListAsync(ct);
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch { full = path; }

        LibraryFolder? best = null;
        foreach (var folder in folders)
        {
            var root = folder.Path.TrimEnd('\\', '/');
            if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (best is null || folder.Path.Length > best.Path.Length) best = folder;
        }
        return best?.LibraryId ?? 0;
    }

    private static string ParentDirectory(string path)
    {
        try
        {
            return System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? string.Empty;
        }
        catch
        {
            return System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        }
    }

    private static bool TryReadFileInfo(string path, out FileInfo info)
    {
        try
        {
            info = new FileInfo(path);
            return info.Exists;
        }
        catch
        {
            info = null!;
            return false;
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _thumbCts?.Cancel();
        _changedCts?.Cancel();
        lock (_debounceLock)
        {
            foreach (var cts in _debounce.Values) cts.Cancel();
        }
        foreach (var id in _watchers.Keys.ToList()) StopWatcher(id);
        try { _scanGate.Dispose(); } catch { }
    }
}
