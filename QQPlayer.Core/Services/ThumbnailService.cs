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

    public ThumbnailService(Func<QplayerDbContext> dbFactory, string cacheDir, ILogger? logger = null)
    {
        _dbFactory = dbFactory;
        _cacheDir = cacheDir;
        _logger = logger;
        Directory.CreateDirectory(_cacheDir);
    }

    /// <summary>Cache-relative file name for a media id.</summary>
    public string GetThumbnailPath(int mediaId) => Path.Combine(_cacheDir, $"{mediaId}.png");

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
        await using var db = _dbFactory();
        var media = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == mediaId, ct);
        if (media is null) return null;

        var thumb = await db.Thumbnails.FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
        if (thumb is not null && File.Exists(thumb.Path))
        {
            // Fresh enough: file mtime matches when the thumbnail was made.
            var fileModified = File.GetLastWriteTimeUtc(videoPath);
            if (thumb.CreatedAt >= fileModified.AddSeconds(-2)) return thumb.Path;
        }

        if (extractor is null) return null;

        var output = GetThumbnailPath(mediaId);
        try
        {
            var ok = extractor.ExtractThumbnail(videoPath, output);
            if (!ok || !File.Exists(output))
            {
                // Record a placeholder so background generation won't retry forever.
                if (thumb is null)
                {
                    db.Thumbnails.Add(new Thumbnail { MediaId = mediaId, Path = string.Empty, Source = "none", CreatedAt = DateTime.UtcNow });
                    await db.SaveChangesAsync(ct);
                }
                return null;
            }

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
                if (thumb is null)
                {
                    db.Thumbnails.Add(new Thumbnail { MediaId = mediaId, Path = string.Empty, Source = "none", CreatedAt = DateTime.UtcNow });
                    await db.SaveChangesAsync(ct);
                }
            }
            catch
            {
            }
            return null;
        }
    }
}
