using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using MeitouPathTelemetry.Core;
using MeitouPathTelemetry.Probes;

namespace PathBench;

/// <summary>
/// Who a scenario orders to walk at the start of its measured window.
/// </summary>
enum Order { None, Leader, Squad, Follow }

/// <summary>
/// One benchmark scenario: where the probe world loads (<see cref="At"/>, the player moved there before loading as <c>probe --at</c> does;
/// null: where the save stands), whether zones stream in, the game speed, how many ticks are measured, and the order given when the window
/// starts. The spots were picked from the save with <c>survey</c> and are fixed, so every run is the same.
/// </summary>
sealed record Scenario(string Name, string Description, bool Stream, float Speed, Vector2? At, int Ticks, Order Order, Vector2 Target,
    Vector2 PickNear = default, int Walkers = 0, string[]? Spawns = null);

/// <summary>
/// <c>run</c>: one scenario once, in this process.
/// </summary>
static class Bench
{
    /// <summary>
    /// Ticks run before measuring: the probe's own settle (characters exist only once their zones are active) plus JIT warm-up.
    /// </summary>
    public const int SettleTicks = 300;

    /// <summary>
    /// Ticks run with the patches in place before measuring (their JIT warm-up).
    /// </summary>
    public const int WarmTicks = 150;

    /// <summary>
    /// The scenarios (README "Benchmark" lists them with their spots).
    /// </summary>
    public static readonly Scenario[] Scenarios =
    [
        new("plain", "3x3 zones round the leader at the Hub, 1x speed, no orders: the town's own traffic", false, 1, null, 1200, Order.None, default),
        new("stream5x", "zones streamed round the leader at the Hub, 5x speed, no orders", true, 5, null, 1800, Order.None, default),
        new("long", "the leader walks from the Hub to Squin (3x3 zones loaded: a long route, navmesh near, provisional beyond)", false, 1, null, 900,
            Order.Leader, Spots.Squin),
        new("gate", "the leader, placed outside a town gate, walks through it into the town", false, 1, Spots.GateOutside, 900, Order.Leader,
            Spots.GateInside),
        new("squad12", "a squad of 12 (the leader and the 11 nearest characters who accept the debug Recruit) stands outside the gate and walks "
            + "through it on one move order", false, 1, Spots.GateOutside, 1200, Order.Squad, Spots.GateInside, Spots.GateOutside, 12),
        new("squad-mixed", "a mixed squad (the leader, 5 recruited humans, a Swamp Turtle and a Pack Beast spawned into the squad) stands outside "
            + "the gate; the others follow the leader (follow order) and the leader alone is ordered through the gate to the town's centre", false, 1,
            Spots.GateOutside, 1500, Order.Follow, Spots.Squin, Spots.GateOutside, 6, [Spots.SwampTurtle, Spots.PackBeast]),
    ];

    /// <summary>
    /// The harness's own cohesion rule, the telemetry's defaults: a member farther than this from its moving leader for <see cref="AwaySeconds"/>.
    /// </summary>
    const float AwayDistance = 120, AwaySeconds = 8;

    public static Vector2 Spot(string text)
    {
        var p = text.Split(',');
        return new(float.Parse(p[0], CultureInfo.InvariantCulture), float.Parse(p[1], CultureInfo.InvariantCulture));
    }

    public static int RunOne(string[] args, string game)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string name = Options.Require(args, "--scenario");
        var scenario = Scenarios.FirstOrDefault(s => s.Name == name) ?? throw new ArgumentException($"no scenario {name}");
        int rep = int.Parse(Options.Value(args, "--rep") ?? "1");
        bool telemetry = (Options.Value(args, "--telemetry") ?? "off") == "on";
        string outDir = Path.GetFullPath(Options.Require(args, "--out"));
        string runName = $"{scenario.Name}-{(telemetry ? "on" : "off")}-{rep}";
        string runDir = Path.Combine(outDir, "runs", runName);
        Directory.CreateDirectory(runDir);

