using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Policies;
using QQPlayer.Data;
using QQPlayer.Data.Entities;

namespace QQPlayer.Core.Services;

/// <summary>Outcome of adding a root folder to a media library.</summary>
public sealed class AddFolderResult
{
    public LibraryFolder? Folder { get; init; }
    public string? Error { get; init; }
    public bool CanAbsorbDescendants { get; init; }

    public static AddFolderResult Ok(LibraryFolder folder) => new() { Folder = folder };

    public static AddFolderResult Fail(string error, bool canAbsorb = false) =>
        new() { Error = error, CanAbsorbDescendants = canAbsorb };
}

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
    private readonly SemaphoreSlim _watcherWriteGate = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> _debounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _changedCts;
    private Task? _thumbTask;
    private int _thumbsRunning;
    private int _backgroundPaused;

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
    public async Task<List<LibrarySummary>> GetLibrarySummariesWithContinueWatchingAsync(int continueWatchingTake = 12, bool onlyVisibleOnHome = true, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var query = db.Libraries.AsNoTracking().Include(l => l.Folders).AsQueryable();
        if (onlyVisibleOnHome)
        {
            query = query.Where(l => l.ShowOnHome);
        }
        var libraries = await query.OrderBy(l => l.Id).ToListAsync(ct);
        if (libraries.Count == 0) return new List<LibrarySummary>();

        var allActiveFolders = await db.LibraryFolders.AsNoTracking().Where(f => f.IsActive).ToListAsync(ct);
        var allHidden = await db.HiddenFolders.AsNoTracking().ToListAsync(ct);
        var hiddenByLib = allHidden.GroupBy(h => h.LibraryId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase));

        var stats = await db.MediaFiles.AsNoTracking()
            .GroupBy(m => m.LibraryId)
            .Select(g => new
            {
                LibraryId = g.Key,
                Count = g.Count(),
                TotalDuration = g.Where(x => x.Duration != null).Sum(x => x.Duration!.Value)
            })
            .ToDictionaryAsync(x => x.LibraryId, ct);

        var resumeRows = continueWatchingTake <= 0
            ? new List<MediaFile>()
            : await db.MediaFiles.AsNoTracking()
                .Include(x => x.History)
                .Include(x => x.Thumbnail)
                .Where(x => x.History != null && !x.History.Completed &&
                    x.History.Position >= ResumePolicy.MinResumePositionSeconds &&
                    (x.History.Duration <= 0 ||
                     x.History.Duration - x.History.Position > ResumePolicy.EndToleranceSeconds))
                .OrderByDescending(x => x.History!.LastPlayedAt)
                .Take(Math.Max(continueWatchingTake, 1) * Math.Max(libraries.Count, 1) * 4)
                .ToListAsync(ct);

        var resumeByLibrary = resumeRows
            .GroupBy(x => x.LibraryId)
            .ToDictionary(g => g.Key, g =>
            {
                var libFolders = allActiveFolders.Where(f => f.LibraryId == g.Key).ToList();
                hiddenByLib.TryGetValue(g.Key, out var hidden);
                var valid = new List<MediaFile>();
                foreach (var r in g)
                {
                    if (FindOwner(r.Path, libFolders) is null) continue;
                    if (hidden is not null && (IsHiddenPath(r.Path, hidden) || IsHiddenPath(r.Directory, hidden))) continue;
                    valid.Add(r);
                    if (valid.Count >= continueWatchingTake) break;
                }
                return valid.Select(ToItem).ToList();
            });

        return libraries.Select(lib =>
        {
            stats.TryGetValue(lib.Id, out var stat);
            resumeByLibrary.TryGetValue(lib.Id, out var continueWatching);
            return new LibrarySummary(
                lib.Id,
                lib.Name,
                stat?.Count ?? 0,
                lib.Folders?.Count ?? 0,
                stat?.TotalDuration ?? 0,
                continueWatching ?? new List<LibraryItem>(),
                lib.ShowOnHome);
        }).ToList();
    }

    public async Task SetLibraryShowOnHomeAsync(int id, bool showOnHome, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var library = await db.Libraries.FindAsync(new object?[] { id }, ct);
        if (library is null) return;
        library.ShowOnHome = showOnHome;
        await db.SaveChangesAsync(ct);
        NotifyLibraryChanged();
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
        var mediaIds = media.Select(x => x.Id).ToArray();
        if (mediaIds.Length > 0)
        {
            var histories = await db.PlaybackHistories.Where(h => mediaIds.Contains(h.MediaId)).ToListAsync(ct);
            if (histories.Count > 0) db.PlaybackHistories.RemoveRange(histories);
        }
        db.MediaFiles.RemoveRange(media);
        db.FavoriteFolders.RemoveRange(db.FavoriteFolders.Where(x => x.LibraryId == id));
        db.HiddenFolders.RemoveRange(db.HiddenFolders.Where(x => x.LibraryId == id));
        db.Libraries.Remove(library);
        await db.SaveChangesAsync(ct);
        if (mediaIds.Length > 0)
        {
            _thumbnails.DeleteCacheFiles(mediaIds);
        }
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
        var result = await TryAddFolderAsync(libraryId, path, recursive, absorbOverlappingDescendants: false, ct);
        return result.Folder;
    }

    /// <summary>
    /// Adds a root folder. Overlapping descendant roots can be absorbed into the new
    /// parent (same or other libraries) when <paramref name="absorbOverlappingDescendants"/> is true.
    /// </summary>
    public async Task<AddFolderResult> TryAddFolderAsync(
        int libraryId, string path, bool recursive = true,
        bool absorbOverlappingDescendants = false, CancellationToken ct = default)
    {
        if (libraryId <= 0) return AddFolderResult.Fail("未选择媒体库");
        if (string.IsNullOrWhiteSpace(path)) return AddFolderResult.Fail("未选择文件夹");

        var full = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(full) || !Directory.Exists(full))
            return AddFolderResult.Fail("找不到该文件夹，或当前无法访问");

        await using var db = _dbFactory();
        var library = await db.Libraries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == libraryId, ct);
        if (library is null) return AddFolderResult.Fail("找不到目标媒体库");

        var folders = await db.LibraryFolders.AsNoTracking().ToListAsync(ct);
        var libNames = await db.Libraries.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        var existingSame = folders.FirstOrDefault(x =>
            x.LibraryId == libraryId && x.Path.Equals(full, StringComparison.OrdinalIgnoreCase));
        if (existingSame is not null) return AddFolderResult.Ok(existingSame);

        var overlapping = folders
            .Where(x => FolderScopesOverlap(x.Path, x.Recursive, full, recursive))
            .ToList();

        var samePathOther = overlapping
            .Where(x => x.Path.Equals(full, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (samePathOther.Count > 0)
        {
            var other = samePathOther[0];
            return AddFolderResult.Fail(
                $"该文件夹已在媒体库「{LibraryName(libNames, other.LibraryId)}」中。请在设置中将其迁移到「{library.Name}」。");
        }

        var ancestors = overlapping
            .Where(x => IsDescendant(full, NormalizeDirectory(x.Path)))
            .ToList();
        if (ancestors.Count > 0)
        {
            var ancestor = ancestors.OrderByDescending(x => NormalizeDirectory(x.Path).Length).First();
            return AddFolderResult.Fail(
                $"无法添加「{FolderLabel(full)}」，它位于媒体库「{LibraryName(libNames, ancestor.LibraryId)}」的「{FolderLabel(ancestor.Path)}」目录下。");
        }

        var descendants = overlapping
            .Where(x => IsDescendant(NormalizeDirectory(x.Path), full))
            .ToList();
        if (descendants.Count > 0 && !absorbOverlappingDescendants)
        {
            var lines = descendants.Select(d =>
                $"• {FolderLabel(d.Path)}（媒体库「{LibraryName(libNames, d.LibraryId)}」）");
            _logger?.LogWarning("Folder {Path} overlaps existing library folders: {Conflicts}",
                full, string.Join(", ", descendants.Select(d => d.Path)));
            return AddFolderResult.Fail(
                $"无法添加「{FolderLabel(full)}」，以下子目录已经在媒体库中：\n{string.Join("\n", lines)}\n\n继续添加会把这些子目录并入「{library.Name}」。",
                canAbsorb: true);
        }

        var folder = new LibraryFolder
        {
            LibraryId = libraryId,
            Path = full,
            Recursive = recursive,
            IsActive = true,
            AddedAt = DateTime.Now
        };
        db.LibraryFolders.Add(folder);
        await db.SaveChangesAsync(ct);

        if (descendants.Count > 0)
        {
            foreach (var child in descendants)
                StopWatcher(child.Id);

            var favorites = await db.FavoriteFolders.ToListAsync(ct);
            var hidden = await db.HiddenFolders.ToListAsync(ct);

            foreach (var child in descendants)
            {
                var tracked = await db.LibraryFolders.FirstOrDefaultAsync(x => x.Id == child.Id, ct);
                if (tracked is null) continue;

                var childNorm = NormalizeDirectory(tracked.Path);
                var prefix = childNorm.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
                var sourceLibraryId = tracked.LibraryId;

                var media = await db.MediaFiles
                    .Where(x => x.LibraryFolderId == tracked.Id ||
                                (x.LibraryId == sourceLibraryId &&
                                 (x.Path.StartsWith(prefix) || x.Directory == childNorm)))
                    .ToListAsync(ct);
                foreach (var item in media)
                {
                    item.LibraryId = libraryId;
                    item.LibraryFolderId = folder.Id;
                }

                ReassignPathRows(
                    favorites, sourceLibraryId, libraryId, childNorm, prefix,
                    x => x.LibraryId, x => x.Path,
                    (x, id) => x.LibraryId = id,
                    x => db.FavoriteFolders.Remove(x));
                ReassignPathRows(
                    hidden, sourceLibraryId, libraryId, childNorm, prefix,
                    x => x.LibraryId, x => x.Path,
                    (x, id) => x.LibraryId = id,
                    x => db.HiddenFolders.Remove(x));

                db.LibraryFolders.Remove(tracked);
            }

            await db.SaveChangesAsync(ct);
        }

        await StartWatcherAsync(folder, ct);
        _logger?.LogInformation("Library folder added: {Path} for Library {LibId}", full, libraryId);
        NotifyLibraryChanged();
        return AddFolderResult.Ok(folder);
    }

    private static string FolderLabel(string path)
    {
        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private static string LibraryName(IReadOnlyDictionary<int, string> names, int id) =>
        names.TryGetValue(id, out var name) ? name : $"#{id}";

    public async Task RemoveFolderAsync(int id, CancellationToken ct = default)
    {
        StopWatcher(id);
        await using var db = _dbFactory();
        var folder = await db.LibraryFolders.FindAsync(new object?[] { id }, ct);
        if (folder is null) return;

        var remainingFolders = await db.LibraryFolders.AsNoTracking()
            .Where(x => x.Id != id && x.IsActive)
            .ToListAsync(ct);

        var folderNorm = NormalizeDirectory(folder.Path);
        var folderPrefix = folderNorm.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;

        var media = await db.MediaFiles
            .Where(x => x.LibraryFolderId == id || (x.LibraryId == folder.LibraryId && (x.Path.StartsWith(folderPrefix) || x.Directory == folderNorm)))
            .ToListAsync(ct);

        var removed = new List<MediaFile>();
        foreach (var item in media)
        {
            var owner = FindOwner(item.Path, remainingFolders);
            if (owner is null)
            {
                removed.Add(item);
            }
            else
            {
                item.LibraryFolderId = owner.Id;
                item.LibraryId = owner.LibraryId;
            }
        }

        var removedIds = removed.Select(x => x.Id).ToArray();
        if (removed.Count > 0)
        {
            var histories = await db.PlaybackHistories.Where(h => removedIds.Contains(h.MediaId)).ToListAsync(ct);
            if (histories.Count > 0) db.PlaybackHistories.RemoveRange(histories);
            db.MediaFiles.RemoveRange(removed);
        }

        db.FavoriteFolders.RemoveRange(db.FavoriteFolders.Where(x => x.LibraryId == folder.LibraryId &&
            (x.Path == folderNorm || x.Path.StartsWith(folderPrefix))));
        db.HiddenFolders.RemoveRange(db.HiddenFolders.Where(x => x.LibraryId == folder.LibraryId &&
            (x.Path == folderNorm || x.Path.StartsWith(folderPrefix))));

        db.LibraryFolders.Remove(folder);
        await db.SaveChangesAsync(ct);

        if (removedIds.Length > 0)
        {
            _thumbnails.DeleteCacheFiles(removedIds);
        }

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

    /// <summary>
    /// Moves a library root folder to another library. Disk files stay put; media rows
    /// keep the same Id so thumbnails, playback history and continue-watching follow.
    /// </summary>
    /// <returns>Null on success; otherwise a user-facing error message.</returns>
    public async Task<string?> MoveRootFolderToLibraryAsync(int folderId, int targetLibraryId, CancellationToken ct = default)
    {
        if (folderId <= 0 || targetLibraryId <= 0) return "参数无效";

        await using var db = _dbFactory();
        var folder = await db.LibraryFolders.FirstOrDefaultAsync(x => x.Id == folderId, ct);
        if (folder is null) return "找不到要迁移的根目录";
        if (folder.LibraryId == targetLibraryId) return "该文件夹已在目标媒体库中";

        var targetExists = await db.Libraries.AsNoTracking().AnyAsync(x => x.Id == targetLibraryId, ct);
        if (!targetExists) return "找不到目标媒体库";

        var others = await db.LibraryFolders.AsNoTracking().Where(x => x.Id != folderId).ToListAsync(ct);
        if (others.Any(x => x.LibraryId == targetLibraryId &&
                            x.Path.Equals(folder.Path, StringComparison.OrdinalIgnoreCase)))
            return "目标媒体库已包含相同路径的文件夹";
        if (others.Any(x => x.LibraryId != targetLibraryId &&
                            FolderScopesOverlap(x.Path, x.Recursive, folder.Path, folder.Recursive)))
            return "该文件夹与其他媒体库的目录重叠，无法迁移";

        var sourceLibraryId = folder.LibraryId;
        var folderNorm = NormalizeDirectory(folder.Path);
        var prefix = folderNorm.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;

        var media = await db.MediaFiles
            .Where(x => x.LibraryFolderId == folderId ||
                        (x.LibraryId == sourceLibraryId && (x.Path.StartsWith(prefix) || x.Directory == folderNorm)))
            .ToListAsync(ct);
        foreach (var item in media)
        {
            item.LibraryId = targetLibraryId;
            item.LibraryFolderId = folder.Id;
        }

        ReassignPathRows(
            await db.FavoriteFolders.ToListAsync(ct),
            sourceLibraryId, targetLibraryId, folderNorm, prefix,
            x => x.LibraryId, x => x.Path,
            (x, id) => x.LibraryId = id,
            x => { db.FavoriteFolders.Remove(x); });

        ReassignPathRows(
            await db.HiddenFolders.ToListAsync(ct),
            sourceLibraryId, targetLibraryId, folderNorm, prefix,
            x => x.LibraryId, x => x.Path,
            (x, id) => x.LibraryId = id,
            x => { db.HiddenFolders.Remove(x); });

        folder.LibraryId = targetLibraryId;
        await db.SaveChangesAsync(ct);

        StopWatcher(folder.Id);
        if (folder.IsActive) await StartWatcherAsync(folder, ct);

        _logger?.LogInformation(
            "Moved library folder {Path} from library {From} to {To} ({Count} files)",
            folder.Path, sourceLibraryId, targetLibraryId, media.Count);
        NotifyLibraryChanged();
        return null;
    }

    private static void ReassignPathRows<T>(
        List<T> rows,
        int sourceLibraryId,
        int targetLibraryId,
        string folderNorm,
        string prefix,
        Func<T, int> getLibraryId,
        Func<T, string> getPath,
        Action<T, int> setLibraryId,
        Action<T> remove)
    {
        var targetPaths = rows
            .Where(x => getLibraryId(x) == targetLibraryId)
            .Select(getPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            if (getLibraryId(row) != sourceLibraryId) continue;
            var path = getPath(row);
            if (!path.Equals(folderNorm, StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (targetPaths.Contains(path)) remove(row);
            else setLibraryId(row, targetLibraryId);
        }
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
        var exists = await db.HiddenFolders.AnyAsync(
            x => x.LibraryId == libraryId && x.Path.ToLower() == full.ToLower(), ct);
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
            .Where(x => x.LibraryId == libraryId && x.Path.ToLower() == full.ToLower())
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

        var root = await db.LibraryFolders.FirstOrDefaultAsync(
            x => x.LibraryId == libraryId && x.Path.ToLower() == full.ToLower(), ct);
        if (root is not null)
        {
            await RemoveFolderAsync(root.Id, ct);
            return;
        }

        var prefix = full.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        var dirKey = DirectoryKey(full);
        var media = await db.MediaFiles
            .Where(x => x.LibraryId == libraryId &&
                (x.Path.ToLower().StartsWith(prefix.ToLower()) || x.Directory.ToLower() == dirKey))
            .ToListAsync(ct);
        var mediaIds = media.Select(x => x.Id).ToArray();
        if (media.Count > 0)
        {
            var histories = await db.PlaybackHistories.Where(h => mediaIds.Contains(h.MediaId)).ToListAsync(ct);
            if (histories.Count > 0) db.PlaybackHistories.RemoveRange(histories);
            db.MediaFiles.RemoveRange(media);
        }

        if (!await db.HiddenFolders.AnyAsync(x => x.LibraryId == libraryId && x.Path == full, ct))
            db.HiddenFolders.Add(new HiddenFolder { LibraryId = libraryId, Path = full, HiddenAt = DateTime.Now });

        db.FavoriteFolders.RemoveRange(db.FavoriteFolders.Where(x => x.LibraryId == libraryId &&
            (x.Path == full || x.Path.StartsWith(prefix))));
        await db.SaveChangesAsync(ct);
        if (mediaIds.Length > 0)
        {
            _thumbnails.DeleteCacheFiles(mediaIds);
        }
        NotifyLibraryChanged();
    }

    /// <summary>Deletes a folder and all its contents from disk, and purges it from the library.</summary>
    public async Task DeleteDiskDirectoryAsync(int libraryId, string path, CancellationToken ct = default)
    {
        await RemoveDirectoryFromLibraryAsync(libraryId, path, ct);
        if (!Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Index removed but failed to delete directory from disk: {Path}", path);
            throw;
        }
    }

    /// <summary>Deletes a media file from disk, and removes it from the library database and cache.</summary>
    public async Task DeleteDiskFileAsync(string path, CancellationToken ct = default)
    {
        await RemoveFileAsync(path, ct);
        NotifyLibraryChanged();
        if (!File.Exists(path)) return;
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Index removed but failed to delete file from disk: {Path}", path);
            throw;
        }
    }

    /// <summary>
    /// Cleans up any orphaned MediaFiles that do not belong to an active LibraryFolder,
    /// cleans up orphan PlaybackHistory records, and ensures MediaFiles have their correct LibraryFolderId.
    /// </summary>
    public async Task<int> CleanupOrphanFilesAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = _dbFactory();
            var activeFolders = await db.LibraryFolders.AsNoTracking().Where(f => f.IsActive).ToListAsync(ct);
            var allMedia = await db.MediaFiles.ToListAsync(ct);
            if (allMedia.Count == 0 && activeFolders.Count == 0)
            {
                var mediaIdsInDb = await db.MediaFiles.Select(m => m.Id).ToListAsync(ct);
                var orphanHistories = await db.PlaybackHistories.Where(h => !mediaIdsInDb.Contains(h.MediaId)).ToListAsync(ct);
                if (orphanHistories.Count > 0)
                {
                    db.PlaybackHistories.RemoveRange(orphanHistories);
                    await db.SaveChangesAsync(ct);
                }
                return 0;
            }

            var removed = new List<MediaFile>();
            var modified = false;

            foreach (var media in allMedia)
            {
                var owner = FindOwner(media.Path, activeFolders);
                if (owner is null)
                {
                    // Standalone direct-play files (LibraryId == 0) are kept as long as they exist on disk
                    if (media.LibraryId == 0 && File.Exists(media.Path))
                    {
                        continue;
                    }
                    removed.Add(media);
                }
                else
                {
                    if (media.LibraryFolderId != owner.Id || media.LibraryId != owner.LibraryId)
                    {
                        media.LibraryFolderId = owner.Id;
                        media.LibraryId = owner.LibraryId;
                        modified = true;
                    }
                }
            }

            var removedIds = removed.Select(x => x.Id).ToArray();
            if (removed.Count > 0)
            {
                var histories = await db.PlaybackHistories.Where(h => removedIds.Contains(h.MediaId)).ToListAsync(ct);
                if (histories.Count > 0) db.PlaybackHistories.RemoveRange(histories);
                db.MediaFiles.RemoveRange(removed);
                modified = true;
            }

            var remainingMediaIds = allMedia.Except(removed).Select(m => m.Id).ToHashSet();
            var extraHistories = await db.PlaybackHistories.Where(h => !remainingMediaIds.Contains(h.MediaId)).ToListAsync(ct);
            if (extraHistories.Count > 0)
            {
                db.PlaybackHistories.RemoveRange(extraHistories);
                modified = true;
            }

            if (modified)
            {
                await db.SaveChangesAsync(ct);
                if (removedIds.Length > 0)
                {
                    _thumbnails.DeleteCacheFiles(removedIds);
                }
                _logger?.LogInformation("Orphan media cleanup completed: removed {Count} orphan files", removed.Count);
                NotifyLibraryChanged();
            }

            return removed.Count;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to perform orphan media cleanup");
            return 0;
        }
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
            var allMedia = await db.MediaFiles.AsNoTracking()
                .Select(m => new { m.Path, m.Directory }).ToListAsync(ct);

            var results = new List<FavoriteFolderSummary>();
            foreach (var fav in favorites)
            {
                var prefix = fav.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
                var count = 0;
                foreach (var m in allMedia)
                {
                    if (m.Directory == fav.Path || m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) count++;
                }
                results.Add(new FavoriteFolderSummary(
                    fav.Id,
                    fav.LibraryId,
                    libraries.TryGetValue(fav.LibraryId, out var ln) ? ln : "本地媒体库",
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

        var rows = await query.ToListAsync(ct);
        rows.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.FileName, b.FileName));
        return rows.Select(ToItem).ToList();
    }

    /// <summary>Library rows directly inside one directory (no recursion).</summary>
    public async Task<List<LibraryItem>> GetLibraryItemsInDirectoryAsync(string directoryPath, int libraryId = 0, CancellationToken ct = default)
    {
        var dir = DirectoryKey(directoryPath);
        await using var db = _dbFactory();
        var query = db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .Where(x => x.Directory.ToLower() == dir);
        if (libraryId != 0) query = query.Where(x => x.LibraryId == libraryId);

        var rows = await query.ToListAsync(ct);
        rows.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.FileName, b.FileName));
        return rows.Select(ToItem).ToList();
    }

    /// <summary>
    /// Directories that contain indexed media, including every ancestor up to the drive root.
    /// A folder should be shown in the library only if this set contains its normalized path.
    /// </summary>
    public async Task<HashSet<string>> GetDirectoriesContainingMediaAsync(int libraryId, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var query = db.MediaFiles.AsNoTracking().AsQueryable();
        if (libraryId != 0)
            query = query.Where(x => x.LibraryId == libraryId);

        var dirs = await query.Select(x => x.Directory).Distinct().ToListAsync(ct);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in dirs)
        {
            var current = NormalizeDirectory(raw);
            while (!string.IsNullOrEmpty(current))
            {
                if (!set.Add(current))
                    break;
                var parent = ParentDirectory(current);
                var next = NormalizeDirectory(parent);
                if (next.Length == 0 || next.Equals(current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = next;
            }
        }
        return set;
    }

    public static bool FolderHasIndexedMedia(string folderPath, ISet<string> directoriesContainingMedia)
    {
        if (directoriesContainingMedia.Count == 0 || string.IsNullOrWhiteSpace(folderPath))
            return false;
        var dir = NormalizeDirectory(folderPath);
        return dir.Length > 0 && directoriesContainingMedia.Contains(dir);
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
            .Take(200)
            .ToListAsync(ct);
        rows.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.FileName, b.FileName));
        return rows.Select(ToItem).ToList();
    }

    public async Task<List<LibraryItem>> GetContinueWatchingAsync(int libraryId, int take = 16, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var folders = await db.LibraryFolders.AsNoTracking()
            .Where(f => f.LibraryId == libraryId && f.IsActive)
            .ToListAsync(ct);
        if (folders.Count == 0) return new List<LibraryItem>();

        var hidden = await GetHiddenPathsAsync(libraryId, ct);

        var rows = await db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .Where(x => x.LibraryId == libraryId && x.History != null && !x.History.Completed &&
                x.History.Position >= ResumePolicy.MinResumePositionSeconds &&
                (x.History.Duration <= 0 || x.History.Duration - x.History.Position > ResumePolicy.EndToleranceSeconds))
            .OrderByDescending(x => x.History!.LastPlayedAt)
            .Take(Math.Max(take, 1) * 8)
            .ToListAsync(ct);

        var valid = new List<MediaFile>();
        foreach (var r in rows)
        {
            if (FindOwner(r.Path, folders) is null) continue;
            if (IsHiddenPath(r.Path, hidden) || IsHiddenPath(r.Directory, hidden)) continue;
            valid.Add(r);
            if (valid.Count >= take) break;
        }

        return valid.Select(ToItem).ToList();
    }


    public async Task SetMediaCompletedAsync(int mediaId, bool completed, double duration = 0, CancellationToken ct = default)
    {
        var history = new PlaybackHistoryService(_dbFactory);
        await history.SetCompletedAsync(mediaId, completed, duration, ct);
        NotifyLibraryChanged();
    }

    public async Task<MediaFile?> GetMediaAsync(int id, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    }

    public async Task<MediaFile?> GetMediaByPathAsync(string path, CancellationToken ct = default)
    {
        var full = System.IO.Path.GetFullPath(path);
        var key = NormalizeFileKey(full);
        await using var db = _dbFactory();
        return await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.PathKey == key, ct);
    }

    /// <summary>
    /// Gets existing MediaFile or registers a new standalone/library media file record for direct playback,
    /// enabling playback history and resume point persistence even for external files.
    /// </summary>
    public Task<MediaFile?> GetOrCreateMediaByPathAsync(string path, CancellationToken ct = default) =>
        GetOrCreateMediaByPathAsync(path, probeMetadata: true, ct);

    public async Task<MediaFile?> GetOrCreateMediaByPathAsync(string path, bool probeMetadata, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var existing = await GetMediaByPathAsync(path, ct);
        if (existing is not null) return existing;

        if (!TryReadFileInfo(path, out var fi)) return null;
        var full = System.IO.Path.GetFullPath(path);
        var key = NormalizeFileKey(full);

        await using var db = _dbFactory();
        var activeFolders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
        var owner = FindOwner(full, activeFolders);

        var media = new MediaFile
        {
            PathKey = key,
            Path = full,
            FileName = fi.Name,
            Ext = fi.Extension,
            Size = fi.Length,
            Directory = ParentDirectory(full),
            LibraryId = owner?.LibraryId ?? 0,
            LibraryFolderId = owner?.Id,
            AddedAt = DateTime.Now,
            ModifiedAt = fi.LastWriteTimeUtc
        };

        if (string.Equals(media.Ext, ".swf", StringComparison.OrdinalIgnoreCase))
        {
            var swf = SwfProbe.Probe(full, _logger);
            if (swf is not null)
            {
                media.Duration = swf.Duration;
                media.Width = swf.Width;
                media.Height = swf.Height;
                media.VideoCodec = swf.VideoCodec;
                media.AudioCodec = swf.AudioCodec;
            }
        }
        else if (probeMetadata && _probe is not null)
        {
            try
            {
                var probe = await _probe.ProbeAsync(full, ct);
                if (probe is not null)
                {
                    media.Duration = probe.Duration;
                    media.Width = probe.Width;
                    media.Height = probe.Height;
                    media.VideoCodec = probe.VideoCodec;
                    media.AudioCodec = probe.AudioCodec;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Probe failed for direct play file: {Path}", full);
            }
        }

        db.MediaFiles.Add(media);
        try
        {
            await db.SaveChangesAsync(ct);
            return media;
        }
        catch (DbUpdateException)
        {
            return await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.PathKey == key, ct);
        }
    }

    public async Task UpdateMediaMetadataAsync(int mediaId, double? duration, int? width, int? height,
        string? videoCodec, string? audioCodec, CancellationToken ct = default)
    {
        if (mediaId <= 0) return;
        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.Id == mediaId, ct);
        if (media is null) return;

        var changed = false;
        if ((media.Duration is null or <= 0) && duration is > 0 && double.IsFinite(duration.Value))
        {
            media.Duration = duration;
            changed = true;
        }
        if ((media.Width is null or <= 0) && width is > 0)
        {
            media.Width = width;
            changed = true;
        }
        if ((media.Height is null or <= 0) && height is > 0)
        {
            media.Height = height;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(media.VideoCodec) && !string.IsNullOrWhiteSpace(videoCodec))
        {
            media.VideoCodec = videoCodec;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(media.AudioCodec) && !string.IsNullOrWhiteSpace(audioCodec))
        {
            media.AudioCodec = audioCodec;
            changed = true;
        }

        if (changed)
            await db.SaveChangesAsync(ct);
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

    /// <summary>Returns the natural-sorted supported media queue for the current file's directory.</summary>
    public async Task<List<MediaFile>> GetPlaybackQueueAsync(string currentFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(currentFilePath)) return new List<MediaFile>();
        try
        {
            var fullPath = Path.GetFullPath(currentFilePath);
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return new List<MediaFile>();

            var files = await Task.Run(() => Directory.EnumerateFiles(directory)
                .Where(MediaFilePolicy.IsSupportedFile)
                .OrderBy(f => Path.GetFileName(f), NaturalStringComparer.Instance)
                .ToList(), ct).ConfigureAwait(false);

            var fileKeys = files.Select(NormalizeFileKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var byKey = new Dictionary<string, MediaFile>(fileKeys.Count, StringComparer.OrdinalIgnoreCase);
            if (fileKeys.Count > 0)
            {
                await using var db = _dbFactory();
                foreach (var chunk in fileKeys.Chunk(500))
                {
                    var rows = await db.MediaFiles.AsNoTracking()
                        .Where(m => chunk.Contains(m.PathKey))
                        .ToListAsync(ct);
                    foreach (var row in rows)
                        byKey.TryAdd(row.PathKey, row);
                }
            }

            var result = new List<MediaFile>(files.Count);
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                result.Add(byKey.TryGetValue(NormalizeFileKey(file), out var media)
                    ? media
                    : new MediaFile
                    {
                        Id = 0,
                        Path = file,
                        FileName = Path.GetFileName(file),
                        Ext = Path.GetExtension(file)
                    });
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to build playback queue for {Path}", currentFilePath);
            return new List<MediaFile>();
        }
    }

    private static LibraryItem ToItem(MediaFile m)
    {
        var fraction = m.History is null
            ? 0
            : ResumePolicy.GetProgressFraction(m.History.Position, m.History.Duration);
        var thumbPath = !string.IsNullOrWhiteSpace(m.Thumbnail?.Path) ? m.Thumbnail!.Path : null;
        return new LibraryItem(
            m.Id, m.Path, m.FileName, TitleCleaner.Clean(m.FileName), m.Ext,
            m.Duration, m.Width, m.Height, fraction, m.History?.Completed ?? false, thumbPath);
    }

    private static string NormalizeFileKey(string path)
    {
        try
        {
            return NormalizeDirectory(path).Replace('/', '\\').ToLowerInvariant();
        }
        catch
        {
            return path.Replace('/', '\\').ToLowerInvariant();
        }
    }

    private static string NormalizeDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return string.Empty;
        try
        {
            return System.IO.Path.GetFullPath(directoryPath).Replace('/', '\\').TrimEnd('\\', '/');
        }
        catch
        {
            return directoryPath.Replace('/', '\\').TrimEnd('\\', '/');
        }
    }

    private static LibraryFolder? FindOwner(string filePath, IEnumerable<LibraryFolder> folders)
    {
        var directory = ParentDirectory(filePath);
        return folders
            .Where(folder => folder.IsActive && FolderContainsFile(folder.Path, folder.Recursive, filePath, directory))
            .OrderByDescending(folder => NormalizeDirectory(folder.Path).Length)
            .ThenBy(folder => folder.Id)
            .FirstOrDefault();
    }

    private static bool FolderContainsFile(string folderPath, bool recursive, string filePath, string fileDirectory)
    {
        var root = NormalizeDirectory(folderPath).Replace('/', '\\');
        var normFile = NormalizeDirectory(filePath).Replace('/', '\\');
        var normDir = NormalizeDirectory(fileDirectory).Replace('/', '\\');
        if (normDir.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        if (recursive)
            return normFile.StartsWith(root.TrimEnd('\\') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static bool FolderScopesOverlap(string firstPath, bool firstRecursive, string secondPath, bool secondRecursive)
    {
        var first = NormalizeDirectory(firstPath);
        var second = NormalizeDirectory(secondPath);
        if (first.Equals(second, StringComparison.OrdinalIgnoreCase)) return true;
        return firstRecursive && IsDescendant(second, first) || secondRecursive && IsDescendant(first, second);
    }

    private static bool IsDescendant(string candidate, string parent) =>
        candidate.StartsWith(parent + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // ---------- Scanning ----------

    /// <summary>Full rescan of every active library folder (probe + thumbnail pass).</summary>
    public async Task RescanLibraryAsync(CancellationToken ct = default)
    {
        try
        {
            await _scanGate.WaitAsync(ct);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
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
            try { _scanGate.Release(); } catch { }
        }
    }

    /// <summary>Rescan a single folder (used after watcher events / settings changes).</summary>
    public async Task RescanFolderAsync(int libraryFolderId, CancellationToken ct = default)
    {
        try
        {
            await _scanGate.WaitAsync(ct);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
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
            try { _scanGate.Release(); } catch { }
        }
    }

    private async Task ScanFolderInternalAsync(LibraryFolder folder, CancellationToken ct)
    {
        if (!Directory.Exists(folder.Path))
        {
            _logger?.LogWarning("ScanFolderInternalAsync skipped: Folder {Path} is currently inaccessible or does not exist", folder.Path);
            return;
        }

        await using var db = _dbFactory();
        var activeFolders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
        var files = EnumerateMediaFiles(folder.Path, folder.Recursive)
            .Where(path => FindOwner(path, activeFolders)?.Id == folder.Id)
            .ToList();
        var existing = await db.MediaFiles.Where(x => x.LibraryFolderId == folder.Id).ToListAsync(ct);
        await ImportScannedFilesAsync(db, folder, activeFolders, files, existing, folder.Path, ct);
    }

    /// <summary>Rescans only the given subdirectory (and its descendants), not the whole library root.</summary>
    public async Task RescanDirectoryAsync(int libraryId, string directory, CancellationToken ct = default)
    {
        try
        {
            await _scanGate.WaitAsync(ct);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            var target = NormalizeDirectory(directory);
            if (string.IsNullOrEmpty(target) || !Directory.Exists(target)) return;

            await using var db = _dbFactory();
            var activeFolders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
            // Locate the owning library root with a synthetic file so nested roots resolve, like FindOwner.
            var owner = FindOwner(System.IO.Path.Combine(target, "__owner_probe__"), activeFolders);
            if (owner is null || owner.LibraryId != libraryId) return;

            var files = EnumerateMediaFiles(target, true)
                .Where(path => FindOwner(path, activeFolders)?.Id == owner.Id)
                .ToList();
            var dirKey = DirectoryKey(target);
            var childPrefix = dirKey + System.IO.Path.DirectorySeparatorChar;
            var existing = await db.MediaFiles
                .Where(x => x.LibraryFolderId == owner.Id &&
                    (x.Directory == dirKey || x.Directory.StartsWith(childPrefix)))
                .ToListAsync(ct);
            await ImportScannedFilesAsync(db, owner, activeFolders, files, existing, target, ct);
        }
        finally
        {
            try { _scanGate.Release(); } catch { }
        }
    }

    /// <summary>Probes, upserts and prunes a pre-enumerated file list under one library folder.</summary>
    private async Task ImportScannedFilesAsync(
        QplayerDbContext db,
        LibraryFolder folder,
        List<LibraryFolder> activeFolders,
        List<string> files,
        List<MediaFile> existing,
        string logLabel,
        CancellationToken ct)
    {
        var byPath = existing.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);

        // Pre-probe files that need metadata in parallel (new or previously unprobed).
        var probeResults = new Dictionary<string, MediaProbeResult>(StringComparer.OrdinalIgnoreCase);
        if (_probe is not null)
        {
            var toProbe = files
                .Where(f => byPath.GetValueOrDefault(f)?.Duration is null)
                .Where(f => !string.Equals(System.IO.Path.GetExtension(f), ".swf", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (toProbe.Count > 0)
            {
                var probeDone = 0;
                ScanProgress?.Invoke(0, toProbe.Count, toProbe[0]);
                await Parallel.ForEachAsync(toProbe,
                    new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                    async (f, token) =>
                    {
                        await WaitIfPlaybackBusyAsync(token);
                        var result = await _probe.ProbeAsync(f, token);
                        if (result is not null) lock (probeResults) probeResults[f] = result;
                        var curDone = Interlocked.Increment(ref probeDone);
                        ScanProgress?.Invoke(curDone, toProbe.Count, f);
                    });
            }
        }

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

            var media = byPath.GetValueOrDefault(file);
            if (media is null)
            {
                media = await db.MediaFiles.FirstOrDefaultAsync(x => x.PathKey == NormalizeFileKey(file), ct);
                if (media is not null)
                {
                    var owner = FindOwner(media.Path, activeFolders);
                    if (owner?.Id != folder.Id)
                    {
                        done++;
                        continue;
                    }
                    byPath[file] = media;
                }
            }

            bool fileContentChanged = false;
            if (media is not null)
            {
                if (media.ModifiedAt is { } mod && Math.Abs((mod - fi.LastWriteTimeUtc).TotalSeconds) < 2 &&
                    media.Size == fi.Length && media.Duration is not null && media.PathKey == NormalizeFileKey(file))
                {
                    if (media.LibraryId != folder.LibraryId || media.LibraryFolderId != folder.Id ||
                        string.IsNullOrEmpty(media.Directory) || media.PathKey != NormalizeFileKey(file))
                    {
                        media.Path = file;
                        media.PathKey = NormalizeFileKey(file);
                        media.LibraryId = folder.LibraryId;
                        media.LibraryFolderId = folder.Id;
                        media.Directory = ParentDirectory(file);
                        dirty++;
                    }
                    done++;
                    continue;
                }
                media.FileName = fi.Name;
                media.Ext = fi.Extension;
                media.Size = fi.Length;
                media.Duration = null;
                media.Width = null;
                media.Height = null;
                media.VideoCodec = null;
                media.AudioCodec = null;
                fileContentChanged = true;
            }
            else
            {
                media = new MediaFile
                {
                    PathKey = NormalizeFileKey(file),
                    Path = file,
                    FileName = fi.Name,
                    Ext = fi.Extension,
                    Size = fi.Length,
                    AddedAt = DateTime.Now
                };
                db.MediaFiles.Add(media);
                byPath[file] = media;
            }

            media.PathKey = NormalizeFileKey(file);
            media.ModifiedAt = fi.LastWriteTimeUtc;
            media.LibraryId = folder.LibraryId;
            media.LibraryFolderId = folder.Id;
            media.Directory = ParentDirectory(file);
            if (fileContentChanged && media.Id > 0)
                await _thumbnails.InvalidateThumbnailAsync(media.Id, ct);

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
                else if (probeResults.TryGetValue(file, out var probe) && probe is not null)
                {
                    media.Duration = probe.Duration;
                    media.Width = probe.Width;
                    media.Height = probe.Height;
                    media.VideoCodec = probe.VideoCodec;
                    media.AudioCodec = probe.AudioCodec;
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

        var removed = existing.Where(m => !onDisk.Contains(m.Path) && !File.Exists(m.Path)).ToList();
        foreach (var item in removed)
            await _thumbnails.DeleteThumbnailForMediaAsync(item.Id, ct);
        if (removed.Count > 0) db.MediaFiles.RemoveRange(removed);
        if (dirty > 0 || removed.Count > 0) await db.SaveChangesAsync(ct);

        ScanProgress?.Invoke(done, files.Count, string.Empty);
        NotifyLibraryChanged();
        _logger?.LogInformation("Scanned {Folder}: {Count} files", logLabel, files.Count);
        StartBackgroundThumbnailGeneration();
    }

    /// <summary>Pauses CPU-heavy thumbnail/probe work while a file is playing.</summary>
    public void SetBackgroundWorkPaused(bool paused) =>
        Interlocked.Exchange(ref _backgroundPaused, paused ? 1 : 0);

    private async Task WaitIfPlaybackBusyAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _backgroundPaused) != 0)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Starts (or continues) background thumbnail generation for files missing one.</summary>
    public void StartBackgroundThumbnailGeneration()
    {
        if (_extractor is null) return;
        if (Interlocked.CompareExchange(ref _thumbsRunning, 1, 0) != 0) return;
        _thumbCts?.Dispose();
        _thumbCts = new CancellationTokenSource();
        _thumbTask = Task.Run(() => GenerateMissingThumbnailsAsync(_thumbCts.Token));
    }

    private async Task GenerateMissingThumbnailsAsync(CancellationToken ct)
    {
        var lastId = 0;
        var generated = 0;
        var retryCutoff = DateTime.UtcNow.AddMinutes(-5);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitIfPlaybackBusyAsync(ct);
                List<(int Id, string Path)> candidates;
                await using (var db = _dbFactory())
                {
                    var rows = await db.MediaFiles.AsNoTracking()
                        .Where(m => m.Id > lastId && (m.Thumbnail == null || (m.Thumbnail.Source == "failed" && m.Thumbnail.CreatedAt < retryCutoff)))
                        .OrderBy(m => m.Id)
                        .Take(8)
                        .Select(m => new { m.Id, m.Path })
                        .ToListAsync(ct);
                    candidates = rows.Select(r => (r.Id, r.Path)).ToList();
                }
                if (candidates.Count == 0) break;
                lastId = candidates[^1].Id;

                var batchGenerated = 0;
                await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                    async (c, token) =>
                    {
                        await WaitIfPlaybackBusyAsync(token);
                        if (!File.Exists(c.Path))
                            return;
                        Interlocked.Increment(ref batchGenerated);
                        try { await _thumbnails.EnsureThumbnailAsync(c.Id, c.Path, _extractor, token); }
                        catch (Exception ex) { _logger?.LogWarning(ex, "Thumbnail generation failed for media {MediaId}", c.Id); }
                    });

                var prevGenerated = generated;
                generated += batchGenerated;
                if (batchGenerated > 0 && generated / 40 > prevGenerated / 40)
                    NotifyLibraryChanged();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background thumbnail generation stopped");
        }
        finally
        {
            Interlocked.Exchange(ref _thumbsRunning, 0);
            if (generated > 0)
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
        await using var db = _dbFactory();
        var folders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
        var owner = FindOwner(path, folders);
        if (owner is null || (libraryId != 0 && owner.LibraryId != libraryId)) return;

        var pathKey = NormalizeFileKey(path);
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.PathKey == pathKey, ct);
        if (media is not null && media.ModifiedAt is { } mod &&
            Math.Abs((mod - fi.LastWriteTimeUtc).TotalSeconds) < 2 && media.Size == fi.Length && media.Duration is not null)
        {
            if (media.LibraryId != owner.LibraryId || media.LibraryFolderId != owner.Id || string.IsNullOrEmpty(media.Directory))
            {
                media.Path = path;
                media.PathKey = pathKey;
                media.LibraryId = owner.LibraryId;
                media.LibraryFolderId = owner.Id;
                media.Directory = ParentDirectory(path);
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        if (media is null)
        {
            media = new MediaFile { Path = path, PathKey = pathKey, FileName = fi.Name, Ext = fi.Extension, Size = fi.Length, AddedAt = DateTime.Now };
            db.MediaFiles.Add(media);
        }
        else
        {
            media.Path = path;
            media.PathKey = pathKey;
            media.FileName = fi.Name;
            media.Ext = fi.Extension;
            media.Size = fi.Length;
            media.Duration = null;
            media.Width = null;
            media.Height = null;
            media.VideoCodec = null;
            media.AudioCodec = null;
            if (media.Id > 0) await _thumbnails.InvalidateThumbnailAsync(media.Id, ct);
        }

        media.ModifiedAt = fi.LastWriteTimeUtc;
        media.LibraryId = owner.LibraryId;
        media.LibraryFolderId = owner.Id;
        media.Directory = ParentDirectory(path);
        if (media.Duration is null)
        {
            var probe = string.Equals(media.Ext, ".swf", StringComparison.OrdinalIgnoreCase)
                ? SwfProbe.Probe(path, _logger)
                : _probe is null ? null : await _probe.ProbeAsync(path, ct);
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
        StartBackgroundThumbnailGeneration();
    }

    public async Task RemoveFileAsync(string path, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.PathKey == NormalizeFileKey(path), ct);
        if (media is null) return;
        await _thumbnails.DeleteThumbnailForMediaAsync(media.Id, ct);
        db.MediaFiles.Remove(media);
        await db.SaveChangesAsync(ct);
    }

    private async Task RemoveWatchedPathAsync(string path, int libraryId, CancellationToken ct)
    {
        if (MediaFilePolicy.IsSupportedFile(path))
        {
            await using var db = _dbFactory();
            var folders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
            var owner = FindOwner(path, folders);
            if (owner is null || owner.LibraryId != libraryId) return;
            await RemoveFileAsync(path, ct);
            return;
        }

        var full = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(full)) return;
        await using (var db = _dbFactory())
        {
            var prefix = full.ToLowerInvariant().TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
            var dirKey = DirectoryKey(full);
            var any = await db.MediaFiles.AsNoTracking().AnyAsync(
                m => m.LibraryId == libraryId &&
                    (m.Directory.ToLower() == dirKey || m.Path.ToLower().StartsWith(prefix)), ct);
            if (!any) return;
        }
        await RemoveDirectoryFromLibraryAsync(libraryId, path, ct);
    }

    public async Task RenameFileAsync(string oldPath, string newPath, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.PathKey == NormalizeFileKey(oldPath), ct);
        if (media is null)
        {
            await UpsertFileAsync(newPath, ct);
            return;
        }
        var folders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
        var owner = FindOwner(newPath, folders);
        if (owner is null)
        {
            await _thumbnails.DeleteThumbnailForMediaAsync(media.Id, ct);
            db.MediaFiles.Remove(media);
        }
        else
        {
            media.Path = newPath;
            media.PathKey = NormalizeFileKey(newPath);
            media.FileName = System.IO.Path.GetFileName(newPath);
            media.Ext = System.IO.Path.GetExtension(newPath);
            media.Directory = ParentDirectory(newPath);
            media.LibraryId = owner.LibraryId;
            media.LibraryFolderId = owner.Id;
            media.ModifiedAt = File.Exists(newPath) ? File.GetLastWriteTimeUtc(newPath) : media.ModifiedAt;
        }
        await db.SaveChangesAsync(ct);
        if (owner is not null) StartBackgroundThumbnailGeneration();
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
        if (_watchers.ContainsKey(folder.Id) || !Directory.Exists(folder.Path)) return;
        var watcher = new FileSystemWatcher(folder.Path)
        {
            IncludeSubdirectories = folder.Recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024
        };
        var libraryId = folder.LibraryId;
        watcher.Created += (_, e) => QueueChange(e.FullPath, token => UpsertFileAsync(e.FullPath, libraryId, token));
        watcher.Changed += (_, e) => QueueChange(e.FullPath, token => UpsertFileAsync(e.FullPath, libraryId, token));
        watcher.Deleted += (_, e) => QueueChange(e.FullPath, token => RemoveWatchedPathAsync(e.FullPath, libraryId, token));
        watcher.Renamed += (_, e) => QueueChange(e.FullPath, token => RenameFileAsync(e.OldFullPath, e.FullPath, token));
        watcher.Error += (_, _) => QueueFolderRescan(folder.Id);
        watcher.EnableRaisingEvents = true;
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
        var entered = false;
        try
        {
            await Task.Delay(500, cts.Token);
            if (!path.StartsWith("rescan:", StringComparison.Ordinal))
                await WaitForFileReadyAsync(path, cts.Token);
            await _watcherWriteGate.WaitAsync(cts.Token);
            entered = true;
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
            if (entered) _watcherWriteGate.Release();
            lock (_debounceLock)
            {
                if (_debounce.TryGetValue(path, out var cur) && ReferenceEquals(cur, cts))
                    _debounce.Remove(path);
            }
            cts.Dispose();
        }
    }

    private static async Task WaitForFileReadyAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return;
        long? previousSize = null;
        DateTime? previousWrite = null;
        var stableSamples = 0;
        for (var i = 0; i < 15; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                info.Refresh();
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (info.Length > 0 && previousSize == info.Length && previousWrite == info.LastWriteTimeUtc)
                {
                    stableSamples++;
                    if (stableSamples >= 2) return;
                }
                else
                {
                    stableSamples = 0;
                }
                previousSize = info.Length;
                previousWrite = info.LastWriteTimeUtc;
            }
            catch (IOException)
            {
                stableSamples = 0;
            }
            await Task.Delay(300, ct);
        }
        throw new IOException($"File did not become stable: {path}");
    }

    private void QueueFolderRescan(int folderId)
    {
        _logger?.LogWarning("FileSystemWatcher error; scheduling rescan for folder {FolderId}", folderId);
        QueueChange($"rescan:{folderId}", token => RescanFolderAsync(folderId, token));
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
                await Task.Delay(600, cts.Token);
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
        var folders = await db.LibraryFolders.AsNoTracking().Where(x => x.IsActive).ToListAsync(ct);
        return FindOwner(path, folders)?.LibraryId ?? 0;
    }

    private static string ParentDirectory(string path)
    {
        try
        {
            return DirectoryKey(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? string.Empty);
        }
        catch
        {
            return DirectoryKey(System.IO.Path.GetDirectoryName(path) ?? string.Empty);
        }
    }

    private static string DirectoryKey(string directoryPath) =>
        NormalizeDirectory(directoryPath).ToLowerInvariant();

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
        try { _thumbTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        foreach (var id in _watchers.Keys.ToList()) StopWatcher(id);
        try { _scanGate.Dispose(); } catch { }
        try { _watcherWriteGate.Dispose(); } catch { }
    }
}
