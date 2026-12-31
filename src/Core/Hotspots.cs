using System.Numerics;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// The kinds of event the hotspot map clusters.
/// </summary>
enum HotKind
{
    /// <summary>A path request whose search hit the iteration limit (at its start).</summary>
    LimitHit,
    /// <summary>A block limit passed (navmesh or provisional part).</summary>
    BlockLimit,
    /// <summary>A blocked walk given up.</summary>
    GiveUp,
    /// <summary>No path found for a walk (NPC or player; a follower's included).</summary>
    NoPath,
    /// <summary>A player's move order held or dropped.</summary>
    Order,
    /// <summary>A walker making no progress (the sampler, after its rules).</summary>
    Stuck,
    /// <summary>A squad member separated from its moving leader.</summary>
    Separation,
}

/// <summary>
/// One cell of the hotspot map as the report shows it.
/// </summary>
sealed record HotspotView(long Key, Vector2 Centre, long Total, long[] Counts, long FirstMinute, long LastMinute, int Characters, bool CharactersCapped,
    int Squads, bool SquadsCapped, IReadOnlyList<HotspotCharacter> Named);

/// <summary>
/// One character's events in one hotspot cell: name, race, squad, player or not, counts by kind, first and last game minute.
/// </summary>
sealed record HotspotCharacter(string Name, string Race, int Squad, bool Player, long[] Counts, long FirstMinute, long LastMinute)
{
    public long Total => Counts.Sum();
}

/// <summary>
/// The busiest cell of one game minute.
/// </summary>
readonly record struct MinuteHotspot(long Minute, long Key, Vector2 Centre, int Count, int Events);

/// <summary>
/// Events clustered into square cells (<see cref="CellSize"/> units, so a zone holds many) with counts by kind, the first and last game minute,
/// and the distinct characters and squads seen there (each set capped at <see cref="DistinctCap"/>). Bounded: at most <see cref="MaxCells"/>
/// cells, later new cells only counted (<see cref="Overflow"/>). Also keeps the busiest cell of each game minute (the last 720). Written from any
/// thread (path threads, the movement phase, the sampler); events are rare (tens per minute), so one lock guards it.
/// </summary>
sealed class HotspotMap
{
    public const float CellSize = 200;
    public const int MaxCells = 4096, DistinctCap = 64, NamedCap = 5;

    sealed class Cell
    {
        public readonly long[] Counts = new long[KindCount];
        public long First = long.MaxValue, Last = long.MinValue;
        public readonly HashSet<string> Characters = [];
        public readonly HashSet<int> Squads = [];
        public bool CharactersCapped, SquadsCapped;
        public readonly List<Named> Named = [];
    }

    sealed class Named(string name, string race, int squad, bool player)
    {
        public readonly string Name = name, Race = race;
        public readonly int Squad = squad;
        public readonly bool Player = player;
        public readonly long[] Counts = new long[KindCount];
        public long First = long.MaxValue, Last = long.MinValue;
    }

    static readonly int KindCount = Enum.GetValues<HotKind>().Length;

    readonly object _gate = new();
    readonly Dictionary<long, Cell> _cells = [];
    readonly Dictionary<long, int> _thisMinute = [];
    readonly Ring<MinuteHotspot> _minutes = new(720);
    long _minute = -1, _overflow, _total;
    int _minuteEvents;

    /// <summary>
    /// Events whose cell was new while the map was full (counted, not placed).
    /// </summary>
    public long Overflow { get { lock (_gate) return _overflow; } }

    public long Total { get { lock (_gate) return _total; } }

    public int CellCount { get { lock (_gate) return _cells.Count; } }

    public static long KeyOf(float x, float z) => ((long)MathF.Floor(x / CellSize) << 32) ^ (uint)(int)MathF.Floor(z / CellSize);

    public static Vector2 CentreOf(long key) => new(((int)(key >> 32) + 0.5f) * CellSize, ((int)(uint)key + 0.5f) * CellSize);

    /// <summary>
    /// Adds one event at (<paramref name="x"/>, <paramref name="z"/>) in game minute <paramref name="minute"/>; <paramref name="who"/> (a name, or
    /// null for a path request, which knows no character) and <paramref name="squad"/> (below 0: none) count toward the distinct sets.
    /// </summary>
    public void Add(HotKind kind, float x, float z, long minute, string? who, int squad, string? race = null, bool player = false)
    {
        if (!float.IsFinite(x) || !float.IsFinite(z)) return;

        long key = KeyOf(x, z);
        lock (_gate)
        {
            _total++;
            Roll(minute);
            minute = Math.Max(minute, _minute);
            _thisMinute[key] = _thisMinute.GetValueOrDefault(key) + 1;
            _minuteEvents++;

            if (!_cells.TryGetValue(key, out var cell))
            {
                if (_cells.Count >= MaxCells)
                {
                    _overflow++;
                    return;
                }
                _cells[key] = cell = new Cell();
            }

            cell.Counts[(int)kind]++;
            cell.First = Math.Min(cell.First, minute);
            cell.Last = Math.Max(cell.Last, minute);
            if (who is not null)
            {
                if (cell.Characters.Count < DistinctCap) cell.Characters.Add(who);
                else cell.CharactersCapped |= !cell.Characters.Contains(who);
                var named = cell.Named.Find(n => n.Name == who && n.Squad == squad);
                if (named is null && cell.Named.Count < NamedCap) cell.Named.Add(named = new Named(who, race ?? "", squad, player));
                if (named is not null)
                {
                    named.Counts[(int)kind]++;
                    named.First = Math.Min(named.First, minute);
                    named.Last = Math.Max(named.Last, minute);
                }
            }
            if (squad >= 0)
            {
                if (cell.Squads.Count < DistinctCap) cell.Squads.Add(squad);
                else cell.SquadsCapped |= !cell.Squads.Contains(squad);
            }
        }
    }

