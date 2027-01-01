using System.Diagnostics;
using System.Numerics;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// A path request's class by straight-line distance on the ground plane (the investigation's bands; 8000 is MeitouClient's
/// <c>NavmeshWalkability.LongRouteReach</c>, past which a trip always takes the long route).
/// </summary>
enum Reach { Short, Mid, Long }

/// <summary>
/// What a <c>NavmeshWalkability.FindPath</c> call returned.
/// </summary>
enum Outcome { Exact, Provisional, Unreachable, NotFound }

/// <summary>
/// A movement event a probe saw.
/// </summary>
enum MoveEvent
{
    /// <summary>A blocked walker asked for its path again (each time).</summary>
    BlockedRepath,
    /// <summary>The navmesh-part block limit (<c>BlockedRepathLimit</c>) was just passed.</summary>
    BlockedLimit,
    /// <summary>The provisional-part block limit (<c>ProvisionalBlockedLimit</c>) was just passed.</summary>
    ProvisionalLimit,
    /// <summary>A blocked walk was given up (<c>DropBlocked</c>), an NPC's.</summary>
    GaveUpNpc,
    /// <summary>A blocked walk was given up, a player character's.</summary>
    GaveUpPlayer,
    /// <summary>A player's move order was held blocked and retried every few seconds (<c>LogHeld</c>).</summary>
    OrderHeld,
    /// <summary>A player's move order was dropped (<c>LogDropped</c>).</summary>
    OrderDropped,
    /// <summary>No path was found for an NPC's walk (<c>NoPathFound</c>).</summary>
    NoPathNpc,
    /// <summary>No path was found for a player character's walk.</summary>
    NoPathPlayer,
    /// <summary>A walker stood under its path's end and asked again (<c>LeftUnderEnd</c>).</summary>
    UnderEnd,
    /// <summary>The sampler saw a walker on a path make no progress.</summary>
    Stuck,
}

/// <summary>
/// One FindPath call kept for the report (no strings: written by path threads without allocating).
/// </summary>
readonly record struct PathRecord(Vector3 From, Vector3 To, float Radius, bool DoorsClosed, long Ticks, int Polygons, Outcome Outcome,
    bool LimitHit, bool Remembered, double SessionSeconds, WhoInfo? Who = null);

/// <summary>
/// One movement event kept for the report. The strings are the game's own (a character's name, its race's name, a log reason), referenced, not
/// copied.
/// </summary>
readonly record struct MoveRecord(MoveEvent Kind, string Name, string Race, int Squad, bool Player, Vector3 At, Vector2 Goal, int Count,
    long Tick, float Seconds, string? Why);

/// <summary>
/// Why the stuck sampler did not report a walker that stood still on a path for the whole threshold.
/// </summary>
enum StuckDrop
{
    /// <summary>Within the grace time after a world loaded (walkers settling, paths being asked for).</summary>
    LoadGrace,
    /// <summary>Not walking: a task other than a walk or a follow (treating, fighting, working ...).</summary>
    NotWalking,
    /// <summary>A follower near its aim (its formation slot): standing in formation, not stuck.</summary>
    FollowerAtSlot,
}

/// <summary>
/// One event in the session's random sample: a limit-hit request, a movement event or a separation.
/// </summary>
readonly record struct SampleLine(long Minute, PathRecord? Path, MoveRecord? Move, SeparationRecord? Separation);

/// <summary>
/// Who ran an A* search: a path request (inside <c>NavmeshWalkability.FindPath</c>), the gate-code pass (inside <c>GateCodeFlood.Search</c>),
/// the path service outside those calls (a squad's followers joining the shared way, the nearest point to an unreachable goal), or anything else
/// (a client's route proposal, tools).
/// </summary>
enum Caller { Request, GatePass, PathService, Other }

