using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Probes;

/// <summary>
/// The probes and their patch code. Every patch is read-only: prefixes return void and only take a timestamp, postfixes and the finalizer read
/// arguments and results and write only this mod's own counters (<see cref="Telemetry.Session"/>), never game state, and never throw (each body
/// catches, counts the fault and keeps going; a probe faulting <see cref="Probe.FaultLimit"/> times switches off). Path probes run on the game's
/// path threads and read nothing of the <c>World</c>; movement probes run in the movement phase (parallel or serial) and read only the walker the
/// game passed in.
/// </summary>
static class ProbeSet
{
    const string Nav = "Meitou.Simulation.Navigation.";

    /// <summary>
    /// The MeitouClient versions the probe targets were checked on (IL diff, tests and the mod check). On another version the probes still resolve
    /// by name and parameter types, and the report says the version was not checked.
    /// </summary>
    public const string CheckedOn = "0.61.0";

    /// <summary>Whether <paramref name="gameVersion"/> (as "major.minor.patch", any build suffix ignored) is one of <see cref="CheckedOn"/>.</summary>
    public static bool Checked(string gameVersion)
    {
        string plain = gameVersion.Split('+', ' ')[0];
        return CheckedOn.Split(", ").Contains(plain);
    }
    const string Mov = "Meitou.Simulation.Movement.";

    /// <summary>
    /// A path request: every request reaches the internal FindPath(from, to, agent, road); FindPath(from, to, agent) only forwards to it and is
    /// small enough to be inlined, so a patch there might never run.
    /// </summary>
    public static readonly Probe FindPath = new("find-path", Nav + "NavmeshWalkability", "FindPath", ["Vector3", "Vector3", "NavAgent", "List`1"]);

    /// <summary>
    /// The other request entry: the next legs of a road route the walker already follows (PathService asks it before FindPath).
    /// </summary>
    public static readonly Probe ContinueRoad = new("continue-road", Nav + "NavmeshWalkability", "ContinueRoad",
        ["Vector3", "Vector3", "RoadWaypoint[]", "Int32", "RoadExitProof", "NavAgent"]);

    /// <summary>
    /// One whole corridor search. NavQuery.Search below it runs up to three times for one search (a short first try, then along or without the
    /// plan of squares), so it is this method that counts as one; the polygons and the plan's own work are in the scratch it leaves behind.
    /// </summary>
    public static readonly Probe Search = new("search", Nav + "NavQuery", "RunSearch",
        ["NavRef", "Vector3", "NavRef", "Vector3", "NavAgent", "String", "Int64", "GateSearchCache", "SearchScratch&"]);

    /// <summary>
    /// The nearest way toward a goal a plan of squares found shut off. The game books the search before it a second time here (it puts that
    /// search's result back with the method that also counts), so NavQuery.Stats is this much higher than the searches run.
    /// </summary>
    public static readonly Probe BookedTwice = new("planned-partial", Nav + "NavQuery", "PlannedPartial",
        ["SearchScratch", "SquarePlan", "NavRef", "Vector3", "NavAgent"]);
    public static readonly Probe Remembered = new("unreachable-memory", Nav + "NavmeshWalkability", "Remembered",
        ["NavWorld", "Vector3", "Vector3", "NavAgent", "Nullable`1", "Int32"]);
    public static readonly Probe Blocked = new("blocked-repath", Mov + "MovementSystem", "AsksAgainBlocked", ["World", "CharacterHot&", "CharacterCold"]);
    public static readonly Probe GaveUp = new("walk-given-up", Mov + "MovementSystem", "DropBlocked",
        ["World", "Int32", "CharacterHot&", "CharacterCold", "Single", "Single"]);
    public static readonly Probe Held = new("order-held", Mov + "MovementSystem", "LogHeld", ["World", "CharacterHot&", "CharacterCold", "Boolean"]);
    public static readonly Probe Dropped = new("order-dropped", Mov + "MovementSystem", "LogDropped", ["World", "CharacterHot&", "CharacterCold", "String"]);
    public static readonly Probe UnderEnd = new("under-path-end", Mov + "MovementSystem", "LeftUnderEnd",
        ["World", "Int32", "CharacterHot&", "CharacterCold", "StepState&"]);
    public static readonly Probe NoPath = new("no-path", Mov + "MovementSystem", "NoPathFound", ["World", "Int32", "CharacterHot&", "CharacterCold", "Boolean"]);
    public static readonly Probe GateSearch = new("gate-search", Nav + "GateCodeFlood", "Search", ["NavRef", "Vector3", "NavRef", "Vector3", "HashSet`1"]);
    public static readonly Probe GatePass = new("gate-pass", Nav + "NavSystem", "LabelGates", []);

