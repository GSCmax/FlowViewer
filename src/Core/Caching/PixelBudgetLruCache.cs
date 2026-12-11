namespace FlowViewer.Core.Caching;

public sealed class PixelBudgetLruCache<TKey, TValue> where TKey : notnull
{
    private sealed record Item(TKey Key, TValue Value, long Bytes);

    private readonly Dictionary<TKey, LinkedListNode<Item>> _items = [];
    private readonly LinkedList<Item> _recency = new();
    private HashSet<TKey> _visible = [];

    public PixelBudgetLruCache(long budget)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        Budget = budget;
    }

    public long Budget { get; }
    public long Bytes { get; private set; }
    public int Count => _items.Count;

    public bool TryGet(TKey key, out TValue value)
    {
        if (!_items.TryGetValue(key, out var node))
        {
            value = default!;
            return false;
        }
        _recency.Remove(node);
        _recency.AddFirst(node);
        value = node.Value.Value;
        return true;
    }

    public void SetVisible(IEnumerable<TKey> keys)
    {
        _visible = keys.ToHashSet(_items.Comparer);
        Trim();
    }

    public void Put(TKey key, TValue value, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        long bytes = checked((long)width * height * 4);
        if (_items.TryGetValue(key, out var old))
            Remove(old);
        _items[key] = _recency.AddFirst(new Item(key, value, bytes));
        Bytes += bytes;
        Trim();
    }

    public void Clear()
    {
        _items.Clear();
        _recency.Clear();
        _visible.Clear();
        Bytes = 0;
    }

    private void Trim()
    {
        for (var node = _recency.Last; node is not null && Bytes > Budget;)
        {
            var previous = node.Previous;
            if (!_visible.Contains(node.Value.Key))
                Remove(node);
            node = previous;
        }
    }

    private void Remove(LinkedListNode<Item> node)
    {
        _items.Remove(node.Value.Key);
        _recency.Remove(node);
        Bytes -= node.Value.Bytes;
    }
}