/// <summary>
/// One gate-code pass (<c>NavSystem.LabelGates</c>): when it started (game tick, session seconds), how long it took (stopwatch ticks), the zones
/// loaded and how they changed since the pass before, the gates and connection tests (asked, searched again), the searches it ran, and its thread.
/// </summary>
readonly record struct GatePassRecord(long Tick, double SessionSeconds, long Ticks, int Zones, int Added, int Removed, bool First, int Gates,
    int Asked, int Searched, int Searches, long Polygons, int Limits, int Thread, bool Pool, bool Main);

/// <summary>
/// One game minute's counts (built by the sampler on the main thread from the running totals).
/// </summary>
readonly record struct MinuteCounts(long Minute, long Paths, long LimitHits, long Blocked, long Stuck, long NoPath, double PathMs, long Separations = 0);

/// <summary>
/// Everything the probes count in one session (process lifetime; <see cref="Reset"/> starts a new one). Written from any thread: path threads
/// (FindPath, Search), the parallel Move phase (movement probes) and the main thread (sampler). Counters are <see cref="Interlocked"/>; the event
/// logs are capped and lock-free.
/// </summary>
sealed class Session
{
    /// <summary>
    /// The most event lines a log can be set to keep (the settings choose up to this).
    /// </summary>
    public const int MaxLines = 2000;

    /// <summary>
    /// The most lines the random sample can be set to keep.
    /// </summary>
    public const int MaxSample = 500;

    /// <summary>
    /// Game ticks a recent block or missing path counts for a separation (30 s at 30 ticks a second).
    /// </summary>
    public const long RecentTicks = 900;

    public readonly LatencyHistogram[] ByReach = [new(), new(), new()];
    public readonly long[,] Outcomes = new long[3, 4];
    public readonly long[] MoveCounts = new long[Enum.GetValues<MoveEvent>().Length];
    public readonly SlicedLog<PathRecord> LimitLines;
    public readonly SlicedLog<MoveRecord> MoveLines;
    public readonly TopN<PathRecord> Slowest = new(10);
    public readonly Ring<MinuteCounts> Minutes = new(720);
    public readonly SlicedLog<SeparationRecord> SeparationLines;
    public readonly CohesionStats Cohesion = new();
    public readonly HotspotMap Hotspots = new();
    public readonly Reservoir<SampleLine> Sample = new(MaxSample) { Limit = 100 };
    public readonly RecentEvents Recent = new();
    public readonly long[] StuckDrops = new long[Enum.GetValues<StuckDrop>().Length];

    /// <summary>Who asked for each character's latest path (written by SubmitPath, read by path threads).</summary>
    public readonly WhoTable Who = new();

    /// <summary>The repeating limit-hit and no-path requests.</summary>
    public readonly RepeatTable Repeats = new();

    /// <summary>The path queue per game second, its bursts and the repath commands.</summary>
    public readonly QueueTimeline Queue;

    /// <summary>The block detail lines (sampled at block limits and given-up walks).</summary>
    public readonly SlicedLog<BlockDetail> BlockDetails;

    /// <summary>Block captures waiting for the sampler (movement probes add, the sampler drains at the end of the tick).</summary>
    public readonly System.Collections.Concurrent.ConcurrentQueue<BlockCapture> BlockCaptures = new();

    /// <summary>Block details left out by the caps (one per character per game minute, <see cref="BlockDetailsPerMinute"/> in all).</summary>
    public long BlockDetailsCapped;

    public const int BlockDetailsPerMinute = 30;

    public Session()
    {
        LimitLines = new SlicedLog<PathRecord>(MaxLines, () => GameMinute);
        MoveLines = new SlicedLog<MoveRecord>(MaxLines, () => GameMinute);
        SeparationLines = new SlicedLog<SeparationRecord>(MaxLines, () => GameMinute);
        GatePasses = new SlicedLog<GatePassRecord>(MaxLines, () => GameMinute) { Limit = 200 };
        Queue = new QueueTimeline(() => GameMinute);
        BlockDetails = new SlicedLog<BlockDetail>(MaxLines, () => GameMinute) { Limit = 200 };
    }