    /// <summary>
    /// The path service answering one request (<c>PathService.Answer</c>, on the path thread, or inside <c>Submit</c> when paths are synchronous):
    /// the request's character, so the request probes know who asked.
    /// </summary>
    public static readonly Probe PathAnswer = new("path-answer", Mov + "PathService", "Answer", ["PathRequest"]);

    /// <summary>The movement system submitting a walker's path request (main thread): who it is, the queue after it, and repath resubmits.</summary>
    public static readonly Probe SubmitPath = new("submit-path", Mov + "MovementSystem", "SubmitPath", ["World", "Int32", "CharacterHot&", "CharacterCold"]);

    /// <summary>A repath command (<c>MovementSystem.Repath</c>, from the client's navmesh streamer): which walkers it marked to ask again.</summary>
    public static readonly Probe Repath = new("repath", Mov + "MovementSystem", "Repath", ["World", "RepathCommand"]);

    /// <summary>
    /// Every probe, in report order.
    /// </summary>
    public static readonly Probe[] All =
        [FindPath, ContinueRoad, Search, BookedTwice, Remembered, Blocked, GaveUp, Held, Dropped, UnderEnd, NoPath, GateSearch, GatePass, PathAnswer, SubmitPath, Repath];

    /// <summary>The probes that count path requests (requests are measured when one of them is active).</summary>
    public static readonly Probe[] RequestProbes = [FindPath, ContinueRoad];

    /// <summary>Why path requests are not measured on this game version; null when they are.</summary>
    public static string? RequestsNotMeasured => FindPath.State == ProbeState.Active ? null
        : $"probe {FindPath.Name}: {FindPath.State}, {FindPath.Detail}";

    /// <summary>
    /// Where probe messages go (the mod's log); set by <see cref="Install"/>.
    /// </summary>
    public static Action<string>? Log;

    /// <summary>
    /// The engine's limits, read from the game at install (constants are compiled into callers, so this mod's own copies could be stale).
    /// </summary>
    static int s_maxIterations = 100000, s_blockedLimit = 3, s_provisionalLimit = 5;

    /// <summary>
    /// MeitouClient's <c>MovementSystem.DirectDistance</c> (a follower within it steers straight at its slot), read from the game at install.
    /// </summary>
    public static float FollowerNear { get; private set; } = 50;

    /// <summary>
    /// Reads the polygons of the search this thread just ran (<c>NavQuery</c>'s per-thread scratch, its <c>Iterations</c>).
    /// </summary>
    static Func<int>? s_iterations;

    static bool s_installed;

