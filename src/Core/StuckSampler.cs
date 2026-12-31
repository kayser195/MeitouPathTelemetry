using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// The sampler's thresholds (the settings). Stuck: a walker on a path that moves less than <see cref="Distance"/> units over <see cref="Seconds"/>
/// game seconds; none in the first <see cref="GraceSeconds"/> after a world loads. Cohesion: a squad member farther than
/// <see cref="SeparationDistance"/> from its moving leader for <see cref="SeparationSeconds"/>.
/// </summary>
sealed class StuckThresholds
{
    public volatile float Seconds = 10;
    public volatile float Distance = 20;
    public volatile float GraceSeconds = 20;
    public volatile float SeparationDistance = 120;
    public volatile float SeparationSeconds = 8;

    /// <summary>
    /// How near its aim a follower counts as in its slot: MeitouClient's <c>MovementSystem.DirectDistance</c> (within it the follower steers straight
    /// at its slot rather than taking paths), read from the game.
    /// </summary>
    public float FollowerNear = 50;
}

/// <summary>
/// A read-only tick system at the end of the tick (<c>SlowWorld</c>, a serial phase where the determinism contract allows reading the world).
/// Every <see cref="Every"/> ticks it looks at each live, awake character that holds a path (<c>MoveFlags.HasPath</c>) in a zone whose navmesh is
/// loaded and reports one "no progress" event per stretch when the character stayed within <see cref="StuckThresholds.Distance"/> of where the
/// stretch began for <see cref="StuckThresholds.Seconds"/>, unless a rule leaves it out (<see cref="StuckDrop"/>). It measures squad cohesion
/// (<see cref="LookSquads"/>), reads the path service's public counters and closes each game minute's counts. It writes nothing of the world and is
/// not <c>IStateHashed</c>: its own arrays are the mod's, so the state hash and every other system see the same world with it or without it.
/// </summary>
sealed class StuckSampler(Session session, StuckThresholds thresholds, PathService? paths) : ITickSystem
{
    /// <summary>
    /// Ticks between looks (0.5 s at the game's 30 ticks a second).
    /// </summary>
    public const int Every = 15;

    readonly StuckTracker _tracker = new();
    readonly CohesionTracker _cohesion = new();
    readonly Dictionary<int, (Vector2[] At, int Next, int Seen)> _leaders = [];
    long _lastTick = -1, _submitted, _skipped, _firstTick = -1;
    long _minuteStartTicks;
    (long Paths, long Limit, long Blocked, long Stuck, long NoPath, double Ms, long Separations) _minuteBase;
    bool _counted;