        string save = SaveCopy.Make(Options.Require(args, "--save"), Path.Combine(outDir, "work"), runName);
        try
        {
            var result = Measure(game, save, scenario, telemetry, runDir);
            result["rep"] = rep;
            File.WriteAllText(Path.Combine(runDir, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{runName}: tick mean {result["tickMeanMs"]:0.000} ms, {result["paths"]} paths");
            return 0;
        }
        finally
        {
            Directory.Delete(save, recursive: true);
        }
    }

    static Dictionary<string, object> Measure(string game, string save, Scenario scenario, bool telemetry, string runDir)
    {
        var loadClock = Stopwatch.StartNew();
        using var probe = ProbeHandle.Load(game, save, scenario.Stream, scenario.At);
        var world = probe.World;
        // A world takes systems only before its first tick: the sampler goes in now and stays idle (Telemetry.On false) until the window.
        Telemetry.On = false;
        StuckSampler? sampler = null;
        if (telemetry)
        {
            sampler = new StuckSampler(Telemetry.Session, new StuckThresholds(), world.Systems.OfType<MovementSystem>().First().Paths);
            world.AddSystem(sampler);
        }
        world.PhysicsSpeed = scenario.Speed;
        probe.Tick(SettleTicks);
        double loadSeconds = loadClock.Elapsed.TotalSeconds;

        var leaderSlot = probe.LeaderSlot() ?? throw new InvalidOperationException("no leader");
        var squad = scenario.Order is Order.Squad or Order.Follow ? MakeSquad(probe, scenario, leaderSlot) : [];

        // Warm-up 1: the long-range router's terrain grid is built on its first use (about 1.5 s); a long request here builds it before measuring.
        var leader = world.Characters.Next[leaderSlot].Position;
        var warm = Stopwatch.StartNew();
        probe.Nav?.Walkability.FindPath(leader, leader + new Vector3(12000, 0, 0), NavAgent.Human);
        double warmMs = warm.Elapsed.TotalMilliseconds;

        // Warm-up 2: both patch sets in place and running for WarmTicks, so their own code is compiled before the window (tiered compilation is
        // off: each method's first call compiles it, about a millisecond, which would otherwise land on the first measured requests).
        var harmony = new Harmony("pathbench.timing");
        Timing.Install(harmony);
        if (telemetry)
        {
            ProbeSet.Install(new Harmony("pathbench.telemetry"), m => Console.WriteLine("telemetry " + m));
            Telemetry.On = true;
        }
        Timing.On = true;
        probe.Tick(WarmTicks);
        Timing.On = false;
        Telemetry.On = false;

        var paths = world.Systems.OfType<MovementSystem>().First().Paths;
        var walkers = GiveOrder(probe, scenario, leaderSlot, squad);
        var start = walkers.Select(s => world.Characters.Next[s].Position).ToList();
        var stats0 = NavQuery.Stats;
        long submitted0 = paths.Submitted, skipped0 = paths.Skipped;
        Timing.Clear();
        if (telemetry)
        {
            Telemetry.Session.Reset();
            Telemetry.Session.SetEngineStart(stats0);
            sampler!.Restart();
            Telemetry.On = true;
        }
        Timing.On = true;

        var gc0 = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration(), GC.GetTotalAllocatedBytes(false));
        var ticks = new double[scenario.Ticks];
        var spread = scenario.Order == Order.Follow || scenario.Order == Order.Squad ? new Spread(world, scenario, walkers) : null;
        for (int i = 0; i < scenario.Ticks; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            probe.Tick(1);
            ticks[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (i % StuckSampler.Every == 0) spread?.Look(world.Tick);
        }

        Timing.On = false;
        var gc1 = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration(), GC.GetTotalAllocatedBytes(false));
        var stats1 = NavQuery.Stats;
        var result = new Dictionary<string, object>
        {
            ["scenario"] = scenario.Name,
            ["telemetry"] = telemetry,
            ["gameVersion"] = typeof(World).Assembly.GetName().Version?.ToString(3) ?? "?",
            ["loadSeconds"] = Math.Round(loadSeconds, 1),
            ["warmupLongMs"] = Math.Round(warmMs, 1),
            ["ticks"] = scenario.Ticks,
            ["characters"] = Enumerable.Range(0, world.Characters.HighWater).Count(i => world.Characters.Next[i].Alive),
            ["tickMeanMs"] = Math.Round(ticks.Average(), 4),
            ["tickP99Ms"] = Math.Round(Percentile(ticks, 0.99), 4),
            ["tickMaxMs"] = Math.Round(ticks.Max(), 4),
            ["gc0"] = gc1.Item1 - gc0.Item1,
            ["gc1"] = gc1.Item2 - gc0.Item2,
            ["gc2"] = gc1.Item3 - gc0.Item3,
            ["gcPauseMs"] = Math.Round((gc1.Item4 - gc0.Item4).TotalMilliseconds, 3),
            ["allocatedKB"] = (gc1.Item5 - gc0.Item5) / 1024,
            ["searches"] = stats1.Searches - stats0.Searches,
            ["expanded"] = stats1.Expanded - stats0.Expanded,
            ["limitHits"] = stats1.Exhausted - stats0.Exhausted,
            ["submitted"] = paths.Submitted - submitted0,
            ["skipped"] = paths.Skipped - skipped0,
        };
        Timing.AddTo(result);
        AddWalkers(result, world, scenario, walkers, start);
        spread?.AddTo(result);

        if (telemetry)
        {
            harmony.UnpatchAll("pathbench.timing");
            Report.Write(runDir, Telemetry.Session, new Report.Context(result["gameVersion"].ToString()!, "bench", NavQuery.Stats, $"PathBench {scenario.Name}"));
            var s = Telemetry.Session;
            result["telemetryPaths"] = s.Paths;
            result["telemetryMeanMs"] = Math.Round(s.Paths == 0 ? 0 : s.ByReach.Sum(h => h.SumMs) / s.Paths, 4);
            for (int r = 0; r < 3; r++)
            {
                string k = ((Reach)r).ToString().ToLowerInvariant();
                result[$"telemetry_{k}_n"] = s.ByReach[r].Count;
                result[$"telemetry_{k}_meanMs"] = Math.Round(s.ByReach[r].MeanMs, 4);
                result[$"telemetry_{k}_p50Ms"] = Math.Round(s.ByReach[r].PercentileMs(0.5), 4);
                result[$"telemetry_{k}_p99Ms"] = Math.Round(s.ByReach[r].PercentileMs(0.99), 4);
                result[$"telemetry_{k}_maxMs"] = Math.Round(s.ByReach[r].MaxMs, 4);
            }
            result["telemetrySearches"] = s.Searches;
            result["telemetryExpanded"] = s.SearchIterations;
            result["telemetryLimitHits"] = s.SearchLimitHits;
            result["telemetryFailed"] = s.OutcomeTotal(Outcome.NotFound) + s.OutcomeTotal(Outcome.Unreachable);
            result["telemetrySubmitted"] = s.Submitted;
            result["telemetryStuck"] = s.Count(MoveEvent.Stuck);
            result["telemetryBlocked"] = s.Count(MoveEvent.BlockedRepath);
            var co = s.Cohesion.Snapshot();
            result["telemetrySeparations"] = co.Total;
            result["telemetrySeparationsPlayer"] = co.Player;
            result["telemetrySeparationsNpc"] = co.Npc;
            result["telemetrySeparationsWider"] = co.Wider;
            result["telemetrySeparationMaxSeconds"] = Math.Round(co.MaxSeconds, 1);
            result["telemetryHotspotEvents"] = s.Hotspots.Total;
            result["telemetryStuckLeftOut"] = s.StuckDrops.Sum();
            result["telemetrySamplerFaults"] = sampler?.Faults ?? 0;
            result["probeFaults"] = ProbeSet.All.Sum(p => p.Faults);
        }

        return result;
    }

