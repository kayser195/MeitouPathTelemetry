namespace MeitouPathTelemetry.Core;

/// <summary>
/// The first <see cref="Capacity"/> events of a session, kept; every later one only counted. Lock-free: a writer takes a slot with one
/// <see cref="Interlocked.Increment(ref int)"/> and marks it ready after writing, so a reader never sees a half-written entry. The cap can be
/// lowered or raised while running (<see cref="Limit"/>), never above <see cref="Capacity"/>.
/// </summary>
sealed class CappedLog<T> where T : struct
{
    readonly T[] _items;
    readonly int[] _ready;
    int _taken;
    long _offered;
    int _limit;

    public CappedLog(int capacity)
    {
        _items = new T[capacity];
        _ready = new int[capacity];
        _limit = capacity;
    }

    /// <summary>
    /// The most entries the log can hold.
    /// </summary>
    public int Capacity => _items.Length;

    /// <summary>
    /// The entries kept at most (a setting); 0 keeps none, only counts.
    /// </summary>
    public int Limit
    {
        get => Volatile.Read(ref _limit);
        set => Volatile.Write(ref _limit, Math.Clamp(value, 0, Capacity));
    }

    /// <summary>
    /// Every event offered, kept or not.
    /// </summary>
    public long Offered => Interlocked.Read(ref _offered);

    /// <summary>
    /// The events kept (entries still being written by another thread are not counted yet).
    /// </summary>
    public int Kept
    {
        get
        {
            int n = 0, end = Math.Min(Volatile.Read(ref _taken), Capacity);
            for (int i = 0; i < end; i++) n += Volatile.Read(ref _ready[i]);
            return n;
        }
    }

    /// <summary>
    /// The events offered but not kept.
    /// </summary>
    public long Dropped => Offered - Kept;

    /// <summary>
    /// Counts the event and keeps it while there is room. Returns whether it was kept.
    /// </summary>
    public bool Add(in T item)
    {
        Interlocked.Increment(ref _offered);
        if (Volatile.Read(ref _taken) >= Limit) return false;

        int slot = Interlocked.Increment(ref _taken) - 1;
        if (slot >= Limit) return false;

        _items[slot] = item;
        Volatile.Write(ref _ready[slot], 1);
        return true;
    }

    /// <summary>
    /// Counts an event without keeping it (event lines switched off).
    /// </summary>
    public void CountOnly() => Interlocked.Increment(ref _offered);

    /// <summary>
    /// The kept entries written so far, oldest first.
    /// </summary>
    public List<T> Snapshot()
    {
        int end = Math.Min(Volatile.Read(ref _taken), Capacity);
        var list = new List<T>(end);
        for (int i = 0; i < end; i++)
            if (Volatile.Read(ref _ready[i]) == 1) list.Add(_items[i]);
        return list;
    }

    /// <summary>
    /// Empties the log (for a new session; not atomic with writers).
    /// </summary>
    public void Clear()
    {
        Array.Clear(_ready);
        Interlocked.Exchange(ref _taken, 0);
        Interlocked.Exchange(ref _offered, 0);
    }
}

/// <summary>
/// A fixed-size ring that keeps the last <see cref="Capacity"/> values, overwriting the oldest. Single writer (the main thread's sampler), so no
/// locking; readers copy it with <see cref="Snapshot"/>.
/// </summary>
sealed class Ring<T>(int capacity)
{
    readonly T[] _items = new T[capacity];
    long _written;

    public int Capacity => _items.Length;

    /// <summary>
    /// Every value ever added.
    /// </summary>
    public long Written => Volatile.Read(ref _written);

    public void Add(T item)
    {
        _items[_written % _items.Length] = item;
        Volatile.Write(ref _written, _written + 1);
    }

    /// <summary>
    /// The values kept, oldest first.
    /// </summary>
    public List<T> Snapshot()
    {
        long w = Written;
        int n = (int)Math.Min(w, _items.Length);
        var list = new List<T>(n);
        for (long i = w - n; i < w; i++) list.Add(_items[i % _items.Length]);
        return list;
    }

    public void Clear() => Volatile.Write(ref _written, 0);
}

/// <summary>
/// The <see cref="Capacity"/> entries with the largest key seen. The common case (an entry below the current smallest kept) is one volatile read
/// and no lock; only a new top entry takes the lock.
/// </summary>
sealed class TopN<T>(int capacity) where T : struct
{
    readonly (long Key, T Item)[] _items = new (long, T)[capacity];
    readonly Lock _gate = new();
    int _count;
    long _floor = long.MinValue;

