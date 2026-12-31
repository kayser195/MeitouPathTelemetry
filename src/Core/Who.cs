using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// Who asked for a path, as the movement system's <c>SubmitPath</c> knew it on the main thread just before it submitted the request: the
/// character's name, race, squad, whether it is a player character, its task (<c>CharacterHot.Task</c>), the AI's running task row, target and
/// site (<c>CharacterCold.Running</c>, when set), and its slot and generation. Immutable; the strings are the game's own, referenced.
/// </summary>
sealed record WhoInfo(string Name, string Race, int Squad, bool Player, string Task, string? Row, string? Target, string? Site, int Slot,
    int Generation)
{
    /// <summary>"Name (race, squad 12, GoTo, row X, target Y, site Z)" with the parts that are known.</summary>
    public string Describe() =>
        $"{(Player ? "player " : "")}{Name} ({Race}, squad {Squad}, {Task}{(Row is null ? "" : $", task {Row}")}{(Target is null ? "" : $", target {Target}")}"
        + $"{(Site is null ? "" : $", site {Site}")})";

    /// <summary>The short form kept per hotspot and repeat line: name, race, squad.</summary>
    public string Short => $"{(Player ? "player " : "")}{Name} ({Race}, squad {Squad})";
}

/// <summary>
/// The last <see cref="WhoInfo"/> per character slot. Written by <c>SubmitPath</c> on the main thread before the request is queued (the queue's
/// lock publishes it to the path thread that takes the request); read by path threads through the request's <see cref="CharacterId"/>. An array
/// of immutable references: a reader sees an older or a newer entry, never a torn one, and checks the generation.
/// </summary>
sealed class WhoTable
{
    WhoInfo?[] _slots = new WhoInfo?[256];

    public void Set(int slot, WhoInfo who)
    {
        var a = _slots;
        if (slot >= a.Length)
        {
            var b = new WhoInfo?[Math.Max(slot + 1, a.Length * 2)];
            Array.Copy(a, b, a.Length);
            a = b;
        }
        a[slot] = who;
        Volatile.Write(ref _slots, a);
    }

    public WhoInfo? Get(int slot) => slot >= 0 && Volatile.Read(ref _slots) is var a && slot < a.Length ? Volatile.Read(ref a[slot]) : null;

    public WhoInfo? Get(CharacterId id) => Get(id.Slot) is { } w && w.Generation == id.Generation ? w : null;

    public void Clear() => Volatile.Write(ref _slots, new WhoInfo?[256]);
}

/// <summary>
/// One distinct repeating request (start and goal rounded to 10 units, radius to 0.1, door rule) that hit the search limit or found no path:
/// counts, game time, results, polygons, time, who asked (up to <see cref="MaxNames"/> names with their own counts), and the goal-pocket hint
/// worked out once, when the pair is asked a second time.
/// </summary>
sealed class RepeatEntry(Vector3 from, Vector3 to, float radius, bool doorsClosed)
{
    public const int MaxNames = 3, MaxGaps = 64;

    public readonly Vector3 From = from, To = to;
    public readonly float Radius = radius;
    public readonly bool DoorsClosed = doorsClosed;
    public long Count, LimitHits, NoPath, Polygons, Ticks, Remembered, Direct;
    public readonly long[] Outcomes = new long[4];
    public double FirstSecond = double.NaN, LastSecond = double.NaN;
    public long FirstMinute = long.MaxValue, LastMinute = long.MinValue;
    public readonly List<double> Gaps = [];
    public readonly List<(WhoInfo Who, long Count)> Names = [];
    public long OtherNames;
    public string? Pocket;
    public bool PocketAsked;

    /// <summary>The gap between asks in game seconds: median, least and mean (NaN with fewer than two asks).</summary>
    public (double Median, double Min, double Mean) Spacing()
    {
        if (Gaps.Count == 0) return (double.NaN, double.NaN, double.NaN);
        var g = Gaps.OrderBy(x => x).ToList();
        return (g[g.Count / 2], g[0], Count > 1 ? (LastSecond - FirstSecond) / (Count - 1) : double.NaN);
    }
}