    /// <summary>
    /// Gives the scenario's move order; returns the slots ordered.
    /// </summary>
    static List<int> GiveOrder(ProbeHandle probe, Scenario scenario, int leaderSlot, List<int> squad)
    {
        var world = probe.World;
        var t = world.Characters;
        var walkers = scenario.Order switch
        {
            Order.Leader => [leaderSlot],
            Order.Squad or Order.Follow => squad,
            _ => new List<int>(),
        };
        if (walkers.Count == 0) return walkers;

        var target = new Vector3(scenario.Target.X, world.Walkability.TerrainHeight(scenario.Target.X, scenario.Target.Y), scenario.Target.Y);
        if (scenario.Order == Order.Follow)
        {
            // The others were told to follow the leader when the squad was made; only the leader is ordered.
            world.Commands.Enqueue(new MoveOrder([t.IdOf(leaderSlot)], target) { Tick = world.Tick });
            return walkers;
        }

        world.Commands.Enqueue(new MoveOrder([.. walkers.Select(t.IdOf)], target) { Tick = world.Tick });
        return walkers;
    }

    /// <summary>
    /// The squad of <see cref="Scenario.Walkers"/>: the leader and the characters nearest <see cref="Scenario.PickNear"/> who accept the debug
    /// menu's Recruit (tried nearest first, one a tick, until the squad is full), all put at the spot (the debug Teleport sets them 10 apart along
    /// x) and left to stand <see cref="WarmTicks"/> ticks. Harness-only setup on the save copy, the same every run.
    /// </summary>
    static List<int> MakeSquad(ProbeHandle probe, Scenario scenario, int leaderSlot)
    {
        var world = probe.World;
        var t = world.Characters;
        var squad = new List<int> { leaderSlot };
        foreach (int slot in Nearest(world, scenario.PickNear, 60))
        {
            if (squad.Count >= scenario.Walkers) break;

            world.Commands.Enqueue(new DebugRecruit(t.IdOf(slot)) { Tick = world.Tick });
            probe.Tick(1);
            if (t.Cold(slot) is { IsPlayer: true }) squad.Add(slot);
        }

        // Spawned members (large races): the debug Spawn in the player's faction puts each into the player's active squad.
        foreach (string record in scenario.Spawns ?? [])
        {
            var before = Enumerable.Range(0, t.HighWater).Where(i => t.Next[i].Alive).ToHashSet();
            world.Commands.Enqueue(new DebugSpawn(record, scenario.PickNear, "player") { Tick = world.Tick });
            probe.Tick(2);
            foreach (int slot in Enumerable.Range(0, t.HighWater).Where(i => t.Next[i].Alive && !before.Contains(i) && t.Cold(i) is { IsPlayer: true }))
                squad.Add(slot);
        }

        var at = new Vector3(scenario.PickNear.X, world.Walkability.TerrainHeight(scenario.PickNear.X, scenario.PickNear.Y), scenario.PickNear.Y);
        world.Commands.Enqueue(new DebugTeleport([.. squad.Select(t.IdOf)], at) { Tick = world.Tick });
        if (scenario.Order == Order.Follow)
            world.Commands.Enqueue(new FollowOrder([.. squad.Where(s => s != leaderSlot).Select(t.IdOf)], t.IdOf(leaderSlot)) { Tick = world.Tick });
        probe.Tick(WarmTicks);
        Console.WriteLine($"squad: {squad.Count} ({string.Join(", ", squad.Select(s => $"{t.Cold(s)!.Name} [{t.Cold(s)!.Race?.Name}, squad "
            + $"{t.Cold(s)!.SquadId}, radius {Meitou.Simulation.Combat.CombatSteering.Radius(t.Cold(s)):0.#}, task {(CharacterTask)t.Next[s].Task}]"))})");
        return squad;
    }

    /// <summary>
    /// The <paramref name="count"/> live, awake, free characters nearest <paramref name="near"/> (not the player's; slot order breaks ties), so
    /// every run picks the same ones.
    /// </summary>
    static List<int> Nearest(World world, Vector2 near, int count)
    {
        var t = world.Characters;
        return [.. Enumerable.Range(0, t.HighWater)
            .Where(i => t.Next[i].Alive && !t.Next[i].Dormant && t.Cold(i) is { IsPlayer: false, IsImprisoned: false, Medical.Incapacitated: false })
            .OrderBy(i => Vector2.Distance(new(t.Next[i].Position.X, t.Next[i].Position.Z), near)).ThenBy(i => i)
            .Take(count)];
    }

    static void AddWalkers(Dictionary<string, object> result, World world, Scenario scenario, List<int> walkers, List<Vector3> start)
    {
        if (walkers.Count == 0) return;

        var t = world.Characters;
        var moved = new List<double>();
        int arrived = 0;
        double left = 0;
        for (int k = 0; k < walkers.Count; k++)
        {
            var p = t.Next[walkers[k]].Position;
            moved.Add(Vector2.Distance(new(p.X, p.Z), new(start[k].X, start[k].Z)));
            double gap = Vector2.Distance(new(p.X, p.Z), scenario.Target);
            left += gap;
            if (gap < 150) arrived++;
        }

        result["walkers"] = walkers.Count;
        result["walkersMoved"] = moved.Count(m => m > 50);
        result["walkersArrived"] = arrived;
        result["walkerMeanGapLeft"] = Math.Round(left / walkers.Count, 0);
        result["walkerMeanMoved"] = Math.Round(moved.Average(), 0);
    }

    /// <summary>
    /// The squad's spread over the window, from the harness's own looks (every 15 ticks, as the telemetry's): the farthest any member got from
    /// the leader, separations by the telemetry's rule (<see cref="CohesionTracker"/> with its default distance and time), when the leader
    /// arrived, and how long after that until every member was back within the distance.
    /// </summary>
    sealed class Spread(World world, Scenario scenario, List<int> walkers)
    {
        readonly CohesionTracker _rule = new();
        readonly Queue<Vector2> _leaderTrail = new();
        float _max;
        int _separations, _lookedWhileAway;
        long _first = -1, _arrived = -1, _regrouped = -1;

        public void Look(long tick)
        {
            var t = world.Characters;
            if (_first < 0) _first = tick;
            int leader = walkers[0];
            var l = t.Next[leader].Position;
            var at = new Vector2(l.X, l.Z);
            _leaderTrail.Enqueue(at);
            bool moving = _leaderTrail.Count > 4 && Vector2.Distance(at, _leaderTrail.Dequeue()) > 5;
            if (_arrived < 0 && Vector2.Distance(at, scenario.Target) < 150) _arrived = tick;

            float farthest = 0;
            long need = (long)MathF.Ceiling(AwaySeconds / world.TickSeconds);
            foreach (int m in walkers.Skip(1))
            {
                if (!t.Next[m].Alive) continue;
                var p = t.Next[m].Position;
                float d = Vector2.Distance(new(p.X, p.Z), at);
                farthest = MathF.Max(farthest, d);
                if (_rule.Observe(m, t.Next[m].Generation, moving && d > AwayDistance, d <= AwayDistance, d, tick, need, out _, out _)
                    == CohesionTracker.Step.Separated)
                    _separations++;
            }
            _max = MathF.Max(_max, farthest);
            if (farthest > AwayDistance) _lookedWhileAway++;
            if (_arrived >= 0 && _regrouped < 0 && farthest <= AwayDistance) _regrouped = tick;
        }

        public void AddTo(Dictionary<string, object> result)
        {
            var t = world.Characters;
            int leader = walkers[0];
            var l = t.Next[leader].Position;
            result["maxSpread"] = Math.Round(_max);
            result["endSpread"] = Math.Round(walkers.Skip(1).Where(m => t.Next[m].Alive)
                .Select(m => Vector2.Distance(new(t.Next[m].Position.X, t.Next[m].Position.Z), new(l.X, l.Z))).DefaultIfEmpty(0).Max());
            result["separations"] = _separations;
            result["secondsAway"] = Math.Round(_lookedWhileAway * StuckSampler.Every * world.TickSeconds, 1);
            result["leaderArrivedSeconds"] = _arrived < 0 ? -1 : Math.Round((_arrived - _first) * world.TickSeconds, 1);
            result["regroupSeconds"] = _arrived < 0 || _regrouped < 0 ? -1 : Math.Round((_regrouped - _arrived) * world.TickSeconds, 1);
            result["membersWithin"] = walkers.Skip(1).Count(m => t.Next[m].Alive
                && Vector2.Distance(new(t.Next[m].Position.X, t.Next[m].Position.Z), new(l.X, l.Z)) <= AwayDistance);
        }
    }

    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        int rank = Math.Max(1, (int)Math.Ceiling(p * sorted.Length));
        return sorted[rank - 1];
    }
}