    readonly Dictionary<(string, int), long> _blockDetailMinute = [];
    long _blockDetailWindow = -1;
    int _blockDetailsThisMinute;

    /// <summary>Whether a block detail may be taken now for this character (one per character per game minute, a few per minute in all).</summary>
    public bool TakeBlockDetail(string name, int slot)
    {
        long minute = GameMinute;
        lock (_blockDetailMinute)
        {
            if (minute != _blockDetailWindow)
            {
                _blockDetailWindow = minute;
                _blockDetailsThisMinute = 0;
                if (_blockDetailMinute.Count > 4096) _blockDetailMinute.Clear();
            }
            if (_blockDetailsThisMinute >= BlockDetailsPerMinute || _blockDetailMinute.TryGetValue((name, slot), out long last) && last == minute)
            {
                BlockDetailsCapped++;
                return false;
            }
            _blockDetailMinute[(name, slot)] = minute;
            _blockDetailsThisMinute++;
            return true;
        }
    }

    long _gameTenths;

    /// <summary>Game time in tenths of a second since the session started (the sampler sets it each tick; path threads read it).</summary>
    public double GameSeconds => Interlocked.Read(ref _gameTenths) / 10.0;

    public void SetGameSeconds(double seconds) => Interlocked.Exchange(ref _gameTenths, (long)(seconds * 10));

    long _gameMinute, _gameTick;

    /// <summary>
    /// The session's game minute and the current world's tick as the sampler last saw them (path threads and probes read them to place events
    /// in time).
    /// </summary>
    public long GameMinute { get => Interlocked.Read(ref _gameMinute); set => Interlocked.Exchange(ref _gameMinute, value); }

    public long GameTick { get => Interlocked.Read(ref _gameTick); set => Interlocked.Exchange(ref _gameTick, value); }

    /// <summary>
    /// Members separated from their leader at the last look.
    /// </summary>
    public int SeparatedNow;

    long _remembered, _limitHitPaths, _polygons, _searches, _searchIterations, _searchLimit, _nested;
    long _engineSearches0, _engineExpanded0, _engineExhausted0;
    long _started = Stopwatch.GetTimestamp();

    /// <summary>
    /// When the session started (local time).
    /// </summary>
    public DateTime StartedAt { get; private set; } = DateTime.Now;

    /// <summary>
    /// Wall-clock seconds since the session started.
    /// </summary>
    public double Seconds => Stopwatch.GetElapsedTime(Interlocked.Read(ref _started)).TotalSeconds;

    /// <summary>
    /// Game ticks the sampler saw run (pauses do not tick), and the tick length.
    /// </summary>
    public long GameTicks;

    public float TickSeconds = 1f / 30;

    /// <summary>
    /// Worlds (loads and new games) seen this session.
    /// </summary>
    public int Worlds;

    /// <summary>
    /// The path service's own counters, read by the sampler on the main thread (summed over the session's worlds).
    /// </summary>
    public long Submitted, Skipped, MaxPending;

    /// <summary>
    /// Walkers the sampler sees stuck right now, and the longest stuck stretch that ended (seconds).
    /// </summary>
    public int StuckNow;

    public double LongestStuckSeconds;

    public long Remembered => Interlocked.Read(ref _remembered);
    public long LimitHitPaths => Interlocked.Read(ref _limitHitPaths);
    public long Polygons => Interlocked.Read(ref _polygons);
    public long Searches => Interlocked.Read(ref _searches);
    public long SearchIterations => Interlocked.Read(ref _searchIterations);
    public long SearchLimitHits => Interlocked.Read(ref _searchLimit);

    /// <summary>
    /// FindPath calls made from inside another FindPath on the same thread (measured once, as part of the outer call).
    /// </summary>
    public long Nested => Interlocked.Read(ref _nested);

    /// <summary>
    /// Every FindPath call measured.
    /// </summary>
    public long Paths => ByReach.Sum(h => h.Count);

