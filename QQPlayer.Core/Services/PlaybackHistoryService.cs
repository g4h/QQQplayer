using Microsoft.EntityFrameworkCore;
using QQPlayer.Data;
using QQPlayer.Data.Entities;

namespace QQPlayer.Core.Services;

/// <summary>Playback progress persistence (SQLite-managed resume points).</summary>
public sealed class PlaybackHistoryService : IPlaybackProgressStore
{
    private readonly Func<QplayerDbContext> _dbFactory;

    public PlaybackHistoryService(Func<QplayerDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    Task<double?> IPlaybackProgressStore.GetResumePointAsync(string key, CancellationToken ct)
    {
        if (!int.TryParse(key, out var id) || id <= 0) return Task.FromResult<double?>(null);
        return GetResumePointAsync(id, ct);
    }

    Task IPlaybackProgressStore.OnPlaybackStartedAsync(string key, double startPosition, CancellationToken ct) =>
        Task.CompletedTask;

    Task IPlaybackProgressStore.SaveProgressAsync(string key, double position, double duration, bool paused, CancellationToken ct)
    {
        if (!int.TryParse(key, out var id) || id <= 0) return Task.CompletedTask;
        return SaveProgressAsync(id, position, duration, ct);
    }

    Task IPlaybackProgressStore.OnPlaybackStoppedAsync(string key, double position, double duration, bool completed, CancellationToken ct)
    {
        if (!int.TryParse(key, out var id) || id <= 0) return Task.CompletedTask;
        return completed ? MarkCompletedAsync(id, duration, ct) : SaveProgressAsync(id, position, duration, ct);
    }

    public async Task<PlaybackHistory?> GetAsync(int mediaId, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        return await db.PlaybackHistories.AsNoTracking()
            .FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
    }

    /// <summary>Resume point in seconds, or null when the file should start from zero.</summary>
    public async Task<double?> GetResumePointAsync(int mediaId, CancellationToken ct = default)
    {
        var h = await GetAsync(mediaId, ct);
        return h is null ? null : Policies.ResumePolicy.GetResumePoint(h.Position, h.Duration, h.Completed);
    }

    /// <summary>Periodic save (about every 5s) while playing. Upserts the single row per file.</summary>
    public async Task SaveProgressAsync(int mediaId, double position, double duration, CancellationToken ct = default)
    {
        if (position < 0) return;
        await using var db = _dbFactory();
        var row = await db.PlaybackHistories.FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
        if (row is null)
        {
            row = new PlaybackHistory { MediaId = mediaId, Position = position, Duration = duration, Completed = false };
            db.PlaybackHistories.Add(row);
        }
        else
        {
            row.Position = position;
            row.Duration = duration;
            row.Completed = false;
        }
        row.LastPlayedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Marks the file as fully watched (resume no longer offered).</summary>
    public async Task MarkCompletedAsync(int mediaId, double duration, CancellationToken ct = default)
    {
        await SetCompletedAsync(mediaId, true, duration, ct);
    }

    /// <summary>Sets the completed (watched) state for a media file.</summary>
    public async Task SetCompletedAsync(int mediaId, bool completed, double duration = 0, CancellationToken ct = default)
    {
        if (mediaId <= 0) return;
        await using var db = _dbFactory();
        var row = await db.PlaybackHistories.FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
        if (row is null)
        {
            if (completed)
            {
                if (duration <= 0)
                {
                    var media = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == mediaId, ct);
                    duration = media?.Duration ?? 0;
                }
                row = new PlaybackHistory { MediaId = mediaId, Position = duration, Duration = duration, Completed = true, LastPlayedAt = DateTime.Now };
                db.PlaybackHistories.Add(row);
                await db.SaveChangesAsync(ct);
            }
        }
        else
        {
            row.Completed = completed;
            if (completed)
            {
                if (duration > 0) row.Duration = duration;
                row.Position = row.Duration;
            }
            else
            {
                row.Position = 0;
            }
            row.LastPlayedAt = DateTime.Now;
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Removes a file's history (file deleted from library).</summary>
    public async Task DeleteAsync(int mediaId, CancellationToken ct = default)
    {
        await using var db = _dbFactory();
        var row = await db.PlaybackHistories.FirstOrDefaultAsync(x => x.MediaId == mediaId, ct);
        if (row is not null)
        {
            db.PlaybackHistories.Remove(row);
            await db.SaveChangesAsync(ct);
        }
    }
}
