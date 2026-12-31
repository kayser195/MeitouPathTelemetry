using System.Collections.Concurrent;
using System.Numerics;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// What separated a squad member from its leader, as far as the telemetry can tell (first match wins, in this order).
/// </summary>
enum SeparationCause
{
    /// <summary>A block limit was passed or a blocked walk given up in the 30 s before.</summary>
    Blocked,
    /// <summary>No path was found for it (unreachable at its size, or none) in the 30 s before.</summary>
    NoPath,
    /// <summary>It walks to a goal of its own (a walk whose goal is farther than the distance from the leader's): not following the leader.</summary>
    OwnWalk,
    /// <summary>Its path radius is larger than its leader's (it cannot take every gap the leader takes).</summary>
    Wider,
    /// <summary>Its top speed is below the leader's speed (it cannot keep up).</summary>
    Slower,
    /// <summary>It is doing something else (treating, fighting, picking up ...), not walking with the squad.</summary>
    Busy,
    /// <summary>None of the above seen: it fell behind while walking.</summary>
    FellBehind,
}

/// <summary>
/// The path radius classes the report ranks by (MeitouClient's <c>CombatSteering.Radius</c>: a human's footprint is 4).
/// </summary>
static class RadiusClass
{
    public static readonly string[] Names = ["human (<=5)", "medium (5-10)", "large (10-16)", "huge (>16)"];

    public static int Of(float radius) => radius <= 5 ? 0 : radius <= 10 ? 1 : radius <= 16 ? 2 : 3;

    public static string Name(float radius) => Names[Of(radius)];
}

/// <summary>
/// One separation: a member farther than the distance from its moving leader for the whole time (the record is made when that time is reached;
/// <see cref="Seconds"/> and <see cref="MaxDistance"/> are filled in when the separation ends).
/// </summary>
readonly record struct SeparationRecord(int Squad, bool PlayerSquad, string Leader, string LeaderRace, float LeaderRadius, string Member, string MemberRace,
    float MemberRadius, string MemberTask, float Distance, Vector3 MemberAt, Vector3 LeaderAt, string PathState, int Blocked, bool RecentBlock,
    bool RecentNoPath, bool Slower, SeparationCause Cause, long Tick, long Minute, float Seconds = 0, float MaxDistance = 0)
{
    public bool Wider => MemberRadius > LeaderRadius + 0.5f;
}

/// <summary>
/// The cohesion rule per squad member, apart from the world so it can be tested: a member counts as with its squad once seen within the distance
/// of its leader; a stretch begins when such a member is seen farther than the distance while the leader moves; it becomes a separation once it
/// lasted the needed ticks; it ends when the member is back within the distance, the leader stops moving, or the member leaves (another character
/// in the slot, dead, out of the squad). A member never seen near its leader (a guard at its post, a shopkeeper whose squad leader walks about)
/// never starts one, and after a stretch ends far away it starts no new one until it has been back.
/// </summary>
sealed class CohesionTracker
{
    public enum Step { None, Separated, Ended }

    int[] _generation = [];
    long[] _since = [];
    float[] _max = [];
    bool[] _separated = [];
    bool[] _together = [];

    /// <summary>
    /// Members separated now.
    /// </summary>
    public int SeparatedCount { get; private set; }

    /// <summary>
    /// One look at the member in <paramref name="slot"/>: <paramref name="far"/> when it is farther than the distance from its leader and the
    /// leader moves. <paramref name="held"/> is the stretch's length in ticks so far (Separated) or in all (Ended); <paramref name="maxDistance"/>
    /// the farthest it was in the stretch.
    /// </summary>
    public Step Observe(int slot, int generation, bool far, float distance, long tick, long need, out long held, out float maxDistance) =>
        Observe(slot, generation, far, !far && distance >= 0 ? true : (bool?)null, distance, tick, need, out held, out maxDistance);

    /// <summary>
    /// As above, with <paramref name="near"/> saying whether the member is within the distance whether or not the leader moves (null: not known,
    /// taken as not near).
    /// </summary>
    public Step Observe(int slot, int generation, bool far, bool? near, float distance, long tick, long need, out long held, out float maxDistance)
    {
        held = 0;
        maxDistance = 0;
        Grow(slot + 1);
        if (_generation[slot] != generation)
        {
            var ended = End(slot, tick, out held, out maxDistance);
            _generation[slot] = generation;
            _together[slot] = false;
            if (ended == Step.Ended) return ended;
        }

        if (near == true) _together[slot] = true;
        if (!far)
        {
            var step = End(slot, tick, out held, out maxDistance);
            if (near != true && step == Step.Ended) _together[slot] = false;   // ended because the leader stopped, the member still away
            return step;
        }

        if (_since[slot] == 0)
        {
            if (!_together[slot]) return Step.None;

            _since[slot] = Math.Max(tick, 1);
            _max[slot] = distance;
            return Step.None;
        }

        _max[slot] = MathF.Max(_max[slot], distance);
        if (_separated[slot] || tick - _since[slot] < need) return Step.None;

        _separated[slot] = true;
        SeparatedCount++;
        held = tick - _since[slot];
        maxDistance = _max[slot];
        return Step.Separated;
    }

    /// <summary>
    /// The member in <paramref name="slot"/> is gone from the look (not a member, dead, asleep): a stretch it was in ends.
    /// </summary>
    public Step Leave(int slot, long tick, out long held, out float maxDistance)
    {
        held = 0;
        maxDistance = 0;
        if (slot >= _since.Length) return Step.None;
        _together[slot] = false;
        return End(slot, tick, out held, out maxDistance);
    }