/// <summary>
/// The repeating requests: every path request that hit the search limit or found no path (unreachable or not found), grouped by
/// <see cref="RepeatEntry"/>'s key. At most <see cref="MaxPairs"/> pairs (later new pairs only counted). Path threads; one lock (such requests
/// are a few per second at most).
/// </summary>
sealed class RepeatTable
{
    public const int MaxPairs = 4096;
    public const float Round = 10;

    /// <summary>Goal-pocket hints worked out per game minute at most (each one floods up to 300 polygons on the path thread).</summary>
    public const int PocketsPerMinute = 20;

    readonly object _gate = new();
    readonly Dictionary<(int, int, int, int, int, int, int, bool), RepeatEntry> _pairs = [];
    long _overflow, _total, _pocketMinute = long.MinValue, _pocketsSkipped, _pocketTicks, _pockets;
    int _pocketsThisMinute;

    /// <summary>Hints left out by <see cref="PocketsPerMinute"/>, hints worked out, and the time they took (Stopwatch ticks).</summary>
    public (long Done, long Skipped, long Ticks) Pockets { get { lock (_gate) return (_pockets, _pocketsSkipped, _pocketTicks); } }

    public long Overflow { get { lock (_gate) return _overflow; } }

    public long Total { get { lock (_gate) return _total; } }

    public int Count { get { lock (_gate) return _pairs.Count; } }

    static int R(float v) => (int)MathF.Round(v / Round);

    /// <summary>
    /// Adds one request; <paramref name="pocket"/> is asked for once per pair, when it is asked a second time (it searches the navmesh a little;
    /// one-off failures never pay for it), at most <see cref="PocketsPerMinute"/> a game minute, and returns null when it cannot say. Returns the
    /// entry, or null when the table is full.
    /// </summary>
    public RepeatEntry? Add(in PathRecord p, double second, long minute, Func<string?>? pocket)
    {
        var key = (R(p.From.X), R(p.From.Y), R(p.From.Z), R(p.To.X), R(p.To.Y), R(p.To.Z), (int)MathF.Round(p.Radius * 10), p.DoorsClosed);
        RepeatEntry? e;
        bool ask = false;
        lock (_gate)
        {
            _total++;
            if (!_pairs.TryGetValue(key, out e))
            {
                if (_pairs.Count >= MaxPairs)
                {
                    _overflow++;
                    return null;
                }
                var round = new Vector3(key.Item1, key.Item2, key.Item3) * Round;
                var roundTo = new Vector3(key.Item4, key.Item5, key.Item6) * Round;
                _pairs[key] = e = new RepeatEntry(round, roundTo, key.Item7 / 10f, p.DoorsClosed);
            }
            e.Count++;
            if (p.LimitHit) e.LimitHits++;
            if (p.Outcome is Outcome.Unreachable or Outcome.NotFound) e.NoPath++;
            e.Outcomes[(int)p.Outcome]++;
            e.Polygons += p.Polygons;
            e.Ticks += p.Ticks;
            if (p.Remembered) e.Remembered++;
            if (!double.IsNaN(e.LastSecond) && e.Gaps.Count < RepeatEntry.MaxGaps) e.Gaps.Add(Math.Max(0, second - e.LastSecond));
            if (double.IsNaN(e.FirstSecond)) e.FirstSecond = second;
            e.LastSecond = second;
            e.FirstMinute = Math.Min(e.FirstMinute, minute);
            e.LastMinute = Math.Max(e.LastMinute, minute);
            if (p.Who is { } who)
            {
                int i = e.Names.FindIndex(n => n.Who.Name == who.Name && n.Who.Squad == who.Squad);
                if (i >= 0) e.Names[i] = (who, e.Names[i].Count + 1);
                else if (e.Names.Count < RepeatEntry.MaxNames) e.Names.Add((who, 1));
                else e.OtherNames++;
            }
            else e.Direct++;
            if (pocket is not null && e.Count >= 2 && !e.PocketAsked)
            {
                if (minute != _pocketMinute) (_pocketMinute, _pocketsThisMinute) = (minute, 0);
                if (_pocketsThisMinute < PocketsPerMinute)
                {
                    _pocketsThisMinute++;
                    e.PocketAsked = ask = true;
                }
                else _pocketsSkipped++;
            }
        }
        if (ask)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            string? hint = pocket!();
            long took = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            lock (_gate)
            {
                e.Pocket = hint;
                _pockets++;
                _pocketTicks += took;
            }
        }
        return e;
    }

    /// <summary>The pairs asked at least <paramref name="least"/> times, most first (then most polygons).</summary>
    public List<RepeatEntry> Top(int n, int least = 2)
    {
        lock (_gate) return [.. _pairs.Values.Where(e => e.Count >= least).OrderByDescending(e => e.Count).ThenByDescending(e => e.Polygons).Take(n)];
    }

    public void Clear()
    {
        lock (_gate)
        {
            _pairs.Clear();
            _overflow = _total = _pocketsSkipped = _pocketTicks = _pockets = 0;
            _pocketMinute = long.MinValue;
            _pocketsThisMinute = 0;
        }
    }
}