    public void SlowWorld(World world)
    {
        try
        {
            if (!Telemetry.On)
            {
                _lastTick = world.Tick;
                return;
            }
            if (!_counted)
            {
                _counted = true;
                Interlocked.Increment(ref session.Worlds);
                session.TickSeconds = world.TickSeconds;
                _minuteBase = Totals();
                _minuteStartTicks = session.GameTicks;
                _firstTick = world.Tick;
            }

            if (_lastTick >= 0 && world.Tick > _lastTick) session.GameTicks += world.Tick - _lastTick;
            _lastTick = world.Tick;
            session.GameTick = world.Tick;
            session.GameMinute = (long)(session.GameTicks * session.TickSeconds / 60);
            session.SetGameSeconds(session.GameTicks * session.TickSeconds);
            Counters();
            Details(world);
            if (world.Tick % Every != 0) return;

            if (!s_warmed) TryWarm(world);
            Look(world);
            if (Telemetry.Cohesion) LookSquads(world);
            else if (_cohesion.SeparatedCount > 0) CloseAll(world);
            Minute();
        }
        catch (Exception e)
        {
            Faults++;
            if (Faults == 1) Fault?.Invoke($"sampler: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Faults caught (the sampler keeps running; the first is logged).
    /// </summary>
    public int Faults { get; private set; }

    public Action<string>? Fault { get; init; }

    void Counters()
    {
        if (paths is null) return;

        // A new world's path service counts from 0, so the first reading needs no baseline (Restart sets one for a world already running).
        long submitted = paths.Submitted, skipped = paths.Skipped;
        session.Submitted += Math.Max(0, submitted - _submitted);
        session.Skipped += Math.Max(0, skipped - _skipped);
        (_submitted, _skipped) = (submitted, skipped);
        int pending = paths.Pending;
        session.MaxPending = Math.Max(session.MaxPending, pending);
        Probes.ProbeSet.LastPending = pending;
        session.Queue.Observe((long)session.GameSeconds, session.GameMinute, pending);
    }

    /// <summary>The block details captured this tick, worked out now that the tick's movement is done (serial phase).</summary>
    void Details(World world)
    {
        int n = 0;
        while (n++ < 64 && session.BlockCaptures.TryDequeue(out var capture))
            session.BlockDetails.Add(Probes.BlockReader.Analyse(world, capture));
    }

    static bool s_warmed;

    /// <summary>
    /// Once per game run, at the first look that finds a character on a loaded navmesh (with a path or not): one block detail and one goal hint worked out for that walker
    /// and thrown away (both read-only), so their first-call costs (about 2-4 ms: compiling, string formatting, enum names, the first navmesh
    /// queries) are paid at load time instead of in the middle of play at the first block limit.
    /// </summary>
    static void TryWarm(World world)
    {
        var table = world.Characters;
        var next = table.Next;
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            ref readonly var hot = ref next[slot];
            if (!hot.Alive || hot.Dormant || world.Walkability.AwaitsMesh(hot.Position.X, hot.Position.Z) || table.Cold(slot) is not { } cold) continue;
            Warm(world, slot, hot, cold);
            return;
        }
    }

    static void Warm(World world, int slot, in CharacterHot hot, CharacterCold cold)
    {
        s_warmed = true;
        try
        {
            var capture = Probes.ProbeSet.CaptureOf(MoveEvent.BlockedLimit, world, slot, hot, cold, 0, null);
            Probes.BlockReader.Analyse(world, capture);
            Probes.BlockReader.Analyse(world, capture with { Step = new Vector2(hot.Position.X + 1, hot.Position.Z) });
            if (Probes.BlockReader.Unwrap(world.Walkability) is { } navmesh) Probes.Pocket.Describe(navmesh, new Vector3(hot.Goal.X, hot.Position.Y, hot.Goal.Y));
        }
        catch
        {
            // A warm-up is only a warm-up.
        }
    }

    void Look(World world)
    {
        var table = world.Characters;
        int n = table.HighWater;
        float seconds = Math.Max(thresholds.Seconds, 0.5f), reach = Math.Max(thresholds.Distance, 0.1f);
        long need = (long)MathF.Ceiling(seconds / world.TickSeconds);
        long grace = (long)MathF.Ceiling(Math.Max(thresholds.GraceSeconds, 0) / world.TickSeconds);
        var next = table.Next;
        for (int slot = 0; slot < n; slot++)
        {
            ref readonly var hot = ref next[slot];
            var cold = hot.Alive && !hot.Dormant && (hot.Flags & (ushort)MoveFlags.HasPath) != 0 ? table.Cold(slot) : null;
            var at = new Vector2(hot.Position.X, hot.Position.Z);
            bool loaded = cold is not null && !world.Walkability.AwaitsMesh(at.X, at.Y);
            // The last on-mesh position (for block details): walkers already blocked that are walking (a block limit or give-up follows a few
            // blocked re-asks); the surface test only when the walker moved since its last fix.
            if (loaded && (cold!.BlockedRepaths > 0 || cold.ProvisionalBlocked > 0) && (hot.Flags & 7) != 0
                && !Probes.BlockReader.StillAt(slot, hot.Position, world.Tick)
                && world.Walkability.IsOnSurface(hot.Position.X, hot.Position.Z, hot.Position.Y))
                Probes.BlockReader.Track(slot, hot.Position, world.Tick);
            var step = _tracker.Observe(slot, cold is not null, hot.Generation, loaded, at, world.Tick, need, reach, out long held);
            if (step == StuckStep.Ended) session.LongestStuckSeconds = Math.Max(session.LongestStuckSeconds, held * world.TickSeconds);
            if (step != StuckStep.BecameStuck || cold is null) continue;

            var task = (CharacterTask)hot.Task;
            if (StuckRules.Drop(world.Tick - _firstTick, grace, task, Vector2.Distance(at, hot.Goal), thresholds.FollowerNear) is { } rule)
            {
                session.DropStuck(rule);
                continue;
            }

            var record = new MoveRecord(MoveEvent.Stuck, cold.Name, cold.Race?.Name ?? "", cold.SquadId, cold.IsPlayer, hot.Position, hot.Goal,
                cold.BlockedRepaths, world.Tick, held * world.TickSeconds, task.ToString());
            session.RecordMove(record, Telemetry.Lines);
        }

        session.StuckNow = _tracker.StuckCount;
    }

    /// <summary>
    /// Squad cohesion: for each squad whose leader is awake, has a walk or a follow under way and moved in the last 2 s, each other awake member's
    /// distance to the leader; a member farther than the distance for the whole time is a separation (<see cref="CohesionTracker"/>), recorded with
    /// what the telemetry knows about why (<see cref="SeparationCause"/>).
    /// </summary>
    void LookSquads(World world)
    {
        var table = world.Characters;
        var next = table.Next;
        float distance = Math.Max(thresholds.SeparationDistance, 1);
        long need = (long)MathF.Ceiling(Math.Max(thresholds.SeparationSeconds, 0.5f) / world.TickSeconds);
        long tick = world.Tick;
        var seen = new HashSet<int>();

        foreach (var squad in world.Squads.All)
        {
            var leader = squad.Leader;
            if (leader.IsNone || squad.Members.Count < 2 || !table.IsAlive(leader)) continue;

            ref readonly var lead = ref next[leader.Slot];
            if (lead.Dormant || table.Cold(leader.Slot) is not { } leadCold) continue;

            var leadAt = new Vector2(lead.Position.X, lead.Position.Z);
            bool moving = LeaderMoving(squad.Id, leadAt, lead);
            bool player = false;
            foreach (var m in squad.Members)
                if (table.IsAlive(m) && table.Cold(m.Slot) is { IsPlayer: true }) player = true;

            foreach (var m in squad.Members)
            {
                if (m == leader || !table.IsAlive(m)) continue;

                ref readonly var hot = ref next[m.Slot];
                if (hot.Dormant || table.Cold(m.Slot) is not { } cold || !cold.CarriedBy.IsNone
                    || cold.Medical is { Incapacitated: true })
                {
                    End(world, m.Slot, _cohesion.Leave(m.Slot, tick, out long h0, out float d0), h0, d0);
                    continue;
                }

                seen.Add(m.Slot);
                float away = Vector2.Distance(new Vector2(hot.Position.X, hot.Position.Z), leadAt);
                var step = _cohesion.Observe(m.Slot, hot.Generation, moving && away > distance, away <= distance, away, tick, need, out long held,
                    out float max);
                if (step == CohesionTracker.Step.Ended)
                {
                    End(world, m.Slot, step, held, max);
                    continue;
                }
                if (step != CohesionTracker.Step.Separated) continue;

                var record = Separation(world, squad.Id, player, leadCold, lead, cold, hot, away);
                session.RecordSeparation(record, Telemetry.Lines);
            }
        }

        // Members no longer looked at (left the squad, the squad gone): their stretches end.
        foreach (var (slot, _, _) in _cohesion.Ongoing(tick).ToList())
            if (!seen.Contains(slot)) End(world, slot, _cohesion.Leave(slot, tick, out long h, out float d), h, d);

        foreach (int id in _leaders.Keys.ToList())
        {
            var l = _leaders[id];
            if (++l.Seen > 240) _leaders.Remove(id);   // a squad not looked at for 2 minutes
            else _leaders[id] = l;
        }

        session.SeparatedNow = _cohesion.SeparatedCount;
    }

    /// <summary>
    /// Whether the leader has a walk or a follow under way (a path, or one asked for) and moved more than 5 units over the last 2 s of looks.
    /// </summary>
    bool LeaderMoving(int squad, Vector2 at, in CharacterHot lead)
    {
        const int Window = 4;
        if (!_leaders.TryGetValue(squad, out var l)) l = (new Vector2[Window], 0, 0);
        var before = l.At[l.Next % Window];
        bool full = l.Next >= Window;
        l.At[l.Next % Window] = at;
        _leaders[squad] = (l.At, l.Next + 1, 0);

        var task = (CharacterTask)lead.Task;
        bool walking = (task is CharacterTask.GoTo or CharacterTask.Follow)
            && (lead.Flags & (ushort)(MoveFlags.HasPath | MoveFlags.Pending | MoveFlags.NeedPath)) != 0;
        return walking && full && Vector2.Distance(at, before) > 5;
    }

    SeparationRecord Separation(World world, int squad, bool player, CharacterCold leadCold, in CharacterHot lead, CharacterCold cold, in CharacterHot hot,
        float away)
    {
        float leadRadius = CombatSteering.Radius(leadCold), radius = CombatSteering.Radius(cold);
        var task = (CharacterTask)hot.Task;
        string pathState = (hot.Flags & (ushort)MoveFlags.HasPath) == 0 ? (hot.Flags & (ushort)MoveFlags.Pending) != 0 ? "asking" : "none"
            : hot.PathCursor >= cold.PathExact ? "provisional" : "exact";
        var (block, noPath) = session.Recent.Within(cold, world.Tick, Session.RecentTicks);
        float leadSpeed = new Vector2(lead.Velocity.X, lead.Velocity.Z).Length();
        bool slower = hot.MaxSpeed > 0 && hot.MaxSpeed < leadSpeed * 0.95f;
        bool busy = task is not (CharacterTask.GoTo or CharacterTask.Follow);
        bool own = task == CharacterTask.GoTo && Vector2.Distance(hot.Goal, lead.Goal) > Math.Max(thresholds.SeparationDistance, 1);
        var cause = Cohesion.CauseOf(block, noPath, own, radius > leadRadius + 0.5f, slower, busy);
        return new SeparationRecord(squad, player, leadCold.Name, leadCold.Race?.Name ?? "", leadRadius, cold.Name, cold.Race?.Name ?? "", radius,
            task.ToString(), away, hot.Position, lead.Position, pathState, cold.BlockedRepaths + cold.ProvisionalBlocked, block, noPath, slower, cause,
            world.Tick, session.GameMinute);
    }

    void End(World world, int slot, CohesionTracker.Step step, long held, float max)
    {
        if (step != CohesionTracker.Step.Ended) return;

        session.Cohesion.Ended(held * world.TickSeconds, max);
    }

    void CloseAll(World world)
    {
        foreach (var (slot, _, _) in _cohesion.Ongoing(world.Tick).ToList())
            End(world, slot, _cohesion.Leave(slot, world.Tick, out long h, out float d), h, d);
        session.SeparatedNow = 0;
    }

    /// <summary>
    /// Starts counting afresh on a world already running (the benchmark's window): the path service's counters as they stand are the baseline,
    /// and no walker is in a stretch.
    /// </summary>
    internal void Restart()
    {
        _counted = false;
        _lastTick = -1;
        (_submitted, _skipped) = paths is null ? (0, 0) : (paths.Submitted, paths.Skipped);
        _tracker.Clear();
        _cohesion.Clear();
    }

    void Minute()
    {
        long perMinute = (long)Math.Round(60 / session.TickSeconds);
        if (session.GameTicks - _minuteStartTicks < perMinute) return;

        var now = Totals();
        session.Minutes.Add(new MinuteCounts(session.GameTicks / perMinute, now.Paths - _minuteBase.Paths, now.Limit - _minuteBase.Limit,
            now.Blocked - _minuteBase.Blocked, now.Stuck - _minuteBase.Stuck, now.NoPath - _minuteBase.NoPath, now.Ms - _minuteBase.Ms,
            now.Separations - _minuteBase.Separations));
        _minuteBase = now;
        _minuteStartTicks = session.GameTicks;
    }

    (long Paths, long Limit, long Blocked, long Stuck, long NoPath, double Ms, long Separations) Totals() => (session.Paths, session.LimitHitPaths,
        session.Count(MoveEvent.BlockedRepath), session.Count(MoveEvent.Stuck), session.Count(MoveEvent.NoPathNpc) + session.Count(MoveEvent.NoPathPlayer),
        session.ByReach.Sum(h => h.SumMs), session.Separations);
}

/// <summary>
/// The rules that leave a stuck candidate out (pure, for the tests), in order: the load grace, a task that is not a walk, a follower near its aim.
/// A walk (GoTo) with a far goal is always kept.
/// </summary>
static class StuckRules
{
    public static StuckDrop? Drop(long ticksSinceLoad, long graceTicks, CharacterTask task, float toGoal, float followerNear)
    {
        if (ticksSinceLoad < graceTicks) return StuckDrop.LoadGrace;
        if (task is not (CharacterTask.GoTo or CharacterTask.Follow)) return StuckDrop.NotWalking;
        if (task == CharacterTask.Follow && toGoal <= followerNear) return StuckDrop.FollowerAtSlot;
        return null;
    }
}

/// <summary>
/// The cause rule of a separation (pure, for the tests).
/// </summary>
static class Cohesion
{
    public static SeparationCause CauseOf(bool recentBlock, bool recentNoPath, bool ownWalk, bool wider, bool slower, bool busy) =>
        recentBlock ? SeparationCause.Blocked
        : recentNoPath ? SeparationCause.NoPath
        : ownWalk ? SeparationCause.OwnWalk
        : wider ? SeparationCause.Wider
        : slower ? SeparationCause.Slower
        : busy ? SeparationCause.Busy
        : SeparationCause.FellBehind;
}

/// <summary>
/// What one look at a walker found.
/// </summary>
enum StuckStep
{
    /// <summary>Nothing to report (moving, not walking, a stretch just begun, or still stuck and already reported).</summary>
    None,
    /// <summary>The walker has now made no progress for the whole threshold: report it, once for this stretch.</summary>
    BecameStuck,
    /// <summary>A stuck stretch ended (it moved on, stopped walking, or left); the held time is how long it lasted.</summary>
    Ended,
}

/// <summary>
/// The stuck rule per character slot, apart from the world so it can be tested: a stretch begins where a walker is first seen walking (or
/// after it moved more than the reach from where the last one began); it becomes stuck once it has lasted the needed ticks without leaving the
/// reach. A slot whose character changed (another generation), or a walker on a zone whose navmesh is not loaded, begins afresh.
/// </summary>
sealed class StuckTracker
{
    int[] _generation = [];
    Vector2[] _anchor = [];
    long[] _since = [];
    bool[] _stuck = [];

    /// <summary>
    /// Slots stuck now.
    /// </summary>
    public int StuckCount { get; private set; }

    public StuckStep Observe(int slot, bool walking, int generation, bool loaded, Vector2 at, long tick, long need, float reach, out long held)
    {
        held = 0;
        Grow(slot + 1);
        if (!walking) return End(slot, tick, out held);

        if (_since[slot] == 0 || _generation[slot] != generation || !loaded)
        {
            var step = _generation[slot] != generation ? End(slot, tick, out held) : StuckStep.None;
            if (!loaded) step = End(slot, tick, out held);
            Begin(slot, generation, at, tick);
            return step;
        }

        if (Vector2.Distance(at, _anchor[slot]) > reach)
        {
            var step = End(slot, tick, out held);
            Begin(slot, generation, at, tick);
            return step;
        }

        if (_stuck[slot] || tick - _since[slot] < need) return StuckStep.None;

        _stuck[slot] = true;
        StuckCount++;
        held = tick - _since[slot];
        return StuckStep.BecameStuck;
    }

    void Begin(int slot, int generation, Vector2 at, long tick)
    {
        _generation[slot] = generation;
        _anchor[slot] = at;
        _since[slot] = Math.Max(tick, 1);
    }

    StuckStep End(int slot, long tick, out long held)
    {
        held = 0;
        long since = _since[slot];
        _since[slot] = 0;
        if (!_stuck[slot]) return StuckStep.None;

        _stuck[slot] = false;
        StuckCount--;
        held = tick - since;
        return StuckStep.Ended;
    }

    public void Clear()
    {
        Array.Clear(_since);
        Array.Clear(_stuck);
        StuckCount = 0;
    }

    void Grow(int n)
    {
        if (n <= _since.Length) return;

        int size = Math.Max(Math.Max(n, 64), _since.Length * 2);
        Array.Resize(ref _generation, size);
        Array.Resize(ref _anchor, size);
        Array.Resize(ref _since, size);
        Array.Resize(ref _stuck, size);
    }
}