    /// <summary>
    /// The engine's <c>NavQuery.Stats</c> when the session started (its counters run for the whole process).
    /// </summary>
    public (long Searches, long Expanded, long Exhausted) EngineAtStart => (_engineSearches0, _engineExpanded0, _engineExhausted0);

    public void SetEngineStart((long Searches, long Expanded, long Exhausted) stats) =>
        (_engineSearches0, _engineExpanded0, _engineExhausted0) = stats;

    /// <summary>
    /// The class of a request from <paramref name="from"/> to <paramref name="to"/>.
    /// </summary>
    public static Reach ReachOf(Vector3 from, Vector3 to)
    {
        float d = Vector2.Distance(new(from.X, from.Z), new(to.X, to.Z));
        return d < 1000 ? Reach.Short : d < 8000 ? Reach.Mid : Reach.Long;
    }

    /// <summary>
    /// Records one FindPath call (any thread).
    /// </summary>
    public void RecordPath(in PathRecord path, bool keepLines, Func<string?>? pocket = null)
    {
        var reach = ReachOf(path.From, path.To);
        ByReach[(int)reach].Record(path.Ticks);
        Interlocked.Increment(ref Outcomes[(int)reach, (int)path.Outcome]);
        Interlocked.Add(ref _polygons, path.Polygons);
        if (path.Remembered) Interlocked.Increment(ref _remembered);
        if (path.LimitHit)
        {
            Interlocked.Increment(ref _limitHitPaths);
            if (keepLines) LimitLines.Add(path);
            else LimitLines.CountOnly();
            if (Telemetry.Hotspots)
            {
                long minute = GameMinute;
                Hotspots.Add(HotKind.LimitHit, path.From.X, path.From.Z, minute, path.Who?.Name, path.Who?.Squad ?? -1, path.Who?.Race, path.Who?.Player ?? false);
                Sample.Offer(new SampleLine(minute, path, null, null));
            }
        }

        if (path.LimitHit || path.Outcome is Outcome.Unreachable or Outcome.NotFound) Repeats.Add(path, GameSeconds, GameMinute, pocket);
        Slowest.Offer(path.Ticks, path);
    }

    /// <summary>
    /// Records one A* search's expanded polygons (any thread).
    /// </summary>
    public void RecordSearch(int iterations, bool limit)
    {
        Interlocked.Increment(ref _searches);
        Interlocked.Add(ref _searchIterations, iterations);
        if (limit) Interlocked.Increment(ref _searchLimit);
    }

    public void RecordNested() => Interlocked.Increment(ref _nested);

    /// <summary>The searches by caller (<see cref="Caller"/>): count, polygons, at the limit; the gate pass's search time in stopwatch ticks.</summary>
    readonly long[] _bySearches = new long[4], _byPolygons = new long[4], _byLimits = new long[4];
    long _gateSearchTicks, _gatePasses, _gatePassTicks, _gatePassMax;

    public readonly SlicedLog<GatePassRecord> GatePasses;

    /// <summary>The main thread's managed id (set at install), to tell a pass on it from one on a pool or path thread.</summary>
    public int MainThread;

    /// <summary>The requests the path service answered, alone or through a squad route.</summary>
    public readonly SquadRoutes Squads = new();

    long _twice, _twicePolygons;

    /// <summary>Searches the game's own counters book a second time (<c>NavQuery.PlannedPartial</c>), and their polygons.</summary>
    public (long Searches, long Polygons) BookedTwice => (Interlocked.Read(ref _twice), Interlocked.Read(ref _twicePolygons));

    public void RecordBookedTwice(int polygons)
    {
        Interlocked.Increment(ref _twice);
        Interlocked.Add(ref _twicePolygons, polygons);
    }

    /// <summary>The most walker-fix snapshots kept (288: 24 game hours at one each 5 game minutes); later ones are not kept, the report's "now"
    /// still is.</summary>
    public const int MaxWalkerSnapshots = 288;

    readonly List<WalkerFixesStatus.Snapshot> _walkerSnapshots = [];