    /// <summary>
    /// Installs every probe whose target exists and cannot be inlined; logs once per probe left out. Safe to call once per process.
    /// </summary>
    public static void Install(Harmony harmony, Action<string> log)
    {
        Log = log;
        if (s_installed) return;
        s_installed = true;

        OtherMods.OwnId = harmony.Id;
        SquadReader.Prepare();
        if (SquadReader.Why is { } noSquads) log($"squad routes not read: {noSquads}");
        var sim = typeof(NavmeshWalkability).Assembly;
        s_maxIterations = Constant(typeof(NavQuery), "MaxIterations", s_maxIterations);
        s_blockedLimit = Constant(typeof(MovementSystem), "BlockedRepathLimit", s_blockedLimit);
        s_provisionalLimit = Constant(typeof(MovementSystem), "ProvisionalBlockedLimit", s_provisionalLimit);
        FollowerNear = typeof(MovementSystem).GetField("DirectDistance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.GetRawConstantValue() is float near ? near : FollowerNear;
        Telemetry.Session.SetEngineStart(NavQuery.Stats);
        Telemetry.Session.MainThread = Environment.CurrentManagedThreadId;
        s_connections = typeof(NavSystem).GetField("_connections", BindingFlags.NonPublic | BindingFlags.Instance);
        s_asked = s_connections?.FieldType.GetProperty("Asked");
        s_searched = s_connections?.FieldType.GetProperty("Searched");

        var own = typeof(ProbeSet);
        Patch(harmony, sim, FindPath, prefix: own.GetMethod(nameof(FindPathPrefix), Flags), finalizer: own.GetMethod(nameof(FindPathFinalizer), Flags));
        Patch(harmony, sim, ContinueRoad, prefix: own.GetMethod(nameof(FindPathPrefix), Flags),
            finalizer: own.GetMethod(nameof(ContinueRoadFinalizer), Flags));
        Patch(harmony, sim, Search, postfix: own.GetMethod(nameof(SearchPostfix), Flags), prepare: PrepareSearch);
        Patch(harmony, sim, BookedTwice, postfix: own.GetMethod(nameof(BookedTwicePostfix), Flags), prepare: PrepareSearch);
        Patch(harmony, sim, Remembered, postfix: own.GetMethod(nameof(RememberedPostfix), Flags));
        Patch(harmony, sim, Blocked, postfix: own.GetMethod(nameof(BlockedPostfix), Flags));
        Patch(harmony, sim, GaveUp, postfix: own.GetMethod(nameof(GaveUpPostfix), Flags));
        Patch(harmony, sim, Held, postfix: own.GetMethod(nameof(HeldPostfix), Flags));
        Patch(harmony, sim, Dropped, postfix: own.GetMethod(nameof(DroppedPostfix), Flags));
        Patch(harmony, sim, UnderEnd, postfix: own.GetMethod(nameof(UnderEndPostfix), Flags));
        Patch(harmony, sim, NoPath, postfix: own.GetMethod(nameof(NoPathPostfix), Flags));
        Patch(harmony, sim, GateSearch, prefix: own.GetMethod(nameof(GateSearchPrefix), Flags), finalizer: own.GetMethod(nameof(GateSearchFinalizer), Flags));
        Patch(harmony, sim, GatePass, prefix: own.GetMethod(nameof(GatePassPrefix), Flags), finalizer: own.GetMethod(nameof(GatePassFinalizer), Flags));
        Patch(harmony, sim, PathAnswer, prefix: own.GetMethod(nameof(AnswerPrefix), Flags), finalizer: own.GetMethod(nameof(AnswerFinalizer), Flags));
        Patch(harmony, sim, SubmitPath, prefix: own.GetMethod(nameof(SubmitPathPrefix), Flags), postfix: own.GetMethod(nameof(SubmitPathPostfix), Flags));
        Patch(harmony, sim, Repath, prefix: own.GetMethod(nameof(RepathPrefix), Flags), postfix: own.GetMethod(nameof(RepathPostfix), Flags));
        BlockReader.Prepare();
        Warm();

        foreach (var p in All.Where(p => p.State is not (ProbeState.Active or ProbeState.NotInVersion)))
            log($"probe {p.Name} left out: {p.State}, {p.Detail} ({p.Target})");
        foreach (var p in All.Where(p => p.State == ProbeState.Active && p.Tried.Count > 0))
            log($"probe {p.Name} on {p.Target} (MeitouClient {p.UsedVersions}); not taken: {string.Join("; ", p.Tried)}");
        int optionalAbsent = All.Count(p => p.State == ProbeState.NotInVersion);
        log($"probes: {All.Count(p => p.State == ProbeState.Active)} of {All.Length - optionalAbsent} active"
            + (optionalAbsent > 0 ? $" ({optionalAbsent} optional not in this version)" : ""));
        if (RequestsNotMeasured is { } why) log("path requests not measured on this version: " + why);
    }

    const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;

    static void Patch(Harmony harmony, Assembly sim, Probe probe, MethodInfo? prefix = null, MethodInfo? postfix = null, MethodInfo? finalizer = null,
        Func<MethodInfo, string?>? prepare = null)
    {
        try
        {
            if (probe.Resolve(sim) is not { } target) return;
            if (prepare?.Invoke(target) is { } refused)
            {
                probe.LeaveOut(ProbeState.PatchFailed, refused);
                return;
            }

            probe.Patch(harmony, target, prefix, postfix, finalizer);
        }
        catch (Exception e)
        {
            probe.LeaveOut(ProbeState.PatchFailed, $"{e.GetType().Name}: {e.Message}");
        }
    }

    static int Constant(Type type, string name, int fallback) =>
        type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue() is int v ? v : fallback;

    /// <summary>
    /// Builds the reader of the last search's polygon count: the private per-thread <c>NavQuery.s_searchScratch</c> and its <c>Iterations</c>.
    /// </summary>
    static string? PrepareSearch(MethodInfo target)
    {
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var scratch = typeof(NavQuery).GetField("s_searchScratch", any);
        var iterations = scratch?.FieldType.GetField("Iterations", any);
        if (scratch is not { IsStatic: true } || iterations?.FieldType != typeof(int)) return "NavQuery.s_searchScratch has no int Iterations";

        var dm = new DynamicMethod("SearchIterations", typeof(int), [], typeof(NavQuery).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        var none = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, scratch);
        il.Emit(OpCodes.Brfalse, none);
        il.Emit(OpCodes.Ldsfld, scratch);
        il.Emit(OpCodes.Ldfld, iterations);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(none);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        s_iterations = dm.CreateDelegate<Func<int>>();
        return null;
    }

    #region Path probes (path threads)

    /// <summary>
    /// The current thread's FindPath being measured: nesting depth, polygons its searches expanded, whether one hit the limit, whether the
    /// unreachable memory answered.
    /// </summary>
    [ThreadStatic] static int t_depth;

    [ThreadStatic] static int t_polygons;
    [ThreadStatic] static bool t_limit;
    [ThreadStatic] static bool t_remembered;

    /// <summary>The prefix of both request probes (FindPath and ContinueRoad: they never call each other, the depth counts any nesting).</summary>
    static void FindPathPrefix(out long __state)
    {
        __state = 0;
        try
        {
            if (!Telemetry.On || !(FindPath.On || ContinueRoad.On)) return;
            if (t_depth++ > 0)
            {
                __state = -1;
                return;
            }

            t_polygons = 0;
            t_limit = t_remembered = false;
            __state = Stopwatch.GetTimestamp();
        }
        catch (Exception e)
        {
            FindPath.Fault(e);
        }
    }

    /// <summary>
    /// A finalizer, not a postfix, so the depth is restored even when the game's FindPath throws; it returns void, so Harmony rethrows the
    /// game's exception unchanged.
    /// </summary>
    static void FindPathFinalizer(NavmeshWalkability __instance, Vector3 __0, Vector3 __1, NavAgent __2, PathResult? __result, long __state,
        Exception? __exception) => EndRequest(FindPath, __instance, __0, __1, __2, __result, __state, __exception);

    /// <summary>ContinueRoad's finalizer: its agent is the sixth argument.</summary>
    static void ContinueRoadFinalizer(NavmeshWalkability __instance, Vector3 __0, Vector3 __1, NavAgent __5, PathResult? __result, long __state,
        Exception? __exception) => EndRequest(ContinueRoad, __instance, __0, __1, __5, __result, __state, __exception);

    static void EndRequest(Probe probe, NavmeshWalkability walk, Vector3 __0, Vector3 __1, NavAgent __2, PathResult? __result, long __state,
        Exception? __exception)
    {
        if (__state == 0) return;
        try
        {
            t_depth--;
            if (__state < 0)
            {
                Telemetry.Session.RecordNested();
                return;
            }
            if (__exception is not null || __result is null) return;

            long ticks = Stopwatch.GetTimestamp() - __state;
            var outcome = !__result.Found ? __result.Unreachable ? Outcome.Unreachable : Outcome.NotFound
                : __result.IsProvisional ? Outcome.Provisional : Outcome.Exact;
            var record = new PathRecord(__0, __1, __2?.Radius ?? 0, __2?.DoorsClosed ?? false, ticks, t_polygons, outcome, t_limit, t_remembered,
                Telemetry.Session.Seconds, t_who);
            bool noPath = outcome is Outcome.Unreachable or Outcome.NotFound;
            Telemetry.Session.RecordPath(record, Telemetry.Lines, t_limit || noPath ? () => PocketOf(walk, __1) : null);
            probe.Hit();
        }
        catch (Exception e)
        {
            probe.Fault(e);
        }
    }

    /// <summary>The goal-pocket hint, worked out once per repeating pair on the path thread (a bounded flood of at most 300 polygons).</summary>
    static string? PocketOf(NavmeshWalkability walk, Vector3 goal)
    {
        try
        {
            return Pocket.Describe(walk, goal);
        }
        catch (Exception e)
        {
            return $"not read ({e.GetType().Name})";
        }
    }

    /// <summary>Who the path request being answered on this thread is for (set by the path-answer probe; null outside the path service).</summary>
    [ThreadStatic] static WhoInfo? t_who;

    /// <summary>The request being answered on this thread: whether one is, its searches and their polygons, wherever they ran from.</summary>
    [ThreadStatic] static bool t_answering;

    [ThreadStatic] static int t_answerSearches;
    [ThreadStatic] static long t_answerPolygons;

    static void AnswerPrefix(PathRequest __0, out long __state)
    {
        __state = 0;
        try
        {
            if (!Telemetry.On || !PathAnswer.On) return;
            t_who = Telemetry.Session.Who.Get(__0.Character);
            t_answering = true;
            t_answerSearches = 0;
            t_answerPolygons = 0;
            __state = Stopwatch.GetTimestamp();
            PathAnswer.Hit();
        }
        catch (Exception e)
        {
            PathAnswer.Fault(e);
        }
    }

    /// <summary>After an answer: which kind of route it was, read from the request's squad route (the plan has run, so it knows how it went).</summary>
    static void AnswerFinalizer(PathRequest __0, PathAnswer __result, long __state, Exception? __exception)
    {
        if (__state == 0) return;
        t_who = null;
        t_answering = false;
        try
        {
            long ticks = Stopwatch.GetTimestamp() - __state;
            if (__exception is not null) return;
            var (kind, ownWay) = SquadReader.Read(__0);
            Telemetry.Session.Squads.Record(kind, t_answerSearches, t_answerPolygons, ticks, ownWay, __result.Path is { Found: false } path && !SquadReader.GoesOn(path));
        }
        catch (Exception e)
        {
            PathAnswer.Fault(e);
        }
    }

    static void SearchPostfix()
    {
        try
        {
            if (!Telemetry.On || !Search.On || s_iterations is null) return;

            int iterations = s_iterations();
            bool limit = iterations > s_maxIterations;
            var caller = t_depth > 0 ? Caller.Request : t_gate > 0 ? Caller.GatePass : t_answering ? Caller.PathService : Caller.Other;
            Telemetry.Session.RecordSearch(iterations, limit, caller);
            if (caller == Caller.GatePass && t_inPass)
            {
                t_passSearches++;
                t_passPolygons += iterations;
                if (limit) t_passLimits++;
            }
            if (t_depth > 0)
            {
                t_polygons += iterations;
                t_limit |= limit;
            }
            if (t_answering)
            {
                t_answerSearches++;
                t_answerPolygons += iterations;
            }
            Search.Hit();
        }
        catch (Exception e)
        {
            Search.Fault(e);
        }
    }

    static void BookedTwicePostfix()
    {
        try
        {
            if (!Telemetry.On || !BookedTwice.On || s_iterations is null) return;
            Telemetry.Session.RecordBookedTwice(s_iterations());
            BookedTwice.Hit();
        }
        catch (Exception e)
        {
            BookedTwice.Fault(e);
        }
    }

    static void RememberedPostfix(PathResult? __result)
    {
        try
        {
            if (!Remembered.On || __result is null || t_depth == 0) return;

            t_remembered = true;
            Remembered.Hit();
        }
        catch (Exception e)
        {
            Remembered.Fault(e);
        }
    }

    #endregion

    #region Gate-code pass probes (the pass's pool thread)

    /// <summary>Inside GateCodeFlood.Search (the gate pass's connection test) on this thread: its searches count as the gate pass's.</summary>
    [ThreadStatic] static int t_gate;

    /// <summary>Inside NavSystem.LabelGates on this thread, and what its searches did so far.</summary>
    [ThreadStatic] static bool t_inPass;

    [ThreadStatic] static int t_passSearches, t_passLimits;
    [ThreadStatic] static long t_passPolygons;

    /// <summary>NavSystem's private GateConnectionMemo and its Asked and Searched counts (read once per pass); null when the shape differs.</summary>
    static FieldInfo? s_connections;
    static PropertyInfo? s_asked, s_searched;

    /// <summary>The zones the last pass saw (packed X, Z), to tell what changed: only the one labelling thread at a time touches it.</summary>
    static HashSet<long>? s_lastZones;

    static void GateSearchPrefix(out long __state)
    {
        __state = 0;
        try
        {
            if (!Telemetry.On || !GateSearch.On) return;
            t_gate++;
            __state = Stopwatch.GetTimestamp();
        }
        catch (Exception e)
        {
            GateSearch.Fault(e);
        }
    }

    static void GateSearchFinalizer(long __state)
    {
        if (__state == 0) return;
        try
        {
            t_gate--;
            Telemetry.Session.RecordGateSearch(Stopwatch.GetTimestamp() - __state);
            GateSearch.Hit();
        }
        catch (Exception e)
        {
            GateSearch.Fault(e);
        }
    }

    static void GatePassPrefix(out long __state)
    {
        __state = 0;
        try
        {
            if (!Telemetry.On || !GatePass.On) return;
            t_inPass = true;
            t_passSearches = t_passLimits = 0;
            t_passPolygons = 0;
            __state = Stopwatch.GetTimestamp();
        }
        catch (Exception e)
        {
            GatePass.Fault(e);
        }
    }

    /// <summary>
    /// After a gate-code pass: its time, the zones loaded and how they changed since the last pass (the pass is run after a zone's navmesh went
    /// live or zones were dropped; doors do not start one), its gates, its connection tests (asked, searched again), searches and thread.
    /// </summary>
    static void GatePassFinalizer(NavSystem __instance, NavGateRegions? __result, long __state)
    {
        if (__state == 0) return;
        try
        {
            long ticks = Stopwatch.GetTimestamp() - __state;
            t_inPass = false;
            var world = __instance.Walkability.World;
            var zones = new HashSet<long>();
            for (int i = 0; i < world.ZoneCount; i++)
            {
                var mesh = world.Mesh(i);
                zones.Add(((long)mesh.ZoneX << 32) | (uint)mesh.ZoneZ);
            }
            var last = s_lastZones;
            int added = last is null ? zones.Count : zones.Count(z => !last.Contains(z));
            int removed = last is null ? 0 : last.Count(z => !zones.Contains(z));
            s_lastZones = zones;
            int asked = -1, searched = -1;
            if (s_connections?.GetValue(__instance) is { } memo)
            {
                asked = s_asked?.GetValue(memo) is int a ? a : -1;
                searched = s_searched?.GetValue(memo) is int b ? b : -1;
            }
            var thread = Thread.CurrentThread;
            var s = Telemetry.Session;
            s.RecordGatePass(new GatePassRecord(s.GameTick, s.Seconds, ticks, zones.Count, added, removed, last is null, __result?.Gates.Count ?? -1,
                asked, searched, t_passSearches, t_passPolygons, t_passLimits, thread.ManagedThreadId, thread.IsThreadPoolThread,
                thread.ManagedThreadId == s.MainThread), Telemetry.Lines);
            GatePass.Hit();
        }
        catch (Exception e)
        {
            t_inPass = false;
            GatePass.Fault(e);
        }
    }

    #endregion

    #region Movement probes (movement phase)

    static void BlockedPostfix(World __0, ref CharacterHot __1, CharacterCold __2)
    {
        try
        {
            if (!Telemetry.On || !Blocked.On) return;

            bool provisional = __1.PathCursor >= __2.PathExact;
            int count = provisional ? __2.ProvisionalBlocked : __2.BlockedRepaths;
            int limit = provisional ? s_provisionalLimit : s_blockedLimit;
            Telemetry.Session.RecordMove(Make(MoveEvent.BlockedRepath, __0, __1, __2, count, null), keepLine: false);
            if (count == limit + 1)
            {
                Capture(provisional ? MoveEvent.ProvisionalLimit : MoveEvent.BlockedLimit, __0, SlotOf(__0, ref __1), __1, __2, count, null);
                Telemetry.Session.Recent.Block(__2, __0.Tick);
                Telemetry.Session.RecordMove(Make(provisional ? MoveEvent.ProvisionalLimit : MoveEvent.BlockedLimit, __0, __1, __2, count, null),
                    Telemetry.Lines);
            }
            Blocked.Hit();
        }
        catch (Exception e)
        {
            Blocked.Fault(e);
        }
    }

    static void GaveUpPostfix(World __0, int __1, ref CharacterHot __2, CharacterCold __3, float __4, float __5)
    {
        try
        {
            if (!Telemetry.On || !GaveUp.On) return;

            var kind = __3.IsPlayer ? MoveEvent.GaveUpPlayer : MoveEvent.GaveUpNpc;
            Capture(kind, __0, __1, __2, __3, Math.Max(__3.BlockedRepaths, __3.ProvisionalBlocked), new Vector2(__4, __5));
            Telemetry.Session.Recent.Block(__3, __0.Tick);
            Telemetry.Session.RecordMove(Make(kind, __0, __2, __3, Math.Max(__3.BlockedRepaths, __3.ProvisionalBlocked), null), Telemetry.Lines);
            GaveUp.Hit();
        }
        catch (Exception e)
        {
            GaveUp.Fault(e);
        }
    }

    static void HeldPostfix(World __0, ref CharacterHot __1, CharacterCold __2, bool __3)
    {
        try
        {
            if (!Telemetry.On || !Held.On) return;

            int count = __3 ? __2.ProvisionalBlocked : __2.BlockedRepaths;
            Telemetry.Session.RecordMove(Make(MoveEvent.OrderHeld, __0, __1, __2, count, __3 ? "provisional part" : "navmesh part"), Telemetry.Lines);
            Held.Hit();
        }
        catch (Exception e)
        {
            Held.Fault(e);
        }
    }

    static void DroppedPostfix(World __0, ref CharacterHot __1, CharacterCold __2, string __3)
    {
        try
        {
            if (!Telemetry.On || !Dropped.On || !__2.IsPlayer) return;

            Telemetry.Session.RecordMove(Make(MoveEvent.OrderDropped, __0, __1, __2, 0, __3), Telemetry.Lines);
            Dropped.Hit();
        }
        catch (Exception e)
        {
            Dropped.Fault(e);
        }
    }

    static void UnderEndPostfix(World __0, ref CharacterHot __2, CharacterCold __3)
    {
        try
        {
            if (!Telemetry.On || !UnderEnd.On) return;

            Telemetry.Session.RecordMove(Make(MoveEvent.UnderEnd, __0, __2, __3, 0, null), keepLine: false);
            UnderEnd.Hit();
        }
        catch (Exception e)
        {
            UnderEnd.Fault(e);
        }
    }

    static void NoPathPostfix(World __0, ref CharacterHot __2, CharacterCold __3, bool __4)
    {
        try
        {
            if (!Telemetry.On || !NoPath.On) return;

            var kind = __3.IsPlayer ? MoveEvent.NoPathPlayer : MoveEvent.NoPathNpc;
            Telemetry.Session.Recent.NoPath(__3, __0.Tick);
            Telemetry.Session.RecordMove(Make(kind, __0, __2, __3, 0, __4 ? "unreachable" : null), keepLine: false);
            NoPath.Hit();
        }
        catch (Exception e)
        {
            NoPath.Fault(e);
        }
    }

    static MoveRecord Make(MoveEvent kind, World world, in CharacterHot n, CharacterCold cold, int count, string? why) =>
        new(kind, cold.Name, cold.Race?.Name ?? "", cold.SquadId, cold.IsPlayer, n.Position, n.Goal, count, world.Tick, 0, why);

    /// <summary>
    /// The slot of the walker the game handed over by reference: its offset in the table's <c>Next</c> span, checked against the span's length
    /// (-1 when the reference is not into it).
    /// </summary>
    static int SlotOf(World world, ref CharacterHot hot)
    {
        var next = world.Characters.Next;
        if (next.Length == 0) return -1;
        long offset = (long)Unsafe.ByteOffset(ref next[0], ref hot);
        int size = Unsafe.SizeOf<CharacterHot>();
        if (offset < 0 || offset % size != 0) return -1;
        long slot = offset / size;
        return slot < next.Length ? (int)slot : -1;
    }

    /// <summary>
    /// Copies the walker's own state at a block limit or a given-up walk (capped: one per character per game minute, a few per minute in all);
    /// the sampler works out the rest at the end of the tick. Only with event lines on.
    /// </summary>
    /// <param name="step">The held step's target (x, z) when the game passed it (DropBlocked does; AsksAgainBlocked does not).</param>
    static void Capture(MoveEvent kind, World world, int slot, in CharacterHot n, CharacterCold cold, int count, Vector2? step)
    {
        try
        {
            if (!Telemetry.Lines || slot < 0 || !Telemetry.Session.TakeBlockDetail(cold.Name, slot)) return;

            Telemetry.Session.BlockCaptures.Enqueue(CaptureOf(kind, world, slot, n, cold, count, step));
        }
        catch (Exception e)
        {
            Blocked.Fault(e);
        }
    }

    /// <summary>The copy of a walker's own state a block detail is worked out from (also the sampler's one-time warm-up).</summary>
    internal static BlockCapture CaptureOf(MoveEvent kind, World world, int slot, in CharacterHot n, CharacterCold cold, int count, Vector2? step)
    {
        var path = cold.Path ?? [];
        int start = Math.Max(0, Math.Min(n.PathCursor, path.Length) - 2), end = Math.Min(path.Length, n.PathCursor + 3);
        var window = end > start ? path[start..end] : [];
        long stepTick = step is null ? -1 : world.Tick;
        var running = cold.Running;
        return new BlockCapture(kind, slot, n.Generation, cold.Name, cold.Race?.Name ?? "", cold.SquadId, cold.IsPlayer,
            world.Tick, Telemetry.Session.GameMinute, n.Position, n.Goal, CombatSteering.Radius(cold), n.PathCursor, path.Length, cold.PathExact, window,
            start, step, stepTick, n.Task, running?.Row.ToString(), running?.Target.Slot ?? -1, running?.Target.Generation ?? 0, running?.Site, count);
    }

    #endregion

    /// <summary>
    /// Compiles the code that runs only on rare events (block details, goal hints, repeating requests, the queue's bursts, the time-sliced logs)
    /// ahead of time, on a background thread at install: tiered compilation is off in the game, so its first call would otherwise be compiled
    /// in the middle of a tick (6-11 ms measured at the first block detail). Compiling changes nothing the game does; a failure is ignored.
    /// </summary>
    static void Warm()
    {
        var thread = new Thread(() =>
        {
            Type[] types = [typeof(BlockReader), typeof(Pocket), typeof(RepeatTable), typeof(RepeatEntry), typeof(QueueTimeline), typeof(WhoTable),
                typeof(WhoInfo), typeof(HotspotMap), typeof(Session), typeof(ProbeSet), typeof(StuckSampler), typeof(SlicedLog<PathRecord>),
                typeof(SlicedLog<MoveRecord>), typeof(SlicedLog<SeparationRecord>), typeof(SlicedLog<GatePassRecord>), typeof(SlicedLog<BlockDetail>),
                typeof(SlicedLog<QueueBurst>)];
            var seen = new HashSet<Type>();
            var queue = new Queue<Type>(types);
            while (queue.Count > 0)
            {
                var t = queue.Dequeue();
                if (!seen.Add(t)) continue;
                try
                {
                    foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                        if (!n.ContainsGenericParameters) queue.Enqueue(n);
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static
                                 | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters) continue;
                        try
                        {
                            if (t.IsGenericType) RuntimeHelpers.PrepareMethod(m.MethodHandle, [.. t.GetGenericArguments().Select(a => a.TypeHandle)]);
                            else RuntimeHelpers.PrepareMethod(m.MethodHandle);
                        }
                        catch
                        {
                            // A method that cannot be compiled ahead is compiled on its first call, as without this.
                        }
                    }
                }
                catch
                {
                    // Same.
                }
            }
        })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "MeitouPathTelemetry warm-up" };
        thread.Start();
    }

    #region Who asks, the queue and repaths

    static void SubmitPathPrefix(World __0, int __1, ref CharacterHot __2, CharacterCold __3)
    {
        try
        {
            if (!Telemetry.On || !SubmitPath.On) return;
            var who = Telemetry.Session.Who;
            var before = who.Get(__1);
            string task = ((CharacterTask)__2.Task).ToString();
            var running = __3.Running;
            string? row = running?.Row.ToString();
            string? target = null;
            if (running is { } r && !r.Target.IsNone && __0.Characters.IsAlive(r.Target)) target = __0.Characters.Cold(r.Target.Slot)?.Name;
            string race = __3.Race?.Name ?? "";
            if (before is not null && before.Generation == __2.Generation && ReferenceEquals(before.Name, __3.Name) && before.Race == race
                && before.Squad == __3.SquadId && before.Player == __3.IsPlayer && before.Task == task && before.Row == row && before.Target == target
                && before.Site == running?.Site) return;
            who.Set(__1, new WhoInfo(__3.Name, race, __3.SquadId, __3.IsPlayer, task, row, target, running?.Site, __1, __2.Generation));
        }
        catch (Exception e)
        {
            SubmitPath.Fault(e);
        }
    }

    static void SubmitPathPostfix(MovementSystem __instance, int __1, ref CharacterHot __2)
    {
        try
        {
            if (!Telemetry.On || !SubmitPath.On) return;
            var s = Telemetry.Session;
            int pending = __instance.Paths.Pending;
            s_lastPending = pending;
            s.Queue.Submit((long)s.GameSeconds, s.GameMinute, __1, pending, QueueTimeline.ZoneName(__2.Position), ((CharacterTask)__2.Task).ToString());
            SubmitPath.Hit();
        }
        catch (Exception e)
        {
            SubmitPath.Fault(e);
        }
    }

    static volatile int s_lastPending;

    /// <summary>The queue as the last submit or the sampler saw it.</summary>
    internal static int LastPending { get => s_lastPending; set => s_lastPending = value; }

    /// <summary>Which slots needed a path before the repath command ran (main thread, reused).</summary>
    static bool[] s_needBefore = new bool[256];

    static void RepathPrefix(World __0, out bool __state)
    {
        __state = false;
        try
        {
            if (!Telemetry.On || !Repath.On) return;
            var next = __0.Characters.Next;
            if (s_needBefore.Length < next.Length) s_needBefore = new bool[next.Length + 64];
            for (int i = 0; i < next.Length; i++) s_needBefore[i] = (next[i].Flags & (ushort)MoveFlags.NeedPath) != 0;
            __state = true;
        }
        catch (Exception e)
        {
            Repath.Fault(e);
        }
    }

    static void RepathPostfix(World __0, RepathCommand __1, bool __state)
    {
        if (!__state) return;
        try
        {
            var next = __0.Characters.Next;
            var marked = new List<int>();
            for (int i = 0; i < next.Length && i < s_needBefore.Length; i++)
                if (!s_needBefore[i] && next[i].Alive && (next[i].Flags & (ushort)MoveFlags.NeedPath) != 0) marked.Add(i);
            var s = Telemetry.Session;
            s.Queue.Repath(s.GameTick, (long)s.GameSeconds, s.GameMinute, __1?.Zones?.Count ?? 0, marked, s_lastPending);
            Repath.Hit();
        }
        catch (Exception e)
        {
            Repath.Fault(e);
        }
    }

    #endregion
}