/// <summary>
/// The harness's own timing of every <c>NavmeshWalkability.FindPath</c> call: a prefix that runs first and a finalizer that runs last, so with
/// the telemetry's patches installed too, the time measured includes them (their cost shows as overhead). Each call is kept, so percentiles
/// are exact.
/// </summary>
static class Timing
{
    public static volatile bool On;

    static readonly Lock s_gate = new();
    static readonly List<(long Ticks, Reach Reach, Outcome Outcome)> s_samples = [];

    public static void Install(Harmony harmony)
    {
        // 0.38.1: the 3-argument FindPath is an inlined 11-byte forwarder; time the 4-argument method it forwards to when there is one.
        var target = typeof(NavmeshWalkability).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "FindPath" && m.GetParameters().Length == 4 && m.GetParameters()[2].ParameterType == typeof(NavAgent))
            ?? typeof(NavmeshWalkability).GetMethod("FindPath", [typeof(Vector3), typeof(Vector3), typeof(NavAgent)])!;
        harmony.Patch(target,
            prefix: new HarmonyMethod(typeof(Timing).GetMethod(nameof(Prefix), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!,
                priority: Priority.First),
            finalizer: new HarmonyMethod(typeof(Timing).GetMethod(nameof(Finalizer), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!,
                priority: Priority.Last));
        var sampler = typeof(StuckSampler).GetMethod(nameof(StuckSampler.SlowWorld))!;
        harmony.Patch(sampler,
            prefix: new HarmonyMethod(typeof(Timing).GetMethod(nameof(SamplerPrefix), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!),
            finalizer: new HarmonyMethod(typeof(Timing).GetMethod(nameof(SamplerFinalizer), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!));
    }

    static long s_samplerTicks, s_samplerCalls, s_samplerMax;

    static void SamplerPrefix(out long __state) => __state = On ? Stopwatch.GetTimestamp() : 0;

    static void SamplerFinalizer(long __state)
    {
        if (__state == 0) return;
        long t = Stopwatch.GetTimestamp() - __state;
        s_samplerTicks += t;
        s_samplerCalls++;
        if (t > s_samplerMax) s_samplerMax = t;
    }

    public static void Clear()
    {
        lock (s_gate) s_samples.Clear();
        s_samplerTicks = s_samplerCalls = s_samplerMax = 0;
    }

    static void Prefix(out long __state) => __state = On ? Stopwatch.GetTimestamp() : 0;

    static void Finalizer(Vector3 __0, Vector3 __1, PathResult? __result, long __state)
    {
        if (__state == 0 || __result is null) return;

        long ticks = Stopwatch.GetTimestamp() - __state;
        var outcome = !__result.Found ? __result.Unreachable ? Outcome.Unreachable : Outcome.NotFound
            : __result.IsProvisional ? Outcome.Provisional : Outcome.Exact;
        lock (s_gate) s_samples.Add((ticks, Session.ReachOf(__0, __1), outcome));
    }

    public static void AddTo(Dictionary<string, object> result)
    {
        List<(long Ticks, Reach Reach, Outcome Outcome)> all;
        lock (s_gate) all = [.. s_samples];

        if (s_samplerCalls > 0)
        {
            // The telemetry's tick system (stuck walkers, squad cohesion, the minute rows): mean per tick, and the worst single tick.
            result["samplerMsPerTick"] = Math.Round(LatencyHistogram.ToMs(s_samplerTicks) / s_samplerCalls, 5);
            result["samplerMaxMs"] = Math.Round(LatencyHistogram.ToMs(s_samplerMax), 4);
        }
        result["paths"] = all.Count;
        result["pathMeanMs"] = Math.Round(all.Count == 0 ? 0 : all.Average(s => LatencyHistogram.ToMs(s.Ticks)), 4);
        result["failed"] = all.Count(s => s.Outcome is Outcome.NotFound or Outcome.Unreachable);
        result["unreachable"] = all.Count(s => s.Outcome == Outcome.Unreachable);
        result["provisional"] = all.Count(s => s.Outcome == Outcome.Provisional);
        foreach (var reach in Enum.GetValues<Reach>())
        {
            var ms = all.Where(s => s.Reach == reach).Select(s => LatencyHistogram.ToMs(s.Ticks)).ToList();
            string k = reach.ToString().ToLowerInvariant();
            result[$"{k}_n"] = ms.Count;
            result[$"{k}_meanMs"] = Math.Round(ms.Count == 0 ? 0 : ms.Average(), 4);
            result[$"{k}_p50Ms"] = Math.Round(Bench.Percentile(ms, 0.5), 4);
            result[$"{k}_p99Ms"] = Math.Round(Bench.Percentile(ms, 0.99), 4);
            result[$"{k}_maxMs"] = Math.Round(ms.Count == 0 ? 0 : ms.Max(), 4);
        }
    }
}

/// <summary>
/// The scenarios' fixed spots, picked from the save with <c>survey</c> (README "Benchmark").
/// </summary>
static class Spots
{
    /// <summary>
    /// Squin's town centre (the TownPlacement), 16,821 units from the leader at the Hub (-51400, 3674).
    /// </summary>
    public static readonly Vector2 Squin = new(-62461, 16347);

    /// <summary>
    /// Squin's east gate (building 18.35:5-rebirth-INGAME, posted by 'Shek Gate Guards'): door at (-61475, 376, 16143), facing out along
    /// (0.94, -0.34). Outside: 200 units out from the door; inside: 280 units in.
    /// </summary>
    public static readonly Vector2 GateOutside = new(-61287, 16075);

    public static readonly Vector2 GateInside = new(-61738, 16238);

    /// <summary>
    /// The large members spawned for <c>squad-mixed</c> (from <c>survey</c>'s list of large races): a Swamp Turtle (RACE footprint 25) and a
    /// Pack Beast (Garru, footprint 7).
    /// </summary>
    public const string SwampTurtle = "3988-gamedata.base", PackBeast = "3999-gamedata.base";
}