/// <summary>
/// One game second of the path queue: the most requests waiting (<c>PathService.Pending</c> right after each submit and at the end of each
/// tick), the submits from <c>MovementSystem.SubmitPath</c>, and how many of them followed a repath command.
/// </summary>
readonly record struct QueueSecond(long Second, long Minute, int Peak, int Submits, int FromRepath);

/// <summary>A game second with more than <see cref="QueueTimeline.BurstAt"/> requests waiting: where the submits came from.</summary>
readonly record struct QueueBurst(long Second, long Minute, int Peak, int Submits, int FromRepath, int RepathCommands, string Zones, string Tasks);

/// <summary>
/// One repath command (<c>MovementSystem.Repath</c>, sent by the client's navmesh streamer when zones finish building): when, how many zones
/// it named (0: every walker), how many walkers it marked to ask again, how many of those did (their next submit), and the queue then.
/// </summary>
sealed class RepathRecord(long tick, long minute, int zones, int marked, int pending)
{
    public readonly long Tick = tick, Minute = minute;
    public readonly int Zones = zones, Marked = marked, PendingBefore = pending;
    public int Resubmitted;
}

/// <summary>
/// The path queue over game time: one <see cref="QueueSecond"/> per game second (the last <see cref="Seconds"/>), the bursts, the repath
/// commands, and the submits each command caused. The main thread writes it (SubmitPath and Repath run in the movement system's serial
/// scheduling, the sampler at the end of the tick); the report reads it under the lock.
/// </summary>
sealed class QueueTimeline
{
    public const int BurstAt = 50, Seconds = 7200, MaxRepaths = 2000;

    readonly object _gate = new();
    readonly Ring<QueueSecond> _seconds = new(Seconds);
    readonly List<RepathRecord> _repaths = [];
    readonly Dictionary<string, int> _zones = [], _tasks = [];
    long _second = -1, _minute;
    int _peak, _submits, _fromRepath, _commands;
    int[] _mark = new int[256];
    long _totalSubmits, _totalFromRepath, _repathsDropped, _marked;
    int _maxPeak;

    public SlicedLog<QueueBurst> Bursts { get; }

    public QueueTimeline(Func<long> minute) => Bursts = new SlicedLog<QueueBurst>(500, minute) { Limit = 100 };

    public (long Submits, long FromRepath, int MaxPeak, long RepathsDropped, long Marked) Totals
    {
        get { lock (_gate) return (_totalSubmits, _totalFromRepath, Math.Max(_maxPeak, _peak), _repathsDropped, _marked); }
    }

    /// <summary>A submit by <c>SubmitPath</c> for <paramref name="slot"/>, with the queue as it stands after it; true when a repath marked it.</summary>
    public bool Submit(long second, long minute, int slot, int pending, string zone, string task)
    {
        lock (_gate)
        {
            Roll(second, minute);
            _peak = Math.Max(_peak, pending);
            _submits++;
            _totalSubmits++;
            _zones[zone] = _zones.GetValueOrDefault(zone) + 1;
            _tasks[task] = _tasks.GetValueOrDefault(task) + 1;
            if (slot < 0 || slot >= _mark.Length || _mark[slot] == 0) return false;

            int index = _mark[slot] - 1;
            _mark[slot] = 0;
            if (index < _repaths.Count) _repaths[index].Resubmitted++;
            _fromRepath++;
            _totalFromRepath++;
            return true;
        }
    }