    /// <summary>The walker fixes read at the session's start (the first frame) and every 5 game minutes (MeitouPathfinding 1.3.1, by
    /// reflection), oldest first; a copy, safe from any thread.</summary>
    public IReadOnlyList<WalkerFixesStatus.Snapshot> WalkerSnapshots
    {
        get
        {
            lock (_walkerSnapshots) return [.. _walkerSnapshots];
        }
    }

    /// <summary>Keeps one walker-fix snapshot (the host's frame); false when the list is full.</summary>
    public bool AddWalkerSnapshot(WalkerFixesStatus.Snapshot snapshot)
    {
        lock (_walkerSnapshots)
        {
            if (_walkerSnapshots.Count >= MaxWalkerSnapshots) return false;
            _walkerSnapshots.Add(snapshot);
            return true;
        }
    }

    /// <summary>Records one A* search's expanded polygons with its caller (any thread).</summary>
    public void RecordSearch(int iterations, bool limit, Caller caller)
    {
        RecordSearch(iterations, limit);
        Interlocked.Increment(ref _bySearches[(int)caller]);
        Interlocked.Add(ref _byPolygons[(int)caller], iterations);
        if (limit) Interlocked.Increment(ref _byLimits[(int)caller]);
    }

    public (long Searches, long Polygons, long Limits) ByCaller(Caller caller) =>
        (Interlocked.Read(ref _bySearches[(int)caller]), Interlocked.Read(ref _byPolygons[(int)caller]), Interlocked.Read(ref _byLimits[(int)caller]));

    /// <summary>The time the gate pass's searches took (GateCodeFlood.Search calls), stopwatch ticks.</summary>
    public long GateSearchTicks => Interlocked.Read(ref _gateSearchTicks);

    public void RecordGateSearch(long ticks) => Interlocked.Add(ref _gateSearchTicks, ticks);

    public long GatePassCount => Interlocked.Read(ref _gatePasses);
    public long GatePassTicks => Interlocked.Read(ref _gatePassTicks);
    public long GatePassMaxTicks => Interlocked.Read(ref _gatePassMax);

    /// <summary>Records one gate-code pass (its pool thread).</summary>
    public void RecordGatePass(in GatePassRecord pass, bool keepLine)
    {
        Interlocked.Increment(ref _gatePasses);
        Interlocked.Add(ref _gatePassTicks, pass.Ticks);
        long max;
        while (pass.Ticks > (max = Interlocked.Read(ref _gatePassMax)) && Interlocked.CompareExchange(ref _gatePassMax, pass.Ticks, max) != max)
        {
        }
        if (keepLine) GatePasses.Add(pass);
        else GatePasses.CountOnly();
    }

    /// <summary>
    /// Records one movement event (any thread); its line is kept while the movement log has room and lines are on. The frequent kinds
    /// (<see cref="CountedOnly"/>) are only counted and never offered to the log, so its "listed of" total counts only events that make a line.
    /// </summary>
    public void RecordMove(in MoveRecord move, bool keepLine)
    {
        Interlocked.Increment(ref MoveCounts[(int)move.Kind]);
        if (Telemetry.Hotspots && HotKindOf(move.Kind) is { } hot)
        {
            long minute = GameMinute;
            Hotspots.Add(hot, move.At.X, move.At.Z, minute, move.Name, move.Squad, move.Race, move.Player);
            if (!CountedOnly(move.Kind)) Sample.Offer(new SampleLine(minute, null, move, null));
        }
        if (CountedOnly(move.Kind)) return;
        if (keepLine) MoveLines.Add(move);
        else MoveLines.CountOnly();
    }