    /// <summary>
    /// The separations under way: slot, ticks so far, farthest.
    /// </summary>
    public IEnumerable<(int Slot, long Held, float Max)> Ongoing(long tick)
    {
        for (int i = 0; i < _separated.Length; i++)
            if (_separated[i]) yield return (i, tick - _since[i], _max[i]);
    }

    Step End(int slot, long tick, out long held, out float maxDistance)
    {
        held = 0;
        maxDistance = 0;
        long since = _since[slot];
        _since[slot] = 0;
        if (!_separated[slot]) return Step.None;

        _separated[slot] = false;
        SeparatedCount--;
        held = tick - since;
        maxDistance = _max[slot];
        return Step.Ended;
    }

    public void Clear()
    {
        Array.Clear(_since);
        Array.Clear(_separated);
        Array.Clear(_together);
        SeparatedCount = 0;
    }

    void Grow(int n)
    {
        if (n <= _since.Length) return;

        int size = Math.Max(Math.Max(n, 64), _since.Length * 2);
        Array.Resize(ref _generation, size);
        Array.Resize(ref _since, size);
        Array.Resize(ref _max, size);
        Array.Resize(ref _separated, size);
        Array.Resize(ref _together, size);
    }
}

/// <summary>
/// The session's separation totals (written by the sampler on the main thread, read by the report from another; one lock).
/// </summary>
sealed class CohesionStats
{
    readonly object _gate = new();
    readonly long[] _byCause = new long[Enum.GetValues<SeparationCause>().Length];
    readonly Dictionary<string, long> _byRace = [];
    readonly long[] _byRadius = new long[RadiusClass.Names.Length];
    long _player, _npc, _wider, _recentBlock, _recentNoPath, _ended;
    double _sumSeconds, _maxSeconds, _sumDistance, _maxDistance;

    public sealed record View(long Player, long Npc, long Wider, long RecentBlock, long RecentNoPath, long Ended, double MeanSeconds, double MaxSeconds,
        double MeanDistance, double MaxDistance, long[] ByCause, (string Race, long Count)[] ByRace, long[] ByRadius)
    {
        public long Total => Player + Npc;
    }

    public void Started(in SeparationRecord r)
    {
        lock (_gate)
        {
            if (r.PlayerSquad) _player++;
            else _npc++;
            if (r.Wider) _wider++;
            if (r.RecentBlock) _recentBlock++;
            if (r.RecentNoPath) _recentNoPath++;
            _byCause[(int)r.Cause]++;
            string race = r.MemberRace.Length > 0 ? r.MemberRace : "?";
            if (_byRace.Count < 256 || _byRace.ContainsKey(race)) _byRace[race] = _byRace.GetValueOrDefault(race) + 1;
            _byRadius[RadiusClass.Of(r.MemberRadius)]++;
        }
    }

    public void Ended(double seconds, double maxDistance)
    {
        lock (_gate)
        {
            _ended++;
            _sumSeconds += seconds;
            _maxSeconds = Math.Max(_maxSeconds, seconds);
            _sumDistance += maxDistance;
            _maxDistance = Math.Max(_maxDistance, maxDistance);
        }
    }

    public View Snapshot()
    {
        lock (_gate)
        {
            return new View(_player, _npc, _wider, _recentBlock, _recentNoPath, _ended, _ended == 0 ? 0 : _sumSeconds / _ended, _maxSeconds,
                _ended == 0 ? 0 : _sumDistance / _ended, _maxDistance, (long[])_byCause.Clone(),
                [.. _byRace.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value))],
                (long[])_byRadius.Clone());
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_byCause);
            Array.Clear(_byRadius);
            _byRace.Clear();
            _player = _npc = _wider = _recentBlock = _recentNoPath = _ended = 0;
            _sumSeconds = _maxSeconds = _sumDistance = _maxDistance = 0;
        }
    }
}

/// <summary>
/// The last block limit or given-up walk, and the last walk without a path, per character (keyed by the game's own per-character object, by
/// reference: the movement probes get no slot), written by the movement probes (the parallel movement phase, through a concurrent map) and read
/// by the sampler. Bounded: past <see cref="Cap"/> entries the older half is dropped.
/// </summary>
sealed class RecentEvents
{
    public const int Cap = 8192;

    readonly ConcurrentDictionary<object, (long Block, long NoPath)> _last = new(ReferenceEqualityComparer.Instance);

    public void Block(object who, long tick) => Put(who, tick, block: true);

    public void NoPath(object who, long tick) => Put(who, tick, block: false);

    void Put(object who, long tick, bool block)
    {
        _last.AddOrUpdate(who, block ? (tick, long.MinValue) : (long.MinValue, tick),
            (_, v) => block ? (Math.Max(v.Block, tick), v.NoPath) : (v.Block, Math.Max(v.NoPath, tick)));
        if (_last.Count > Cap) Trim();
    }

    void Trim()
    {
        var keep = _last.OrderByDescending(p => Math.Max(p.Value.Block, p.Value.NoPath)).Take(Cap / 2).Select(p => p.Key)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var key in _last.Keys)
            if (!keep.Contains(key)) _last.TryRemove(key, out _);
    }

    /// <summary>
    /// Whether the character had a block limit or a given-up walk, and a walk without a path, within <paramref name="window"/> ticks before
    /// <paramref name="tick"/> (a tick after it, as from another world's clock, does not count).
    /// </summary>
    public (bool Block, bool NoPath) Within(object who, long tick, long window)
    {
        if (!_last.TryGetValue(who, out var v)) return (false, false);
        static bool In(long at, long tick, long window) => at != long.MinValue && at <= tick && tick - at <= window;
        return (In(v.Block, tick, window), In(v.NoPath, tick, window));
    }

    public int Count => _last.Count;

    public void Clear() => _last.Clear();
}