    /// <summary>The queue at the end of a tick (no submit needed).</summary>
    public void Observe(long second, long minute, int pending)
    {
        lock (_gate)
        {
            Roll(second, minute);
            _peak = Math.Max(_peak, pending);
        }
    }

    /// <summary>A repath command marked <paramref name="slots"/> to ask again.</summary>
    public void Repath(long tick, long second, long minute, int zones, IReadOnlyList<int> slots, int pending)
    {
        lock (_gate)
        {
            Roll(second, minute);
            _commands++;
            _marked += slots.Count;
            if (_repaths.Count >= MaxRepaths)
            {
                _repathsDropped++;
                foreach (int s in slots)
                    if (s < _mark.Length) _mark[s] = 0;
                return;
            }
            _repaths.Add(new RepathRecord(tick, minute, zones, slots.Count, pending));
            int index = _repaths.Count;
            foreach (int s in slots)
            {
                if (s >= _mark.Length) Array.Resize(ref _mark, Math.Max(s + 1, _mark.Length * 2));
                _mark[s] = index;
            }
        }
    }

    void Roll(long second, long minute)
    {
        if (second == _second) return;
        if (_second >= 0)
        {
            _seconds.Add(new QueueSecond(_second, _minute, _peak, _submits, _fromRepath));
            _maxPeak = Math.Max(_maxPeak, _peak);
            if (_peak > BurstAt)
                Bursts.Add(new QueueBurst(_second, _minute, _peak, _submits, _fromRepath, _commands, Top(_zones), Top(_tasks)));
        }
        _second = second;
        _minute = minute;
        _peak = _submits = _fromRepath = _commands = 0;
        _zones.Clear();
        _tasks.Clear();
    }

    static string Top(Dictionary<string, int> counts) =>
        counts.Count == 0 ? "-" : string.Join(", ", counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(3).Select(p => $"{p.Key} x{p.Value}"));

    /// <summary>The seconds kept, the second being counted included.</summary>
    public List<QueueSecond> SecondsKept()
    {
        lock (_gate)
        {
            var list = _seconds.Snapshot();
            if (_second >= 0) list.Add(new QueueSecond(_second, _minute, _peak, _submits, _fromRepath));
            return list;
        }
    }

    public List<RepathRecord> Repaths()
    {
        lock (_gate) return [.. _repaths];
    }

    public void Clear()
    {
        lock (_gate)
        {
            _seconds.Clear();
            _repaths.Clear();
            _zones.Clear();
            _tasks.Clear();
            _second = -1;
            _peak = _submits = _fromRepath = _commands = 0;
            Array.Clear(_mark);
            _totalSubmits = _totalFromRepath = _repathsDropped = _marked = 0;
            _maxPeak = 0;
            Bursts.Clear();
        }
    }

    /// <summary>A zone's name for the burst lines.</summary>
    public static string ZoneName(Vector3 at) => WorldLayout.ZoneOf(at.X, at.Z).ToString() ?? "?";
}

/// <summary>
/// What a movement probe copies at a block limit or a given-up walk (the walker's own state, read in the movement phase while the game hands it
/// over): the sampler works out the rest at the end of the same tick, in the serial phase (<see cref="BlockDetail"/>).
/// </summary>
readonly record struct BlockCapture(MoveEvent Kind, int Slot, int Generation, string Name, string Race, int Squad, bool Player, long Tick, long Minute,
    Vector3 At, Vector2 Goal, float Radius, int Cursor, int PathLength, int Exact, Vector3[] Window, int WindowStart, Vector2? Step, long StepTick,
    byte Task, string? Row, int TargetSlot, int TargetGeneration, string? Site, int Count);

/// <summary>One block detail line as the report shows it: the capture and what the sampler found, with the items it could not read.</summary>
readonly record struct BlockDetail(BlockCapture Capture, string Detail, string Skipped);