    /// <summary>
    /// The hotspot kind of a movement event; null for the frequent ones the map leaves out (each blocked re-ask, under the path's end).
    /// </summary>
    static HotKind? HotKindOf(MoveEvent kind) => kind switch
    {
        MoveEvent.BlockedLimit or MoveEvent.ProvisionalLimit => HotKind.BlockLimit,
        MoveEvent.GaveUpNpc or MoveEvent.GaveUpPlayer => HotKind.GiveUp,
        MoveEvent.NoPathNpc or MoveEvent.NoPathPlayer => HotKind.NoPath,
        MoveEvent.OrderHeld or MoveEvent.OrderDropped => HotKind.Order,
        MoveEvent.Stuck => HotKind.Stuck,
        _ => null,
    };

    /// <summary>
    /// Records a separation as it is detected (the sampler, main thread).
    /// </summary>
    public void RecordSeparation(in SeparationRecord r, bool keepLine)
    {
        Cohesion.Started(r);
        if (keepLine) SeparationLines.Add(r);
        else SeparationLines.CountOnly();
        if (!Telemetry.Hotspots) return;

        Hotspots.Add(HotKind.Separation, r.MemberAt.X, r.MemberAt.Z, r.Minute, r.Member, r.Squad, r.MemberRace, r.PlayerSquad);
        Sample.Offer(new SampleLine(r.Minute, null, null, r));
    }

    /// <summary>
    /// A stuck candidate left out by one of the rules.
    /// </summary>
    public void DropStuck(StuckDrop rule) => Interlocked.Increment(ref StuckDrops[(int)rule]);

    public long Separations => Cohesion.Snapshot().Total;

    /// <summary>
    /// Kinds frequent enough to be counted only, never listed: every blocked re-ask, the walker under its path's end, walks with no path.
    /// </summary>
    public static bool CountedOnly(MoveEvent kind) =>
        kind is MoveEvent.BlockedRepath or MoveEvent.UnderEnd or MoveEvent.NoPathNpc or MoveEvent.NoPathPlayer;

    public long Count(MoveEvent kind) => Interlocked.Read(ref MoveCounts[(int)kind]);

    /// <summary>
    /// Outcome counts summed over the classes.
    /// </summary>
    public long OutcomeTotal(Outcome outcome)
    {
        long n = 0;
        for (int r = 0; r < 3; r++) n += Interlocked.Read(ref Outcomes[r, (int)outcome]);
        return n;
    }

    /// <summary>
    /// Starts a new session: every counter and log cleared (call while nothing records, e.g. before patching or in a test).
    /// </summary>
    public void Reset()
    {
        foreach (var h in ByReach) h.Clear();
        Array.Clear(Outcomes);
        Array.Clear(MoveCounts);
        LimitLines.Clear();
        MoveLines.Clear();
        Slowest.Clear();
        Minutes.Clear();
        SeparationLines.Clear();
        Cohesion.Clear();
        Hotspots.Clear();
        Sample.Clear();
        Recent.Clear();
        Array.Clear(StuckDrops);
        _gameMinute = _gameTick = 0;
        SeparatedNow = 0;
        _remembered = _limitHitPaths = _polygons = _searches = _searchIterations = _searchLimit = _nested = 0;
        Array.Clear(_bySearches);
        Array.Clear(_byPolygons);
        Array.Clear(_byLimits);
        _gateSearchTicks = _gatePasses = _gatePassTicks = _gatePassMax = 0;
        GatePasses.Clear();
        Who.Clear();
        Repeats.Clear();
        Queue.Clear();
        BlockDetails.Clear();
        while (BlockCaptures.TryDequeue(out _)) { }
        BlockDetailsCapped = 0;
        lock (_blockDetailMinute)
        {
            _blockDetailMinute.Clear();
            _blockDetailWindow = -1;
            _blockDetailsThisMinute = 0;
        }
        _gameTenths = 0;
        Squads.Clear();
        _twice = _twicePolygons = 0;
        GameTicks = 0;
        Worlds = 0;
        Submitted = Skipped = MaxPending = 0;
        StuckNow = 0;
        LongestStuckSeconds = 0;
        Interlocked.Exchange(ref _started, Stopwatch.GetTimestamp());
        StartedAt = DateTime.Now;
    }
}
