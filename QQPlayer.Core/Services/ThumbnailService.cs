using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QQPlayer.Data;
using QQPlayer.Data.Entities;

namespace QQPlayer.Core.Services;

/// <summary>Owns the thumbnail cache directory and the Thumbnail table rows.</summary>
public sealed class ThumbnailService
{
    private readonly Func<QplayerDbContext> _dbFactory;
    private readonly string _cacheDir;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _mediaLocks = new();

    public ThumbnailService(Func<QplayerDbContext> dbFactory, string cacheDir, ILogger? logger = null)
    {
        _dbFactory = dbFactory;
        _cacheDir = cacheDir;
        _logger = logger;
        Directory.CreateDirectory(_cacheDir);
    }

    /// <summary>Cache-relative file name for a media id.</summary>
    public string GetThumbnailPath(int mediaId) => Path.Combine(_cacheDir, $"{mediaId}.jpg");

    private string GetLegacyPngPath(int mediaId) => Path.Combine(_cacheDir, $"{mediaId}.png");

    /// <summary>Path of an existing thumbnail row, or null.</summary>
    public async Task<string?> GetExistingAsync(int mediaId, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var thumb = await db.Thumbnails.AsNoTracking()
            .FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
        return thumb is not null && File.Exists(thumb.Path) ? thumb.Path : null;
    }

    /// <summary>
    /// Ensures a thumbnail exists for the media file. Re-uses the cached row when the file
    /// was not modified since; otherwise extracts a new frame.
    /// </summary>
    public async Task<string?> EnsureThumbnailAsync(int mediaId, string videoPath, IThumbnailExtractor? extractor,
        CancellationToken ct = default)
    {
        var mediaLock = _mediaLocks.GetOrAdd(mediaId, static _ => new SemaphoreSlim(1, 1));
        await mediaLock.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory();
            var media = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == mediaId, ct);
            if (media is null) return null;

            var thumb = await db.Thumbnails.FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
            if (thumb is not null && !string.IsNullOrEmpty(thumb.Path) && File.Exists(thumb.Path))
            {
                var fileModified = File.GetLastWriteTimeUtc(videoPath);
                if (thumb.CreatedAt >= fileModified.AddSeconds(-2)) return thumb.Path;
            }

            if (thumb is not null && string.IsNullOrEmpty(thumb.Path) &&
                thumb.CreatedAt > DateTime.UtcNow.AddMinutes(-5))
            {
                return null;
            }

            if (extractor is null) return null;

            var output = GetThumbnailPath(mediaId);
            var temp = Path.Combine(_cacheDir, $".{mediaId}.{Guid.NewGuid():N}.tmp.jpg");
            try
            {
                var ok = extractor.ExtractThumbnail(videoPath, temp);
                if (!ok || !File.Exists(temp))
                {
                    await RecordFailureAsync(db, thumb, mediaId, preserveExisting: File.Exists(output), ct);
                    return File.Exists(output) ? output : null;
                }

                File.Move(temp, output, overwrite: true);
                if (thumb is null)
                {
                    thumb = new Thumbnail { MediaId = mediaId, Path = output, Source = "frame", CreatedAt = DateTime.UtcNow };
                    db.Thumbnails.Add(thumb);
                }
                else
                {
                    thumb.Path = output;
                    thumb.Source = "frame";
                    thumb.CreatedAt = DateTime.UtcNow;
                }
                await db.SaveChangesAsync(ct);
                return output;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Thumbnail extraction failed for {Video}", videoPath);
                try
                {
                    await RecordFailureAsync(db, thumb, mediaId, preserveExisting: File.Exists(output), ct);
                }
                catch (Exception recordEx)
                {
                    _logger?.LogDebug(recordEx, "Could not record thumbnail failure for media {MediaId}", mediaId);
                }
                return File.Exists(output) ? output : null;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) { _logger?.LogDebug(ex, "Could not remove thumbnail temp file {Path}", temp); }
            }
        }
        finally
        {
            mediaLock.Release();
        }
    }

    private static async Task RecordFailureAsync(QplayerDbContext db, Thumbnail? thumb, int mediaId,
        bool preserveExisting, CancellationToken ct)
    {
        if (preserveExisting) return;
        if (thumb is null)
        {
            db.Thumbnails.Add(new Thumbnail
            {
                MediaId = mediaId,
                Path = string.Empty,
                Source = "failed",
                CreatedAt = DateTime.UtcNow
            });
        }
        else
        {
            thumb.Path = string.Empty;
            thumb.Source = "failed";
            thumb.CreatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task InvalidateThumbnailAsync(int mediaId, CancellationToken ct = default)
    {
        var mediaLock = _mediaLocks.GetOrAdd(mediaId, static _ => new SemaphoreSlim(1, 1));
        await mediaLock.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory();
            var rows = await db.Thumbnails.Where(x => x.MediaId == mediaId).ToListAsync(ct);
            if (rows.Count > 0)
            {
                db.Thumbnails.RemoveRange(rows);
                await db.SaveChangesAsync(ct);
            }

            try
            {
                var file = GetThumbnailPath(mediaId);
                if (File.Exists(file)) File.Delete(file);
                var legacy = GetLegacyPngPath(mediaId);
                if (File.Exists(legacy)) File.Delete(legacy);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not delete thumbnail for media {MediaId}", mediaId);
            }
        }
        finally
        {
            mediaLock.Release();
        }
    }

    public async Task DeleteThumbnailForMediaAsync(int mediaId, CancellationToken ct = default)
    {
        await InvalidateThumbnailAsync(mediaId, ct);
    }

    /// <summary>Deletes cache files for removed media without opening another DbContext.</summary>
    public void DeleteCacheFiles(IEnumerable<int> mediaIds)
    {
        foreach (var id in mediaIds)
        {
            try
            {
                var file = GetThumbnailPath(id);
                if (File.Exists(file)) File.Delete(file);
                var legacy = GetLegacyPngPath(id);
                if (File.Exists(legacy)) File.Delete(legacy);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Could not delete thumbnail cache for media {MediaId}", id);
            }
        }
    }

    /// <summary>Removes cache files that no longer have a media row.</summary>
    public async Task CleanupOrphanFilesAsync(CancellationToken ct = default)
    {
        HashSet<int> live;
        await using (var db = _dbFactory())
            live = (await db.MediaFiles.AsNoTracking().Select(x => x.Id).ToListAsync(ct)).ToHashSet();

        foreach (var file in Directory.EnumerateFiles(_cacheDir, "*.jpg")
                     .Concat(Directory.EnumerateFiles(_cacheDir, "*.png")))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file);
            if (!int.TryParse(name, out var id) || !live.Contains(id))
            {
                try { File.Delete(file); }
                catch (Exception ex) { _logger?.LogDebug(ex, "Could not delete orphan thumbnail {Path}", file); }
            }
        }
    }
}
