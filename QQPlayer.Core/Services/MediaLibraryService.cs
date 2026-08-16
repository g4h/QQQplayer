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
    private CancellationTokenSource? _thumbCts;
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
        db.Libraries.Remove(library);
        await db.SaveChangesAsync(ct);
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
        return await db.LibraryFolders.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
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

        // Remove media rows under this folder (histories/thumbnails cascade).
        var prefix = folder.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        var media = await db.MediaFiles
            .Where(x => x.Path.StartsWith(prefix) || x.Path == folder.Path)
            .ToListAsync(ct);
        db.MediaFiles.RemoveRange(media);
        db.LibraryFolders.Remove(folder);
        await db.SaveChangesAsync(ct);

        StopWatcher(id);
        _logger?.LogInformation("Library folder removed: {Path}", folder.Path);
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

        // Restart the watcher with the new subdirectory scope.
        StopWatcher(id);
        if (folder.IsActive) await StartWatcherAsync(folder, ct);
    }

    // ---------- Queries ----------

    /// <summary>All library rows merged with history progress and thumbnail paths.</summary>
    public async Task<List<LibraryItem>> GetLibraryItemsAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var rows = await db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .OrderBy(x => x.FileName)
            .ToListAsync(ct);

        return rows.Select(m =>
        {
            var fraction = m.History is null
                ? 0
                : ResumePolicy.GetProgressFraction(m.History.Position, m.History.Duration);
            var thumbPath = m.Thumbnail is not null && File.Exists(m.Thumbnail.Path) ? m.Thumbnail.Path : null;
            return new LibraryItem(
                m.Id, m.Path, m.FileName, TitleCleaner.Clean(m.FileName), m.Ext,
                m.Duration, m.Width, m.Height, fraction, m.History?.Completed ?? false, thumbPath);
        }).ToList();
    }

    /// <summary>Library rows directly inside one directory (no recursion).</summary>
    public async Task<List<LibraryItem>> GetLibraryItemsInDirectoryAsync(string directoryPath, CancellationToken ct = default)
    {
        var prefix = directoryPath.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        await using var db = _dbFactory();
        var rows = await db.MediaFiles.AsNoTracking()
            .Include(x => x.History)
            .Include(x => x.Thumbnail)
            .Where(x => x.Path.StartsWith(prefix))
            .ToListAsync(ct);

        // Keep only files directly inside this directory (not in a sub-directory).
        var direct = rows.Where(m =>
            !m.Path.Substring(prefix.Length).Contains(System.IO.Path.DirectorySeparatorChar)).ToList();

        return direct.Select(m =>
        {
            var fraction = m.History is null ? 0 : ResumePolicy.GetProgressFraction(m.History.Position, m.History.Duration);
            var thumbPath = m.Thumbnail is not null && File.Exists(m.Thumbnail.Path) ? m.Thumbnail.Path : null;
            return new LibraryItem(
                m.Id, m.Path, m.FileName, TitleCleaner.Clean(m.FileName), m.Ext,
                m.Duration, m.Width, m.Height, fraction, m.History?.Completed ?? false, thumbPath);
        }).ToList();
    }

    public async Task<MediaFile?> GetMediaAsync(int id, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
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
        var done = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            ScanProgress?.Invoke(done, files.Count, file);
            await UpsertFileAsync(file, ct);
            done++;
        }
        ScanProgress?.Invoke(done, files.Count, string.Empty);

        await using (var db = _dbFactory())
        {
            // Drop rows whose file disappeared from disk.
            var prefix = folder.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
            var stale = await db.MediaFiles
                .Where(x => x.Path.StartsWith(prefix) || x.Path == folder.Path)
                .ToListAsync(ct);
            var onDisk = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removed = stale.Where(m => !onDisk.Contains(m.Path)).ToList();
            if (removed.Count > 0)
            {
                db.MediaFiles.RemoveRange(removed);
                await db.SaveChangesAsync(ct);
            }
        }
        LibraryChanged?.Invoke(this, EventArgs.Empty);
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
                if (batch % 20 == 0) LibraryChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background thumbnail generation stopped");
        }
        finally
        {
            _thumbsRunning = false;
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    /// <summary>Enumerates supported media files, skipping hidden/system entries.</summary>
    public static IEnumerable<string> EnumerateMediaFiles(string root, bool recursive)
    {
        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", option);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            yield break;
        }

        foreach (var f in files)
        {
            var name = System.IO.Path.GetFileName(f);
            if (name.StartsWith('.') || name.StartsWith("~$")) continue;
            if (MediaFilePolicy.IsSupportedFile(f)) yield return f;
        }
    }

    // ---------- Incremental file ops (watcher) ----------

    public async Task UpsertFileAsync(string path, CancellationToken ct = default)
    {
        if (!MediaFilePolicy.IsSupportedFile(path) || !File.Exists(path)) return;

        var fi = new FileInfo(path);
        await using var db = _dbFactory();
        var media = await db.MediaFiles.FirstOrDefaultAsync(x => x.Path == path, ct);

        if (media is not null &&
            media.ModifiedAt is { } mod && Math.Abs((mod - fi.LastWriteTimeUtc).TotalSeconds) < 2 &&
            media.Size == fi.Length)
        {
            return; // unchanged (thumbnails are generated in the background)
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

        // Probe technical info (duration/codec) unless the file was already indexed.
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
        media.ModifiedAt = File.Exists(newPath) ? File.GetLastWriteTimeUtc(newPath) : media.ModifiedAt;
        await db.SaveChangesAsync(ct);
    }

    // ---------- Watchers ----------

    private async Task StartWatcherAsync(LibraryFolder folder, CancellationToken ct = default)
    {
        if (_watchers.ContainsKey(folder.Id)) return;
        if (!Directory.Exists(folder.Path)) return;

        var watcher = new FileSystemWatcher(folder.Path)
        {
            IncludeSubdirectories = folder.Recursive,
            EnableRaisingEvents = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime
        };
        watcher.Created += (_, e) => _ = HandleChangeAsync(() => UpsertFileAsync(e.FullPath, CancellationToken.None));
        watcher.Changed += (_, e) => _ = HandleChangeAsync(() => UpsertFileAsync(e.FullPath, CancellationToken.None));
        watcher.Deleted += (_, e) => _ = HandleChangeAsync(() => RemoveFileAsync(e.FullPath, CancellationToken.None));
        watcher.Renamed += (_, e) => _ = HandleChangeAsync(() => RenameFileAsync(e.OldFullPath, e.FullPath, CancellationToken.None));
        watcher.Error += (_, _) => _logger?.LogWarning("FileSystemWatcher error on {Folder}", folder.Path);

        _watchers[folder.Id] = watcher;
        await Task.CompletedTask;
    }

    private async Task HandleChangeAsync(Func<Task> action)
    {
        try
        {
            await action();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Library watcher handler failed");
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

    public async ValueTask DisposeAsync()
    {
        _thumbCts?.Cancel();
        foreach (var id in _watchers.Keys.ToList()) StopWatcher(id);
        _scanGate.Dispose();
        await Task.CompletedTask;
    }
}
