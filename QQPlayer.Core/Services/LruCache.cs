namespace QQPlayer.Core.Services;

/// <summary>Thread-safe LRU map. Capacity is in entries, not bytes.</summary>
public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _order;
    private readonly object _gate = new();

    private readonly record struct Entry(TKey Key, TValue Value);

    public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(comparer);
        _order = new LinkedList<Entry>();
    }

    public int Capacity => _capacity;

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                Touch(node);
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }
    }

    public bool Contains(TKey key)
    {
        lock (_gate) return _map.ContainsKey(key);
    }

    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = new Entry(key, value);
                Touch(existing);
                return;
            }

            var node = _order.AddLast(new Entry(key, value));
            _map[key] = node;
            while (_map.Count > _capacity)
            {
                var oldest = _order.First;
                if (oldest is null) break;
                _order.RemoveFirst();
                _map.Remove(oldest.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _order.Clear();
        }
    }

    private void Touch(LinkedListNode<Entry> node)
    {
        _order.Remove(node);
        _order.AddLast(node);
    }
}