    /// <summary>
    /// Closes the minute being counted when a later one starts (under the lock).
    /// </summary>
    void Roll(long minute)
    {
        // An event placed late (a path thread that read the minute just before it changed) counts in the minute being counted, never reopens
        // an older one.
        if (minute <= _minute) return;
        if (_minute >= 0 && _thisMinute.Count > 0) _minutes.Add(Busiest());
        _thisMinute.Clear();
        _minuteEvents = 0;
        _minute = minute;
    }

    MinuteHotspot Busiest()
    {
        long best = 0;
        int count = -1;
        foreach (var (key, n) in _thisMinute)
            if (n > count || n == count && key < best) (best, count) = (key, n);
        return new MinuteHotspot(_minute, best, CentreOf(best), count, _minuteEvents);
    }

    /// <summary>
    /// The <paramref name="n"/> cells with the most events, most first (ties: the earlier first minute).
    /// </summary>
    public List<HotspotView> Top(int n)
    {
        lock (_gate)
        {
            return [.. _cells.Select(p => View(p.Key, p.Value)).OrderByDescending(v => v.Total).ThenBy(v => v.FirstMinute).ThenBy(v => v.Key).Take(n)];
        }
    }

    /// <summary>
    /// The busiest cell of each game minute, oldest first, the minute being counted included.
    /// </summary>
    public List<MinuteHotspot> ByMinute()
    {
        lock (_gate)
        {
            var list = _minutes.Snapshot().ToList();
            if (_minute >= 0 && _thisMinute.Count > 0) list.Add(Busiest());
            return list;
        }
    }

    static HotspotView View(long key, Cell c) => new(key, CentreOf(key), c.Counts.Sum(), (long[])c.Counts.Clone(), c.First, c.Last, c.Characters.Count,
        c.CharactersCapped, c.Squads.Count, c.SquadsCapped,
        [.. c.Named.Select(n => new HotspotCharacter(n.Name, n.Race, n.Squad, n.Player, (long[])n.Counts.Clone(), n.First, n.Last)).OrderByDescending(n => n.Total)]);

    public void Clear()
    {
        lock (_gate)
        {
            _cells.Clear();
            _thisMinute.Clear();
            _minutes.Clear();
            _minute = -1;
            _overflow = _total = 0;
            _minuteEvents = 0;
        }
    }
}

/// <summary>
/// A uniform random sample of at most <see cref="Capacity"/> of all the events offered in a session (reservoir sampling, Algorithm R), so a late
/// minute is as likely to show as an early one. Its own random generator (fixed seed), not the game's: it draws nothing the game sees. Any
/// thread; one lock (events are rare).
/// </summary>
sealed class Reservoir<T>
{
    readonly object _gate = new();
    readonly T[] _items;
    readonly int _seed;
    Random _random;
    long _seen;
    int _limit;

    public Reservoir(int capacity, int seed = 20261219)
    {
        _items = new T[capacity];
        _limit = capacity;
        _seed = seed;
        _random = new Random(seed);
    }

    public int Capacity => _items.Length;

    /// <summary>
    /// How many are kept at most (a setting, up to <see cref="Capacity"/>). Lowering it keeps the first entries of the sample, still uniform.
    /// </summary>
    public int Limit
    {
        get { lock (_gate) return _limit; }
        set { lock (_gate) _limit = Math.Clamp(value, 0, Capacity); }
    }

    public long Seen { get { lock (_gate) return _seen; } }

    public void Offer(in T item)
    {
        lock (_gate)
        {
            long index = _seen++;
            if (_limit == 0) return;
            if (index < _limit)
            {
                _items[index] = item;
                return;
            }

            long j = _random.NextInt64(index + 1);
            if (j < _limit) _items[j] = item;
        }
    }

    public List<T> Snapshot()
    {
        lock (_gate) return [.. _items.Take((int)Math.Min(_seen, _limit))];
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_items);
            _seen = 0;
            _random = new Random(_seed);
        }
    }
}