    public int Capacity => _items.Length;

    public void Offer(long key, in T item)
    {
        if (key <= Volatile.Read(ref _floor)) return;

        lock (_gate)
        {
            if (_count < _items.Length) _items[_count++] = (key, item);
            else
            {
                int low = 0;
                for (int i = 1; i < _count; i++)
                    if (_items[i].Key < _items[low].Key) low = i;
                if (key <= _items[low].Key) return;
                _items[low] = (key, item);
            }

            if (_count == _items.Length)
            {
                long min = long.MaxValue;
                for (int i = 0; i < _count; i++) min = Math.Min(min, _items[i].Key);
                Volatile.Write(ref _floor, min);
            }
        }
    }

    /// <summary>
    /// The kept entries, largest key first.
    /// </summary>
    public List<(long Key, T Item)> Snapshot()
    {
        lock (_gate) return [.. _items.Take(_count).OrderByDescending(e => e.Key)];
    }

    public void Clear()
    {
        lock (_gate)
        {
            _count = 0;
            Volatile.Write(ref _floor, long.MinValue);
        }
    }
}

/// <summary>
/// An event log that keeps lines from the whole session, not only its start: events are filed by game-time slice (<see cref="SliceMinutes"/>
/// game minutes), and when the log holds <see cref="Limit"/> lines a new one takes the place of the newest line of the fullest slice, if that
/// slice holds more than the new one's would after it. So a busy first minute cannot take every line: each slice keeps a share, and the share
/// shrinks evenly as the session grows. Any thread; one lock (event lines are rare: tens per minute). Same surface as <see cref="CappedLog{T}"/>.
/// </summary>
sealed class SlicedLog<T> where T : struct
{
    public const int SliceMinutes = 5;

    readonly object _gate = new();
    readonly SortedDictionary<long, List<T>> _slices = [];
    readonly Func<long> _minute;
    int _count, _limit;
    long _offered;

    /// <param name="capacity">The most lines it can be set to keep.</param>
    /// <param name="minute">The game minute an event happens in (read when it is added).</param>
    public SlicedLog(int capacity, Func<long> minute)
    {
        Capacity = capacity;
        _limit = capacity;
        _minute = minute;
    }

    public int Capacity { get; }

    /// <summary>The lines kept at most (a setting); 0 keeps none, only counts. Lowering it trims the fullest slices first.</summary>
    public int Limit
    {
        get { lock (_gate) return _limit; }
        set
        {
            lock (_gate)
            {
                _limit = Math.Clamp(value, 0, Capacity);
                while (_count > _limit) EvictFromFullest();
            }
        }
    }

    public long Offered { get { lock (_gate) return _offered; } }

    public int Kept { get { lock (_gate) return _count; } }

    public long Dropped => Offered - Kept;

    /// <summary>The slices that hold lines, and the lines in each (for the report's header).</summary>
    public int SliceCount { get { lock (_gate) return _slices.Count(s => s.Value.Count > 0); } }

    /// <summary>Counts the event and keeps it if its slice has room by the rule above. Returns whether it was kept.</summary>
    public bool Add(in T item)
    {
        long slice = Math.Max(0, _minute()) / SliceMinutes;
        lock (_gate)
        {
            _offered++;
            if (_limit == 0) return false;
            if (!_slices.TryGetValue(slice, out var list)) _slices[slice] = list = [];
            if (_count >= _limit)
            {
                var fullest = Fullest();
                if (fullest is null || fullest.Count <= list.Count + 1) return false;
                fullest.RemoveAt(fullest.Count - 1);
                _count--;
            }
            list.Add(item);
            _count++;
            return true;
        }
    }

    /// <summary>Counts an event without keeping it (event lines switched off).</summary>
    public void CountOnly()
    {
        lock (_gate) _offered++;
    }

    /// <summary>The kept lines in time order (by slice, then as they came).</summary>
    public List<T> Snapshot()
    {
        lock (_gate) return [.. _slices.Values.SelectMany(l => l)];
    }

    public void Clear()
    {
        lock (_gate)
        {
            _slices.Clear();
            _count = 0;
            _offered = 0;
        }
    }

    List<T>? Fullest()
    {
        List<T>? best = null;
        foreach (var l in _slices.Values)
            if (best is null || l.Count > best.Count) best = l;
        return best;
    }

    void EvictFromFullest()
    {
        var f = Fullest();
        if (f is null || f.Count == 0) return;
        f.RemoveAt(f.Count - 1);
        _count--;
    }
}
