using QQPlayer.Data.Entities;

namespace QQPlayer.Playback;

/// <summary>
/// Maintains the ordered list of media currently being played from (a directory, search
/// results or continue-watching shelf) and the current position. Prev/Next commands use
/// this queue so navigation follows the context the user launched from.
/// </summary>
public sealed class PlaybackQueueService
{
    private readonly object _gate = new();
    private List<MediaFile> _items = new();
    private int _index = -1;

    public void SetQueue(IReadOnlyList<MediaFile> items, int currentIndex)
    {
        lock (_gate)
        {
            _items = items.ToList();
            _index = Math.Clamp(currentIndex, -1, _items.Count - 1);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items = new List<MediaFile>();
            _index = -1;
        }
    }

    public MediaFile? Current()
    {
        lock (_gate)
            return _index >= 0 && _index < _items.Count ? _items[_index] : null;
    }

    public bool HasRelative(int delta)
    {
        lock (_gate)
        {
            var target = _index + delta;
            return target >= 0 && target < _items.Count;
        }
    }

    public MediaFile? GetRelative(int delta)
    {
        lock (_gate)
        {
            var target = _index + delta;
            if (target < 0 || target >= _items.Count) return null;
            _index = target;
            return _items[target];
        }
    }

    public bool TryLocate(MediaFile media)
    {
        if (media is null) return false;
        lock (_gate)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                if ((media.Id > 0 && item.Id == media.Id) ||
                    (!string.IsNullOrEmpty(media.ExternalId) &&
                     string.Equals(item.ExternalId, media.ExternalId, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(media.Path) &&
                     string.Equals(item.Path, media.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    _index = i;
                    return true;
                }
            }
        }
        return false;
    }
}
