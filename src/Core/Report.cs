using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Meitou.Data.World;
using MeitouPathTelemetry.Probes;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// The session report, as plain text and as JSON, from a <see cref="Session"/> and the probes' states. Built on demand (the button, the periodic
/// save, the game's exit), never on a hot path.
/// </summary>
static class Report
{
    public const string TextFile = "path-telemetry.txt", JsonFile = "path-telemetry.json";

    /// <summary>
    /// The report's format: 1 for 0.1.0, 2 for 0.2.0 (hotspots, sample), 3 for 0.3.0 (searches by caller, gate-code passes, engine guards), 4 for
    /// 0.3.1 (requests measured or not at the top, the guards' reasons, the probe table with each probe's target per version), 5 for 0.4.0 (who
    /// asks: repeating requests with names and goal-pocket hints, names per hotspot, block details, the queue timeline and repath commands, the
    /// guards' extra counters, event lines kept across the session in game-time slices), 6 for 0.4.2 (walker fixes), 7 for 0.5.0 (squad routes, other
    /// mods' patches, the path service's own searches as a caller, searches the game books twice; the engine guards are gone).
    /// </summary>
    public const int Format = 7;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly string[] ReachNames = ["short (<1000)", "mid (1000-8000)", "long (>=8000)"];

    /// <summary>
    /// What else the report says: the game and mod versions, the engine's own counters now (<c>NavQuery.Stats</c>), and where it came from.
    /// </summary>
    public sealed record Context(string GameVersion, string ModVersion, (long Searches, long Expanded, long Exhausted) EngineNow, string Origin,
        WalkerFixesStatus.Snapshot? Walkers = null);

    /// <summary>
    /// A position as the report shows it: the zone (as MeitouClient names zones, e.g. 20.32) and the coordinates.
    /// </summary>
    public static string Where(Vector3 p) => FormattableString.Invariant($"zone {WorldLayout.ZoneOf(p.X, p.Z)} ({p.X:0}, {p.Y:0}, {p.Z:0})");

    public static string Where(Vector2 p) => FormattableString.Invariant($"zone {WorldLayout.ZoneOf(p.X, p.Y)} ({p.X:0}, {p.Y:0})");

    static string F(double v, string format = "0.000") => v.ToString(format, Inv);

    static string Rate(long count, double minutes) => minutes <= 0 ? "-" : F(count / minutes, "0.0");

    /// <summary>
    /// The plain-text report.
    /// </summary>
    public static string Text(Session s, Context c)
    {
        var b = new StringBuilder();
        double gameMinutes = s.GameTicks * s.TickSeconds / 60, wallMinutes = s.Seconds / 60;
        var engine = Delta(s, c);
        b.AppendLine($"{Telemetry.ModName} {c.ModVersion} report ({c.Origin}), report format {Format}");
        b.AppendLine($"MeitouClient {c.GameVersion}; session started {s.StartedAt:yyyy-MM-dd HH:mm:ss}; {F(wallMinutes, "0.0")} minutes of real "
            + $"time, {F(gameMinutes, "0.0")} minutes of game time; {s.Worlds} world(s) loaded");
        if (ProbeSet.RequestsNotMeasured is { } notMeasured)
            b.AppendLine($"PATH REQUESTS NOT MEASURED ON THIS VERSION: {notMeasured}. Request counts, times and outcomes below are 0; their searches "
                + "are counted under \"other\".");
        b.AppendLine($"Collecting: {(Telemetry.On ? "on" : "OFF")}; event lines: {(Telemetry.Lines ? "on" : "off (counting only)")}; squad cohesion: "
            + $"{(Telemetry.Cohesion ? "on" : "off")}; hotspots: {(Telemetry.Hotspots ? "on" : "off")}");
        b.AppendLine();

        b.AppendLine("== Summary");
        foreach (string line in SearchWork(s)) b.AppendLine("  " + line);
        foreach (string line in Summary(s, gameMinutes)) b.AppendLine("  " + line);
        b.AppendLine("  " + SquadLine(s));
        b.AppendLine("  " + WalkerFixesStatus.Line(c.Walkers ?? WalkerFixesStatus.NotRead) + " (now, since the game started)");
        var mods = OtherMods.Read(out string? modsWhy);
        b.AppendLine("  " + ModsLine(mods, modsWhy));
        b.AppendLine();

        string entries = string.Join(" and ", ProbeSet.RequestProbes.Where(p => p.State == ProbeState.Active).Select(p => p.Target));
        b.AppendLine($"== Path requests ({(entries.Length > 0 ? entries : "not measured")}; time per call in ms, percentiles within about 5 %)");
        b.AppendLine("class              n          mean     p50      p99      max       exact  provisional  unreachable  not-found");
        for (int r = 0; r < 3; r++)
        {
            var h = s.ByReach[r];
            b.AppendLine(string.Create(Inv, $"{ReachNames[r],-18} {h.Count,-10} {h.MeanMs,-8:0.000} {h.PercentileMs(0.5),-8:0.000} "
                + $"{h.PercentileMs(0.99),-8:0.000} {h.MaxMs,-9:0.000} {s.Outcomes[r, 0],-6} {s.Outcomes[r, 1],-12} {s.Outcomes[r, 2],-12} {s.Outcomes[r, 3]}"));
        }
        b.AppendLine($"total {s.Paths} requests ({Rate(s.Paths, gameMinutes)} per game minute); answered by the unreachable memory: {s.Remembered}; "
            + $"polygons expanded in all requests: {s.Polygons}; requests with a search at the iteration limit: {s.LimitHitPaths} (path requests only)");
        b.AppendLine($"A* searches ({ProbeSet.Search.MethodName}, every caller; a search the game runs in stages counts once): {s.Searches}, {s.SearchIterations} polygons "
            + $"expanded ({(s.Searches == 0 ? "-" : F((double)s.SearchIterations / s.Searches, "0"))} each), {s.SearchLimitHits} at the limit");
        b.AppendLine($"Engine's own counters this session (NavQuery.Stats, every caller): {engine.Searches} searches, {engine.Expanded} expanded, "
            + $"{engine.Exhausted} at the limit"
            + (s.BookedTwice.Searches > 0 ? $" (the game books {s.BookedTwice.Searches} searches, {s.BookedTwice.Polygons} polygons, twice: see NavQuery.PlannedPartial)" : ""));
        b.AppendLine($"Path service (all worlds): {s.Submitted} requests submitted, {s.Skipped} dropped as stale, at most {s.MaxPending} waiting");
        var qt = s.Queue.Totals;
        b.AppendLine($"  submits seen by SubmitPath: {qt.Submits}, of them after a repath command: {qt.FromRepath} ({Pct(qt.FromRepath, qt.Submits)}); "
            + $"repath commands: {s.Queue.Repaths().Count + qt.RepathsDropped}, walkers they marked: {qt.Marked}");
        if (s.Nested > 0) b.AppendLine($"Nested FindPath calls (measured inside their outer call): {s.Nested}");
        b.AppendLine();

        CallerSection(b, s);
        GatePassSection(b, s);
        SquadSection(b, s);
        WalkerSection(b, s, c);
        ModsSection(b, mods, modsWhy);

        b.AppendLine("== Slowest 10 requests (path requests)");
        foreach (var (_, p) in s.Slowest.Snapshot()) b.AppendLine("  " + PathLine(p));
        b.AppendLine();

        RepeatSection(b, s);

        var limits = s.LimitLines.Snapshot();
        b.AppendLine($"== Requests with a search at the iteration limit: {s.LimitHitPaths} ({limits.Count} listed, spread over the session in "
            + $"{SlicedLog<PathRecord>.SliceMinutes}-minute slices)");
        foreach (var p in limits) b.AppendLine("  " + PathLine(p));
        b.AppendLine();

        QueueSection(b, s);

        b.AppendLine("== Movement events");
        foreach (var (kind, label) in MoveLabels)
            b.AppendLine(string.Create(Inv, $"  {label,-62} {s.Count(kind),8}  ({Rate(s.Count(kind), gameMinutes)} per game minute)"));
        b.AppendLine($"  walkers stuck at the last look: {s.StuckNow}; longest stuck stretch that ended: {F(s.LongestStuckSeconds, "0")} s");
        b.AppendLine($"  stuck candidates left out: {s.StuckDrops[(int)StuckDrop.LoadGrace]} in the grace after a load, "
            + $"{s.StuckDrops[(int)StuckDrop.NotWalking]} not walking (treating, fighting, working ...), {s.StuckDrops[(int)StuckDrop.FollowerAtSlot]} "
            + "followers standing near their formation slot");
        b.AppendLine();

        CohesionSection(b, s, gameMinutes);
        HotspotSection(b, s);
        BlockSection(b, s);

        var moves = s.MoveLines.Snapshot();
        b.AppendLine($"== Movement event lines ({moves.Count} listed of {s.MoveLines.Offered} that make a line, spread over the session in "
            + $"{SlicedLog<MoveRecord>.SliceMinutes}-minute slices; block limits, given-up walks, held and dropped orders, stuck walkers)");
        foreach (var m in moves) b.AppendLine("  " + MoveLine(m, s.TickSeconds));
        b.AppendLine();

        var sample = s.Sample.Snapshot().OrderBy(l => l.Minute).ThenBy(l => l.Move?.Tick ?? l.Separation?.Tick ?? 0).ToList();
        b.AppendLine($"== Random sample of event lines from the whole session ({sample.Count} of {s.Sample.Seen}; limit hits, block limits, given-up "
            + "walks, held and dropped orders, stuck walkers, separations)");
        foreach (var l in sample) b.AppendLine("  " + SampleText(l, s.TickSeconds));
        b.AppendLine();

        b.AppendLine("== Per game minute (last 720; peak waiting: the most path requests waiting in any second of the minute)");
        b.AppendLine("  minute  requests  limit  blocked  stuck  no-path  separations  path-ms  peak-waiting");
        var peaks = PeaksByMinute(s);
        foreach (var m in s.Minutes.Snapshot())
            b.AppendLine(string.Create(Inv,
                $"  {m.Minute,6}  {m.Paths,8}  {m.LimitHits,5}  {m.Blocked,7}  {m.Stuck,5}  {m.NoPath,7}  {m.Separations,11}  {m.PathMs,7:0.0}  "
                + $"{(peaks.TryGetValue(m.Minute - 1, out int pk) ? pk.ToString(Inv) : "-"),12}"));
        b.AppendLine();

        b.AppendLine("== Probes");
        foreach (var p in ProbeSet.All)
            b.AppendLine($"  {p.Name,-20} {p.State,-11} fired {p.Fired,-9} faults {p.Faults,-3} {p.Target}  {p.Detail}");
        b.AppendLine();
        foreach (string line in ProbeTable(c.GameVersion)) b.AppendLine(line);
        return b.ToString();
    }

    static readonly string[] CallerNames = ["path requests", "gate pass", "path service", "other"];

    /// <summary>
    /// The probe table at the end: each probe's target on this game version, the versions it stands for, its IL size, state, and the targets
    /// tried before it.
    /// </summary>
    internal static List<string> ProbeTable(string gameVersion)
    {
        var lines = new List<string>
        {
            $"== Probe targets on MeitouClient {gameVersion} (target used, the versions it stands for, IL bytes, state; targets not taken)",
            ProbeSet.Checked(gameVersion)
                ? $"  this version is one the targets were checked on ({ProbeSet.CheckedOn})"
                : $"  this version was not checked (checked on {ProbeSet.CheckedOn}): the probes resolved by name and parameter types",
            "  probe                state         IL  versions        target",
        };
        foreach (var p in ProbeSet.All)
        {
            lines.Add(string.Create(Inv, $"  {p.Name,-20} {p.State,-11} {(p.Il == 0 ? "-" : p.Il.ToString(Inv)),5}  "
                + $"{(p.UsedVersions.Length == 0 ? "all" : p.UsedVersions),-14}  {p.Target}"));
            foreach (string tried in p.Tried) lines.Add($"  {"",-20} not taken: {tried}");
        }
        return lines;
    }

    /// <summary>
    /// "Where the search work went": the A* searches by caller with their polygons and share, the first lines of the summary.
    /// </summary>
    internal static List<string> SearchWork(Session s)
    {
        long total = s.SearchIterations;
        var lines = new List<string> { "Where the search work went (A* searches by caller):", "  caller          searches    polygons       share  at the limit" };
        foreach (var caller in Enum.GetValues<Caller>())
        {
            var (n, polygons, limits) = s.ByCaller(caller);
            lines.Add(string.Create(Inv, $"  {CallerNames[(int)caller],-15} {n,8}  {polygons,11}  {Pct(polygons, total),10}  {limits,12}"));
        }
        return lines;
    }

    static void CallerSection(StringBuilder b, Session s)
    {
        b.AppendLine("== A* searches by caller (time: path requests are the whole FindPath calls, the gate pass its GateCodeFlood.Search calls; the "
            + "others are not timed; path service: squad followers joining the shared way, and the nearest point to a goal out of reach)");
        b.AppendLine("  caller          searches    polygons   per search  at the limit    total ms     mean ms");
        double requestMs = s.ByReach.Sum(h => h.MeanMs * h.Count), gateMs = LatencyHistogram.ToMs(s.GateSearchTicks);
        foreach (var caller in Enum.GetValues<Caller>())
        {
            var (n, polygons, limits) = s.ByCaller(caller);
            long calls = caller == Caller.Request ? s.Paths : caller == Caller.GatePass ? ProbeSet.GateSearch.Fired : 0;
            double ms = caller == Caller.Request ? requestMs : caller == Caller.GatePass ? gateMs : double.NaN;
            b.AppendLine(string.Create(Inv, $"  {CallerNames[(int)caller],-15} {n,8}  {polygons,11}  {(n == 0 ? "-" : F((double)polygons / n, "0")),11}  "
                + $"{limits,12}  {(double.IsNaN(ms) ? "-" : F(ms, "0.0")),10}  {(double.IsNaN(ms) || calls == 0 ? "-" : F(ms / calls, "0.000")),10}"));
        }
        b.AppendLine($"  (mean ms per call: per path request, per gate connection test; {ProbeSet.GateSearch.Fired} connection tests searched)");
        b.AppendLine();
    }

    static void GatePassSection(StringBuilder b, Session s)
    {
        var passes = s.GatePasses.Snapshot();
        long n = s.GatePassCount;
        double total = LatencyHistogram.ToMs(s.GatePassTicks);
        b.AppendLine("== Gate-code passes (NavSystem.LabelGates: the game relabels gate regions after a zone's navmesh went live or zones were dropped)");
        b.AppendLine($"  passes: {n}; total {F(total, "0")} ms, mean {(n == 0 ? "-" : F(total / n, "0.0"))} ms, max {F(LatencyHistogram.ToMs(s.GatePassMaxTicks), "0.0")} ms");
        if (passes.Count > 0)
        {
            var threads = passes.GroupBy(p => p.Main ? "main thread" : p.Pool ? "pool thread" : "other thread").Select(g => $"{g.Key} {g.Count()}");
            b.AppendLine($"  threads: {string.Join(", ", threads)} (of the {passes.Count} listed)");
        }
        b.AppendLine($"  pass lines ({passes.Count} listed of {s.GatePasses.Offered}): game tick, minute, ms, zones loaded (change since the last pass), gates, "
            + "connection tests asked/searched again, searches, polygons, at the limit, thread");
        foreach (var p in passes)
            b.AppendLine(string.Create(Inv, $"  tick {p.Tick,7}  {p.SessionSeconds / 60,5:0.0} min  {LatencyHistogram.ToMs(p.Ticks),8:0.0} ms  zones {p.Zones,3} "
                + $"({(p.First ? "first pass" : p.Added == 0 && p.Removed == 0 ? "same zone set" : $"+{p.Added} -{p.Removed}")})  gates {p.Gates,3}  tests "
                + $"{p.Asked}/{p.Searched}  searches {p.Searches,4}  polygons {p.Polygons,9}  limit {p.Limits,3}  "
                + $"{(p.Main ? "main" : p.Pool ? "pool" : "other")} #{p.Thread}"));
        b.AppendLine();
    }

    static readonly string[] CauseLabels =
    [
        "blocked (a block limit or a given-up walk in the 30 s before)",
        "no path at its size (none found in the 30 s before)",
        "on its own walk (its goal far from the leader's: not following)",
        "wider than its leader (larger path radius)",
        "slower than its leader (top speed below the leader's speed)",
        "busy with another task (treating, fighting, working ...)",
        "fell behind with no failure seen",
    ];

    static readonly string[] CauseShort = ["blocked", "no path", "own walk", "wider than the leader", "slower than the leader", "busy", "fell behind"];

    static readonly string[] HotLabels = ["limit hits", "block limits", "give-ups", "no path", "orders held/dropped", "stuck", "separations"];

    /// <summary>
    /// The few lines a player reads first: separations per minute, their most common cause, the three worst hotspots, and the path and stuck
    /// totals.
    /// </summary>
    internal static List<string> Summary(Session s, double gameMinutes)
    {
        var lines = new List<string>();
        var c = s.Cohesion.Snapshot();
        if (!Telemetry.Cohesion && c.Total == 0) lines.Add("Squad cohesion is off (Mod Settings), so no separations were measured.");
        else
        {
            lines.Add($"Separations: {c.Total} ({Rate(c.Total, gameMinutes)} per game minute): {c.Player} in player squads ({Rate(c.Player, gameMinutes)}/min), "
                + $"{c.Npc} in NPC squads ({Rate(c.Npc, gameMinutes)}/min); {s.SeparatedNow} members away from their leader at the last look.");
            if (c.Total > 0)
            {
                var top = c.ByCause.Select((n, i) => (n, i)).Where(p => p.n > 0).OrderByDescending(p => p.n).ThenBy(p => p.i).Take(2).ToList();
                lines.Add("Most common cause: " + string.Join("; then ", top.Select(p => $"{CauseShort[p.i]} ({Pct(p.n, c.Total)})"))
                    + $". {Pct(c.Wider, c.Total)} involved a member wider than its leader.");
            }
        }

        var hot = s.Hotspots.Top(3);
        lines.Add(hot.Count == 0 ? "Hotspots: none (no events placed)." : "Worst hotspots: " + string.Join("; ", hot.Select(h =>
            $"{Where(h.Centre)} {h.Total} events, mostly {HotLabels[Array.IndexOf(h.Counts, h.Counts.Max())]}")) + ".");
        long dropped = s.StuckDrops.Sum();
        lines.Add($"Path requests: {s.Paths} ({Rate(s.Paths, gameMinutes)}/min), {s.LimitHitPaths} at the search limit; walks given up: "
            + $"{s.Count(MoveEvent.GaveUpNpc) + s.Count(MoveEvent.GaveUpPlayer)}; stuck walkers: {s.Count(MoveEvent.Stuck)} ({dropped} candidates left out by the rules).");
        return lines;
    }

    static string Pct(long part, long whole) => whole <= 0 ? "-" : F(100.0 * part / whole, "0") + " %";

    static void CohesionSection(StringBuilder b, Session s, double gameMinutes)
    {
        var c = s.Cohesion.Snapshot();
        b.AppendLine($"== Squad cohesion (a member farther than the distance from its moving leader for the whole time; cohesion "
            + $"{(Telemetry.Cohesion ? "on" : "off")})");
        b.AppendLine($"  separations: {c.Total} ({Rate(c.Total, gameMinutes)} per game minute); player squads {c.Player}, NPC squads {c.Npc}; "
            + $"away at the last look: {s.SeparatedNow}");
        b.AppendLine($"  ended: {c.Ended}; duration mean {F(c.MeanSeconds, "0.0")} s, max {F(c.MaxSeconds, "0")} s; farthest from the leader mean "
            + $"{F(c.MeanDistance, "0")}, max {F(c.MaxDistance, "0")} units");
        b.AppendLine($"  member wider than its leader: {Pct(c.Wider, c.Total)}; a block limit or give-up in the 30 s before: {Pct(c.RecentBlock, c.Total)}; "
            + $"no path found in the 30 s before (the nearest sign of a gap too narrow for it): {Pct(c.RecentNoPath, c.Total)}");
        b.AppendLine("  by cause:");
        for (int i = 0; i < CauseLabels.Length; i++)
            b.AppendLine(string.Create(Inv, $"    {CauseLabels[i],-64} {c.ByCause[i],6}  {Pct(c.ByCause[i], c.Total)}"));
        b.AppendLine("  by the member's path radius:");
        for (int i = 0; i < RadiusClass.Names.Length; i++)
            b.AppendLine(string.Create(Inv, $"    {RadiusClass.Names[i],-16} {c.ByRadius[i],6}  {Pct(c.ByRadius[i], c.Total)}"));
        b.AppendLine("  by the member's race (top 10):");
        foreach (var (race, n) in c.ByRace.Take(10)) b.AppendLine(string.Create(Inv, $"    {race,-24} {n,6}  {Pct(n, c.Total)}"));
        b.AppendLine();

        var lines = s.SeparationLines.Snapshot();
        b.AppendLine($"== Separation lines (the first {lines.Count} of {s.SeparationLines.Offered})");
        foreach (var r in lines) b.AppendLine("  " + SeparationLine(r, s.TickSeconds));
        b.AppendLine();
    }

    static void HotspotSection(StringBuilder b, Session s)
    {
        var top = s.Hotspots.Top(30);
        b.AppendLine($"== Hotspots: the 30 cells ({HotspotMap.CellSize:0} units) with the most events ({s.Hotspots.Total} events in "
            + $"{s.Hotspots.CellCount} cells{(s.Hotspots.Overflow > 0 ? $", {s.Hotspots.Overflow} in cells past the cap" : "")}; hotspots "
            + $"{(Telemetry.Hotspots ? "on" : "off")})");
        b.AppendLine("  where                                   events  minutes      chars  squads  " + string.Join("  ", HotLabels));
        foreach (var h in top) b.AppendLine("  " + HotspotLine(h));
        b.AppendLine();

        b.AppendLine($"== Who is in the hotspots (one line per character per cell, up to {HotspotMap.NamedCap} per cell, the 30 cells above; path "
            + "requests name the character the path service asked for)");
        foreach (var h in top)
        {
            if (h.Named.Count == 0) continue;
            b.AppendLine($"  {Where(h.Centre)}:");
            foreach (var n in h.Named)
                b.AppendLine(string.Create(Inv, $"    {(n.Player ? "player " : "")}{n.Name} ({n.Race}, squad {n.Squad}) {n.Total} events, minutes {n.FirstMinute}-{n.LastMinute}: ")
                    + string.Join(", ", n.Counts.Select((k, i) => (k, i)).Where(x => x.k > 0).Select(x => $"{HotLabels[x.i]} {x.k}")));
            if (h.Characters > h.Named.Count) b.AppendLine($"    and {h.Characters - h.Named.Count}{(h.CharactersCapped ? "+" : "")} more");
        }
        b.AppendLine();

        b.AppendLine("== Busiest cell of each game minute");
        foreach (var m in s.Hotspots.ByMinute())
            b.AppendLine(string.Create(Inv, $"  minute {m.Minute,4}  {Where(m.Centre),-38} {m.Count,4} of {m.Events} events that minute"));
        b.AppendLine();
    }

    static void RepeatSection(StringBuilder b, Session s)
    {
        var top = s.Repeats.Top(30);
        b.AppendLine($"== Repeating requests: the same start and goal (rounded to {RepeatTable.Round:0} units) and radius asked again, among "
            + $"requests at the search limit or with no path ({s.Repeats.Total} such requests, {s.Repeats.Count} distinct pairs"
            + $"{(s.Repeats.Overflow > 0 ? $", {s.Repeats.Overflow} past the {RepeatTable.MaxPairs}-pair cap" : "")}; the 30 most repeated)");
        b.AppendLine("  count  limit  no-path  minutes   spacing s (median/min/mean)  ms each  polygons each  results; from -> to, radius; who; goal");
        double allMs = s.ByReach.Sum(h => h.MeanMs * h.Count);
        foreach (var e in top)
        {
            var (median, min, mean) = e.Spacing();
            double ms = LatencyHistogram.ToMs(e.Ticks);
            string results = string.Join(" ", Enum.GetValues<Outcome>().Where(o => e.Outcomes[(int)o] > 0).Select(o => $"{o} {e.Outcomes[(int)o]}"));
            string who = e.Names.Count == 0 ? "" : string.Join("; ", e.Names.Select(n => $"{n.Who.Describe()} x{n.Count}"))
                + (e.OtherNames > 0 ? $"; {e.OtherNames} asks by others" : "");
            if (e.Direct > 0) who += (who.Length > 0 ? "; " : "") + $"{e.Direct} not through the path service (no character known)";
            b.AppendLine(string.Create(Inv, $"  {e.Count,5}  {e.LimitHits,5}  {e.NoPath,7}  {e.FirstMinute,3}-{e.LastMinute,-4}  "
                + $"{F(median, "0.0"),6}/{F(min, "0.0"),5}/{F(mean, "0.0"),-6}               {ms / e.Count,7:0.0}  {e.Polygons / e.Count,13}  {results}"
                + $"{(e.Remembered > 0 ? $" (memory {e.Remembered})" : "")}; {(ms / Math.Max(allMs, 1e-9) * 100):0.#} % of path time"));
            b.AppendLine($"         {Where(e.From)} -> {Where(e.To)}, radius {F(e.Radius, "0.#")}{(e.DoorsClosed ? ", doors-closed" : "")}");
            b.AppendLine($"         who: {(who.Length == 0 ? "-" : who)}");
            b.AppendLine($"         goal: {e.Pocket ?? (e.PocketAsked ? "not read" : "not worked out (the per-minute cap)")}");
        }
        var pk = s.Repeats.Pockets;
        b.AppendLine(string.Create(Inv, $"  goal hints worked out: {pk.Done} (on a pair's second ask, at most {RepeatTable.PocketsPerMinute} a game minute; "
            + $"{pk.Skipped} left out by that cap), {LatencyHistogram.ToMs(pk.Ticks):0.0} ms in all"));
        b.AppendLine("  (who: the character, race, squad, task and the AI's running task, target and site when SubmitPath submitted the request; not known for "
            + "requests made outside the path service. Why an AI asks again is not readable: the AI's decision is not kept anywhere the telemetry can read.)");
        b.AppendLine();
    }

    static Dictionary<long, int> PeaksByMinute(Session s)
    {
        var peaks = new Dictionary<long, int>();
        foreach (var q in s.Queue.SecondsKept()) peaks[q.Minute] = Math.Max(peaks.GetValueOrDefault(q.Minute), q.Peak);
        return peaks;
    }

    static void QueueSection(StringBuilder b, Session s)
    {
        var seconds = s.Queue.SecondsKept();
        var t = s.Queue.Totals;
        b.AppendLine($"== Path queue timeline (PathService.Pending after each SubmitPath and at the end of each tick, per game second; the last "
            + $"{QueueTimeline.Seconds} seconds)");
        int[] bounds = [0, 10, 25, 50, 100];
        var bands = new long[bounds.Length + 1];
        foreach (var q in seconds) bands[bounds.Count(x => q.Peak > x)]++;
        b.AppendLine($"  seconds by peak waiting: 0: {bands[0]}, 1-10: {bands[1]}, 11-25: {bands[2]}, 26-50: {bands[3]}, 51-100: {bands[4]}, over 100: {bands[5]}; "
            + $"highest {t.MaxPeak}");
        b.AppendLine($"  submits: {t.Submits}, after a repath command {t.FromRepath} ({Pct(t.FromRepath, t.Submits)}); in the seconds above {QueueTimeline.BurstAt} "
            + $"waiting: {seconds.Where(q => q.Peak > QueueTimeline.BurstAt).Sum(q => (long)q.Submits)} submits, "
            + $"{seconds.Where(q => q.Peak > QueueTimeline.BurstAt).Sum(q => (long)q.FromRepath)} after a repath");
        var bursts = s.Queue.Bursts.Snapshot();
        b.AppendLine($"  seconds above {QueueTimeline.BurstAt} waiting ({bursts.Count} listed of {s.Queue.Bursts.Offered}): game second, minute, peak, submits (after a "
            + "repath), repath commands, top zones and tasks of the submits");
        foreach (var q in bursts)
            b.AppendLine(string.Create(Inv, $"  second {q.Second,6}  minute {q.Minute,4}  peak {q.Peak,4}  submits {q.Submits,4} ({q.FromRepath} after a repath)  "
                + $"repaths {q.RepathCommands}  zones {q.Zones}  tasks {q.Tasks}"));
        var repaths = s.Queue.Repaths();
        b.AppendLine($"  repath commands (MovementSystem.Repath; the client's NavStreamer.SendRepath sends one when zones finish building, at most about one "
            + $"a second): {repaths.Count + t.RepathsDropped}; walkers marked {repaths.Sum(r => (long)r.Marked)}, asked again {repaths.Sum(r => (long)r.Resubmitted)}; "
            + "the 20 that marked the most:");
        foreach (var r in repaths.OrderByDescending(r => r.Marked).Take(20))
            b.AppendLine(string.Create(Inv, $"    tick {r.Tick,8}  minute {r.Minute,4}  zones {(r.Zones == 0 ? "all" : r.Zones.ToString(Inv)),4}  marked {r.Marked,4}  "
                + $"asked again {r.Resubmitted,4}  waiting before {r.PendingBefore}"));
        b.AppendLine();
    }

    static void BlockSection(StringBuilder b, Session s)
    {
        var lines = s.BlockDetails.Snapshot();
        b.AppendLine($"== Block details at block limits and given-up walks ({lines.Count} listed of {s.BlockDetails.Offered}; at most one per character per "
            + $"game minute and {Session.BlockDetailsPerMinute} a minute, {s.BlockDetailsCapped} left out by those caps; worked out at the end of the tick)");
        foreach (var d in lines)
        {
            var c = d.Capture;
            b.AppendLine(string.Create(Inv, $"  {c.Kind,-16} {(c.Player ? "player " : "")}{c.Name} ({c.Race}, squad {c.Squad}, radius {c.Radius:0.#}) at {Where(c.At)} goal "
                + $"{Where(c.Goal)} count {c.Count}  tick {c.Tick} (game minute {c.Minute})"));
            b.AppendLine("      " + d.Detail);
            if (d.Skipped.Length > 0) b.AppendLine("      skipped: " + d.Skipped);
        }
        b.AppendLine();
    }

    static string HotspotLine(HotspotView h) => string.Create(Inv,
        $"{Where(h.Centre),-38} {h.Total,7}  {h.FirstMinute,4}-{h.LastMinute,-6} {h.Characters + (h.CharactersCapped ? "+" : ""),6}  {h.Squads + (h.SquadsCapped ? "+" : ""),6}  ")
        + string.Join("  ", h.Counts.Select((n, i) => n.ToString(Inv).PadLeft(HotLabels[i].Length)));

    static string SeparationLine(SeparationRecord r, float tickSeconds) => string.Create(Inv,
        $"{(r.PlayerSquad ? "player " : "")}squad {r.Squad}: {r.Member} ({r.MemberRace}, radius {r.MemberRadius:0.#} {RadiusClass.Name(r.MemberRadius)}, "
        + $"{r.MemberTask}, path {r.PathState}, blocked {r.Blocked}) {r.Distance:0} units from {r.Leader} ({r.LeaderRace}, radius {r.LeaderRadius:0.#}); "
        + $"member at {Where(r.MemberAt)}, leader at {Where(r.LeaderAt)}; cause: {CauseShort[(int)r.Cause]}"
        + $"{(r.Wider ? ", wider" : "")}{(r.Slower ? ", slower" : "")}{(r.RecentBlock ? ", blocked before" : "")}{(r.RecentNoPath ? ", no path before" : "")}"
        + $"  tick {r.Tick} (game minute {r.Minute})");

    static string SampleText(SampleLine l, float tickSeconds) =>
        l.Path is { } p ? $"minute {l.Minute,4}  LimitHit         " + PathLine(p)
        : l.Move is { } m ? $"minute {l.Minute,4}  " + MoveLine(m, tickSeconds)
        : l.Separation is { } r ? $"minute {l.Minute,4}  Separation       " + SeparationLine(r, tickSeconds)
        : "";

    static readonly (MoveEvent Kind, string Label)[] MoveLabels =
    [
        (MoveEvent.BlockedRepath, "blocked walker asked again (each time)"),
        (MoveEvent.BlockedLimit, "navmesh-part block limit passed (BlockedRepathLimit)"),
        (MoveEvent.ProvisionalLimit, "provisional-part block limit passed (ProvisionalBlockedLimit)"),
        (MoveEvent.GaveUpNpc, "blocked walk given up, NPC"),
        (MoveEvent.GaveUpPlayer, "blocked walk given up, player character"),
        (MoveEvent.OrderHeld, "player move order held, retried every 5 s"),
        (MoveEvent.OrderDropped, "player move order dropped"),
        (MoveEvent.NoPathNpc, "no path found, NPC walk"),
        (MoveEvent.NoPathPlayer, "no path found, player character walk"),
        (MoveEvent.UnderEnd, "walker under its path's end asked again (LeftUnderEnd)"),
        (MoveEvent.Stuck, "no progress (sampler)"),
    ];

    static string PathLine(PathRecord p) => string.Create(Inv,
        $"{HistMs(p.Ticks),9:0.000} ms  {p.Outcome,-11} {Vector2.Distance(new(p.From.X, p.From.Z), new(p.To.X, p.To.Z)),6:0} units  "
        + $"polygons {p.Polygons,-6} {(p.LimitHit ? "LIMIT " : "")}{(p.Remembered ? "memory " : "")}radius {p.Radius:0.#}"
        + $"{(p.DoorsClosed ? " doors-closed" : "")}  from {Where(p.From)} to {Where(p.To)}  at {p.SessionSeconds / 60:0.0} min"
        + $"  by {(p.Who is { } w ? w.Describe() : "-")}");

    static double HistMs(long ticks) => LatencyHistogram.ToMs(ticks);

    static string MoveLine(MoveRecord m, float tickSeconds) => string.Create(Inv,
        $"{m.Kind,-16} {(m.Player ? "player " : "")}{m.Name} ({m.Race}, squad {m.Squad}) at {Where(m.At)} goal {Where(m.Goal)}"
        + $"{(m.Count > 0 ? $" count {m.Count}" : "")}{(m.Seconds > 0 ? $" for {m.Seconds:0} s" : "")}{(m.Why is null ? "" : $" ({m.Why})")}"
        + $"  tick {m.Tick} (game minute {m.Tick * tickSeconds / 60:0.0})");

    static (long Searches, long Expanded, long Exhausted) Delta(Session s, Context c) =>
        (c.EngineNow.Searches - s.EngineAtStart.Searches, c.EngineNow.Expanded - s.EngineAtStart.Expanded,
            c.EngineNow.Exhausted - s.EngineAtStart.Exhausted);

    /// <summary>
    /// The JSON report: the same content, machine-readable.
    /// </summary>
    public static string Json(Session s, Context c)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("mod", Telemetry.ModName);
            w.WriteString("modVersion", c.ModVersion);
            w.WriteString("gameVersion", c.GameVersion);
            w.WriteString("origin", c.Origin);
            w.WriteNumber("reportFormat", Format);
            if (ProbeSet.RequestsNotMeasured is { } notMeasured) w.WriteString("requestsNotMeasured", notMeasured);
            else w.WriteNull("requestsNotMeasured");
            w.WriteString("started", s.StartedAt.ToString("o", Inv));
            w.WriteNumber("realSeconds", Math.Round(s.Seconds, 1));
            w.WriteNumber("gameTicks", s.GameTicks);
            w.WriteNumber("gameMinutes", Math.Round(s.GameTicks * s.TickSeconds / 60, 2));
            w.WriteNumber("worlds", s.Worlds);
            w.WriteBoolean("collecting", Telemetry.On);
            w.WriteBoolean("eventLines", Telemetry.Lines);
            w.WriteBoolean("cohesion", Telemetry.Cohesion);
            w.WriteBoolean("hotspots", Telemetry.Hotspots);
            w.WriteStartArray("summary");
            foreach (string line in Summary(s, s.GameTicks * s.TickSeconds / 60)) w.WriteStringValue(line);
            w.WriteEndArray();

            w.WriteStartObject("paths");
            w.WriteNumber("total", s.Paths);
            for (int r = 0; r < 3; r++)
            {
                var h = s.ByReach[r];
                w.WriteStartObject(((Reach)r).ToString().ToLowerInvariant());
                w.WriteNumber("n", h.Count);
                w.WriteNumber("meanMs", Math.Round(h.MeanMs, 4));
                w.WriteNumber("p50Ms", Math.Round(h.PercentileMs(0.5), 4));
                w.WriteNumber("p99Ms", Math.Round(h.PercentileMs(0.99), 4));
                w.WriteNumber("maxMs", Math.Round(h.MaxMs, 4));
                foreach (var o in Enum.GetValues<Outcome>()) w.WriteNumber(Camel(o.ToString()), s.Outcomes[r, (int)o]);
                w.WriteEndObject();
            }
            w.WriteNumber("rememberedAnswers", s.Remembered);
            w.WriteNumber("polygons", s.Polygons);
            w.WriteNumber("limitHitRequests", s.LimitHitPaths);
            w.WriteNumber("nested", s.Nested);
            w.WriteEndObject();

            w.WriteStartObject("searches");
            w.WriteNumber("count", s.Searches);
            w.WriteNumber("expanded", s.SearchIterations);
            w.WriteNumber("limitHits", s.SearchLimitHits);
            var e = Delta(s, c);
            w.WriteNumber("engineSearches", e.Searches);
            w.WriteNumber("engineExpanded", e.Expanded);
            w.WriteNumber("engineExhausted", e.Exhausted);
            w.WriteNumber("engineBookedTwice", s.BookedTwice.Searches);
            w.WriteNumber("engineBookedTwiceExpanded", s.BookedTwice.Polygons);
            w.WriteEndObject();

            w.WriteStartObject("searchesByCaller");
            foreach (var caller in Enum.GetValues<Caller>())
            {
                var (n, polygons, limits) = s.ByCaller(caller);
                w.WriteStartObject(caller switch { Caller.Request => "pathRequests", Caller.GatePass => "gatePass", Caller.PathService => "pathService", _ => "other" });
                w.WriteNumber("searches", n);
                w.WriteNumber("polygons", polygons);
                w.WriteNumber("limitHits", limits);
                w.WriteNumber("share", s.SearchIterations == 0 ? 0 : Math.Round((double)polygons / s.SearchIterations, 4));
                w.WriteEndObject();
            }
            w.WriteNumber("requestMs", Math.Round(s.ByReach.Sum(h => h.MeanMs * h.Count), 1));
            w.WriteNumber("gateSearchMs", Math.Round(LatencyHistogram.ToMs(s.GateSearchTicks), 1));
            w.WriteNumber("gateTests", ProbeSet.GateSearch.Fired);
            w.WriteEndObject();

            w.WriteStartObject("gatePasses");
            w.WriteNumber("count", s.GatePassCount);
            w.WriteNumber("totalMs", Math.Round(LatencyHistogram.ToMs(s.GatePassTicks), 1));
            w.WriteNumber("meanMs", s.GatePassCount == 0 ? 0 : Math.Round(LatencyHistogram.ToMs(s.GatePassTicks) / s.GatePassCount, 2));
            w.WriteNumber("maxMs", Math.Round(LatencyHistogram.ToMs(s.GatePassMaxTicks), 2));
            w.WriteNumber("linesOffered", s.GatePasses.Offered);
            w.WriteStartArray("lines");
            foreach (var p in s.GatePasses.Snapshot())
            {
                w.WriteStartObject();
                w.WriteNumber("tick", p.Tick);
                w.WriteNumber("sessionSeconds", Math.Round(p.SessionSeconds, 1));
                w.WriteNumber("ms", Math.Round(LatencyHistogram.ToMs(p.Ticks), 2));
                w.WriteNumber("zones", p.Zones);
                w.WriteNumber("zonesAdded", p.Added);
                w.WriteNumber("zonesRemoved", p.Removed);
                w.WriteBoolean("firstPass", p.First);
                w.WriteNumber("gates", p.Gates);
                w.WriteNumber("testsAsked", p.Asked);
                w.WriteNumber("testsSearched", p.Searched);
                w.WriteNumber("searches", p.Searches);
                w.WriteNumber("polygons", p.Polygons);
                w.WriteNumber("limitHits", p.Limits);
                w.WriteNumber("thread", p.Thread);
                w.WriteString("threadKind", p.Main ? "main" : p.Pool ? "pool" : "other");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();

            SquadsJson(w, s);
            ModsJson(w);

            w.WriteStartObject("walkerFixes");
            WalkersJson(w, "now", c.Walkers);
            w.WriteNumber("readerFaults", WalkerFixesStatus.Faults);
            w.WriteStartArray("snapshots");
            foreach (var snapshot in s.WalkerSnapshots)
            {
                w.WriteStartObject();
                w.WriteNumber("gameMinute", snapshot.GameMinute);
                w.WriteString("status", snapshot.Kind);
                foreach (var (n, v) in snapshot.Values) w.WriteNumber(n, v);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartObject("pathService");
            w.WriteNumber("submitted", s.Submitted);
            w.WriteNumber("skipped", s.Skipped);
            w.WriteNumber("maxPending", s.MaxPending);
            w.WriteEndObject();

            QueueJson(w, s);
            var pockets = s.Repeats.Pockets;
            w.WriteStartObject("goalHints");
            w.WriteNumber("done", pockets.Done);
            w.WriteNumber("skippedByCap", pockets.Skipped);
            w.WriteNumber("ms", Math.Round(LatencyHistogram.ToMs(pockets.Ticks), 2));
            w.WriteEndObject();
            w.WriteStartArray("repeats");
            foreach (var pair in s.Repeats.Top(100)) RepeatJson(w, pair);
            w.WriteEndArray();
            w.WriteStartArray("blockDetails");
            foreach (var d in s.BlockDetails.Snapshot())
            {
                w.WriteStartObject();
                w.WriteString("kind", d.Capture.Kind.ToString());
                w.WriteString("name", d.Capture.Name);
                w.WriteString("race", d.Capture.Race);
                w.WriteNumber("squad", d.Capture.Squad);
                w.WriteBoolean("player", d.Capture.Player);
                w.WriteString("at", Where(d.Capture.At));
                w.WriteString("goal", Where(d.Capture.Goal));
                w.WriteNumber("radius", Math.Round(d.Capture.Radius, 2));
                w.WriteNumber("tick", d.Capture.Tick);
                w.WriteNumber("minute", d.Capture.Minute);
                w.WriteString("detail", d.Detail);
                w.WriteString("skipped", d.Skipped);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("blockDetailsCapped", s.BlockDetailsCapped);

            w.WriteStartArray("slowest");
            foreach (var (_, p) in s.Slowest.Snapshot()) PathJson(w, p);
            w.WriteEndArray();
            w.WriteStartArray("limitHits");
            foreach (var p in s.LimitLines.Snapshot()) PathJson(w, p);
            w.WriteEndArray();

            w.WriteStartObject("movement");
            foreach (var kind in Enum.GetValues<MoveEvent>()) w.WriteNumber(Camel(kind.ToString()), s.Count(kind));
            w.WriteNumber("stuckNow", s.StuckNow);
            w.WriteNumber("longestStuckSeconds", Math.Round(s.LongestStuckSeconds, 1));
            w.WriteNumber("linesOffered", s.MoveLines.Offered);
            w.WriteStartObject("stuckLeftOut");
            foreach (var rule in Enum.GetValues<StuckDrop>()) w.WriteNumber(Camel(rule.ToString()), s.StuckDrops[(int)rule]);
            w.WriteEndObject();
            w.WriteEndObject();

            var co = s.Cohesion.Snapshot();
            w.WriteStartObject("cohesion");
            w.WriteNumber("separations", co.Total);
            w.WriteNumber("playerSquads", co.Player);
            w.WriteNumber("npcSquads", co.Npc);
            w.WriteNumber("separatedNow", s.SeparatedNow);
            w.WriteNumber("ended", co.Ended);
            w.WriteNumber("meanSeconds", Math.Round(co.MeanSeconds, 1));
            w.WriteNumber("maxSeconds", Math.Round(co.MaxSeconds, 1));
            w.WriteNumber("meanDistance", Math.Round(co.MeanDistance));
            w.WriteNumber("maxDistance", Math.Round(co.MaxDistance));
            w.WriteNumber("wider", co.Wider);
            w.WriteNumber("recentBlock", co.RecentBlock);
            w.WriteNumber("recentNoPath", co.RecentNoPath);
            w.WriteStartObject("byCause");
            foreach (var cause in Enum.GetValues<SeparationCause>()) w.WriteNumber(Camel(cause.ToString()), co.ByCause[(int)cause]);
            w.WriteEndObject();
            w.WriteStartObject("byRadius");
            for (int i = 0; i < RadiusClass.Names.Length; i++) w.WriteNumber(RadiusClass.Names[i], co.ByRadius[i]);
            w.WriteEndObject();
            w.WriteStartObject("byRace");
            foreach (var (race, n) in co.ByRace) w.WriteNumber(race, n);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartArray("separationLines");
            foreach (var r in s.SeparationLines.Snapshot()) SeparationJson(w, r);
            w.WriteEndArray();

            w.WriteStartObject("hotspots");
            w.WriteNumber("cellSize", HotspotMap.CellSize);
            w.WriteNumber("events", s.Hotspots.Total);
            w.WriteNumber("cells", s.Hotspots.CellCount);
            w.WriteNumber("overflow", s.Hotspots.Overflow);
            w.WriteStartArray("top");
            foreach (var h in s.Hotspots.Top(30))
            {
                w.WriteStartObject();
                w.WriteString("where", Where(h.Centre));
                w.WriteNumber("events", h.Total);
                foreach (var kind in Enum.GetValues<HotKind>()) w.WriteNumber(Camel(kind.ToString()), h.Counts[(int)kind]);
                w.WriteNumber("firstMinute", h.FirstMinute);
                w.WriteNumber("lastMinute", h.LastMinute);
                w.WriteNumber("characters", h.Characters);
                w.WriteBoolean("charactersCapped", h.CharactersCapped);
                w.WriteNumber("squads", h.Squads);
                w.WriteBoolean("squadsCapped", h.SquadsCapped);
                w.WriteStartArray("named");
                foreach (var n in h.Named)
                {
                    w.WriteStartObject();
                    w.WriteString("name", n.Name);
                    w.WriteString("race", n.Race);
                    w.WriteNumber("squad", n.Squad);
                    w.WriteBoolean("player", n.Player);
                    w.WriteNumber("events", n.Total);
                    foreach (var kind in Enum.GetValues<HotKind>()) w.WriteNumber(Camel(kind.ToString()), n.Counts[(int)kind]);
                    w.WriteNumber("firstMinute", n.FirstMinute);
                    w.WriteNumber("lastMinute", n.LastMinute);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("byMinute");
            foreach (var m in s.Hotspots.ByMinute())
            {
                w.WriteStartObject();
                w.WriteNumber("minute", m.Minute);
                w.WriteString("where", Where(m.Centre));
                w.WriteNumber("count", m.Count);
                w.WriteNumber("events", m.Events);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartArray("sample");
            foreach (var l in s.Sample.Snapshot().OrderBy(l => l.Minute))
            {
                if (l.Path is { } sp)
                {
                    w.WriteStartObject();
                    w.WriteNumber("minute", l.Minute);
                    w.WritePropertyName("limitHit");
                    PathJson(w, sp);
                    w.WriteEndObject();
                }
                else if (l.Move is { } sm)
                {
                    w.WriteStartObject();
                    w.WriteNumber("minute", l.Minute);
                    w.WritePropertyName("movement");
                    MoveJson(w, sm);
                    w.WriteEndObject();
                }
                else if (l.Separation is { } sr)
                {
                    w.WriteStartObject();
                    w.WriteNumber("minute", l.Minute);
                    w.WritePropertyName("separation");
                    SeparationJson(w, sr);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WriteStartArray("movementLines");
            foreach (var m in s.MoveLines.Snapshot()) MoveJson(w, m);
            w.WriteEndArray();

            w.WriteStartArray("minutes");
            foreach (var m in s.Minutes.Snapshot())
            {
                w.WriteStartObject();
                w.WriteNumber("minute", m.Minute);
                w.WriteNumber("requests", m.Paths);
                w.WriteNumber("limitHits", m.LimitHits);
                w.WriteNumber("blocked", m.Blocked);
                w.WriteNumber("stuck", m.Stuck);
                w.WriteNumber("noPath", m.NoPath);
                w.WriteNumber("separations", m.Separations);
                w.WriteNumber("pathMs", Math.Round(m.PathMs, 3));
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("probes");
            foreach (var p in ProbeSet.All)
            {
                w.WriteStartObject();
                w.WriteString("name", p.Name);
                w.WriteString("target", p.Target);
                w.WriteString("state", p.State.ToString());
                w.WriteString("detail", p.Detail);
                w.WriteNumber("il", p.Il);
                w.WriteString("versions", p.UsedVersions);
                w.WriteStartArray("notTaken");
                foreach (string tried in p.Tried) w.WriteStringValue(tried);
                w.WriteEndArray();
                w.WriteNumber("fired", p.Fired);
                w.WriteNumber("faults", p.Faults);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// The walker fixes' section: at the session's start and now, the system and each fix with every counter MeitouPathfinding gives, then what
    /// each fix added in each 5 game minutes.
    /// </summary>
    static void WalkerSection(StringBuilder b, Session s, Context c)
    {
        var now = c.Walkers ?? WalkerFixesStatus.NotRead;
        var snapshots = s.WalkerSnapshots;
        b.AppendLine("== Walker fixes (MeitouPathfinding, read by reflection; counters since the game started)");
        b.AppendLine("  at session start: " + WalkerFixesStatus.Line(snapshots.Count > 0 ? snapshots[0] : WalkerFixesStatus.NotRead));
        b.AppendLine("  now: " + WalkerFixesStatus.Line(now));
        foreach (string line in WalkerFixesStatus.FixLines(now)) b.AppendLine("    " + line);
        var tables = WalkerFixesStatus.Tables(snapshots, now);
        if (tables.Count > 0)
        {
            b.AppendLine($"  per {SlicedLog<PathRecord>.SliceMinutes} game minutes (snapshots at the session's start, every 5 game minutes and at this report"
                + (snapshots.Count >= Session.MaxWalkerSnapshots ? $"; only the first {Session.MaxWalkerSnapshots} kept" : "") + "):");
            foreach (string line in tables) b.AppendLine("    " + line);
        }
        b.AppendLine($"  reader faults (this mod's reads that failed): {WalkerFixesStatus.Faults}");
        b.AppendLine("  (a fix's state is what the world uses; an \"off\" may be this player's switch or a host's, which the counters cannot tell apart)");
        b.AppendLine();
    }

    static void WalkersJson(Utf8JsonWriter w, string name, WalkerFixesStatus.Snapshot? g)
    {
        w.WriteStartObject(name);
        w.WriteString("status", g?.Kind ?? "not read");
        w.WriteString("line", WalkerFixesStatus.Line(g ?? WalkerFixesStatus.NotRead));
        if (g is not null)
        {
            w.WriteNumber("gameMinute", g.GameMinute);
            if (g.Why is not null) w.WriteString("why", g.Why);
            w.WriteStartObject("values");
            foreach (var (n, v) in g.Values) w.WriteNumber(n, v);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    static readonly string[] RouteNames = ["alone (no squad route)", "shared path (an order to a group)", "plan, leader", "plan, follower", "another plan (a shortcut)"];

    /// <summary>The summary's line on squad routes.</summary>
    internal static string SquadLine(Session s)
    {
        if (ProbeSet.PathAnswer.State != ProbeState.Active) return $"Squad routes: not measured ({ProbeSet.PathAnswer.Detail}).";
        if (SquadReader.Why is { } why) return $"Squad routes: not read ({why}).";
        long all = s.Squads.Requests;
        var (shared, lead, follow) = (s.Squads.Of(RouteKind.Shared), s.Squads.Of(RouteKind.Leader), s.Squads.Of(RouteKind.Follower));
        long other = s.Squads.Of(RouteKind.Other).Requests, squad = shared.Requests + lead.Requests + follow.Requests + other;
        return $"Squad routes: {squad} of {all} answered requests ({Pct(squad, all)}) used one: {lead.Requests} as leader, {follow.Requests} as follower "
            + $"({follow.OwnWay} went their own way), {shared.Requests} on a path shared by an order, {other} on another plan.";
    }

    static void SquadSection(StringBuilder b, Session s)
    {
        b.AppendLine("== Squad routes (the requests the path service answered, by whether a group shared one plan; one request may run several path calls)");
        if (ProbeSet.PathAnswer.State != ProbeState.Active || SquadReader.Why is not null) b.AppendLine("  " + SquadLine(s));
        b.AppendLine("  route                               requests   share  searches    polygons  polygons/request  mean ms  own way  no path");
        long all = s.Squads.Requests;
        foreach (var kind in Enum.GetValues<RouteKind>())
        {
            var c = s.Squads.Of(kind);
            if (kind == RouteKind.Other && c.Requests == 0) continue;
            b.AppendLine(string.Create(Inv, $"  {RouteNames[(int)kind],-34} {c.Requests,9}  {Pct(c.Requests, all),6}  {c.Searches,8}  {c.Polygons,10}  "
                + $"{(c.Requests == 0 ? "-" : F((double)c.Polygons / c.Requests, "0")),16}  {(c.Requests == 0 ? "-" : F(LatencyHistogram.ToMs(c.Ticks) / c.Requests)),7}  "
                + $"{(kind is RouteKind.Leader or RouteKind.Follower ? c.OwnWay.ToString(Inv) : "-"),7}  {c.NoPath,7}"));
        }
        b.AppendLine("  (own way: the plan let the walker search for itself after all)");
        b.AppendLine();
    }

    /// <summary>The summary's line on other mods' patches.</summary>
    internal static string ModsLine(IReadOnlyList<OtherMods.Patched>? mods, string? why) =>
        mods is null ? $"Other mods' patches on pathfinding: not read ({why})."
        : mods.Count == 0 ? "Other mods' patches on pathfinding: none (by Harmony, which is how code mods usually change the game)."
        : "Other mods patch the game's pathfinding: " + string.Join(", ", mods.GroupBy(p => p.Owner).Select(g => $"{g.Key} ({g.Count()} methods)"))
            + ". What is measured here may be theirs, not the game's.";

    static void ModsSection(StringBuilder b, IReadOnlyList<OtherMods.Patched>? mods, string? why)
    {
        b.AppendLine("== Other mods' patches on the game's navigation and movement code (Harmony, read at this report; this mod's own are left out)");
        if (mods is null || mods.Count == 0) b.AppendLine("  " + ModsLine(mods, why));
        else foreach (var g in mods.GroupBy(p => p.Owner))
            {
                b.AppendLine($"  {g.Key}:");
                foreach (var p in g) b.AppendLine($"    {p.Method}  {p.Kinds}");
            }
        b.AppendLine();
    }

    static void SquadsJson(Utf8JsonWriter w, Session s)
    {
        w.WriteStartObject("squadRoutes");
        if (SquadReader.Why is { } why) w.WriteString("notRead", why);
        foreach (var kind in Enum.GetValues<RouteKind>())
        {
            var c = s.Squads.Of(kind);
            w.WriteStartObject(Camel(kind.ToString()));
            w.WriteNumber("requests", c.Requests);
            w.WriteNumber("searches", c.Searches);
            w.WriteNumber("polygons", c.Polygons);
            w.WriteNumber("ms", Math.Round(LatencyHistogram.ToMs(c.Ticks), 1));
            w.WriteNumber("ownWay", c.OwnWay);
            w.WriteNumber("noPath", c.NoPath);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    static void ModsJson(Utf8JsonWriter w)
    {
        var mods = OtherMods.Read(out string? why);
        if (mods is null) w.WriteString("otherModsPatchesNotRead", why);
        w.WriteStartArray("otherModsPatches");
        foreach (var p in mods ?? [])
        {
            w.WriteStartObject();
            w.WriteString("owner", p.Owner);
            w.WriteString("method", p.Method);
            w.WriteString("kinds", p.Kinds);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    static void PathJson(Utf8JsonWriter w, PathRecord p)
    {
        w.WriteStartObject();
        w.WriteNumber("ms", Math.Round(LatencyHistogram.ToMs(p.Ticks), 4));
        w.WriteString("outcome", p.Outcome.ToString());
        w.WriteNumber("distance", Math.Round(Vector2.Distance(new(p.From.X, p.From.Z), new(p.To.X, p.To.Z))));
        w.WriteNumber("polygons", p.Polygons);
        w.WriteBoolean("limitHit", p.LimitHit);
        w.WriteBoolean("remembered", p.Remembered);
        w.WriteNumber("radius", p.Radius);
        w.WriteBoolean("doorsClosed", p.DoorsClosed);
        w.WriteString("from", Where(p.From));
        w.WriteString("to", Where(p.To));
        w.WriteNumber("sessionSeconds", Math.Round(p.SessionSeconds, 1));
        if (p.Who is { } who) WhoJson(w, "who", who);
        w.WriteEndObject();
    }

    static void WhoJson(Utf8JsonWriter w, string name, WhoInfo who)
    {
        w.WriteStartObject(name);
        w.WriteString("name", who.Name);
        w.WriteString("race", who.Race);
        w.WriteNumber("squad", who.Squad);
        w.WriteBoolean("player", who.Player);
        w.WriteString("task", who.Task);
        if (who.Row is not null) w.WriteString("aiTask", who.Row);
        if (who.Target is not null) w.WriteString("target", who.Target);
        if (who.Site is not null) w.WriteString("site", who.Site);
        w.WriteEndObject();
    }

    static void RepeatJson(Utf8JsonWriter w, RepeatEntry e)
    {
        var (median, min, mean) = e.Spacing();
        w.WriteStartObject();
        w.WriteString("from", Where(e.From));
        w.WriteString("to", Where(e.To));
        w.WriteNumber("radius", e.Radius);
        w.WriteBoolean("doorsClosed", e.DoorsClosed);
        w.WriteNumber("count", e.Count);
        w.WriteNumber("limitHits", e.LimitHits);
        w.WriteNumber("noPath", e.NoPath);
        w.WriteNumber("firstMinute", e.FirstMinute);
        w.WriteNumber("lastMinute", e.LastMinute);
        if (!double.IsNaN(median))
        {
            w.WriteNumber("spacingMedianSeconds", Math.Round(median, 1));
            w.WriteNumber("spacingMinSeconds", Math.Round(min, 1));
            w.WriteNumber("spacingMeanSeconds", Math.Round(mean, 1));
        }
        w.WriteStartObject("results");
        foreach (var o in Enum.GetValues<Outcome>()) w.WriteNumber(Camel(o.ToString()), e.Outcomes[(int)o]);
        w.WriteEndObject();
        w.WriteNumber("polygons", e.Polygons);
        w.WriteNumber("ms", Math.Round(LatencyHistogram.ToMs(e.Ticks), 2));
        w.WriteNumber("remembered", e.Remembered);
        w.WriteNumber("notThroughPathService", e.Direct);
        w.WriteNumber("asksByOthers", e.OtherNames);
        w.WriteStartArray("who");
        foreach (var (who, n) in e.Names)
        {
            w.WriteStartObject();
            WhoJson(w, "character", who);
            w.WriteNumber("count", n);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (e.Pocket is not null) w.WriteString("goal", e.Pocket);
        w.WriteEndObject();
    }

    static void QueueJson(Utf8JsonWriter w, Session s)
    {
        var t = s.Queue.Totals;
        w.WriteStartObject("queue");
        w.WriteNumber("submits", t.Submits);
        w.WriteNumber("fromRepath", t.FromRepath);
        w.WriteNumber("maxPeak", t.MaxPeak);
        w.WriteNumber("burstAt", QueueTimeline.BurstAt);
        w.WriteStartArray("peakPerSecond");
        foreach (var q in s.Queue.SecondsKept())
        {
            w.WriteStartArray();
            w.WriteNumberValue(q.Second);
            w.WriteNumberValue(q.Peak);
            w.WriteNumberValue(q.Submits);
            w.WriteNumberValue(q.FromRepath);
            w.WriteEndArray();
        }
        w.WriteEndArray();
        w.WriteStartArray("bursts");
        foreach (var q in s.Queue.Bursts.Snapshot())
        {
            w.WriteStartObject();
            w.WriteNumber("second", q.Second);
            w.WriteNumber("minute", q.Minute);
            w.WriteNumber("peak", q.Peak);
            w.WriteNumber("submits", q.Submits);
            w.WriteNumber("fromRepath", q.FromRepath);
            w.WriteNumber("repathCommands", q.RepathCommands);
            w.WriteString("zones", q.Zones);
            w.WriteString("tasks", q.Tasks);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("repaths");
        foreach (var r in s.Queue.Repaths())
        {
            w.WriteStartObject();
            w.WriteNumber("tick", r.Tick);
            w.WriteNumber("minute", r.Minute);
            w.WriteNumber("zones", r.Zones);
            w.WriteNumber("marked", r.Marked);
            w.WriteNumber("resubmitted", r.Resubmitted);
            w.WriteNumber("pendingBefore", r.PendingBefore);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteNumber("repathsDropped", t.RepathsDropped);
        w.WriteEndObject();
    }

    static void SeparationJson(Utf8JsonWriter w, SeparationRecord r)
    {
        w.WriteStartObject();
        w.WriteNumber("squad", r.Squad);
        w.WriteBoolean("playerSquad", r.PlayerSquad);
        w.WriteString("leader", r.Leader);
        w.WriteString("leaderRace", r.LeaderRace);
        w.WriteNumber("leaderRadius", Math.Round(r.LeaderRadius, 2));
        w.WriteString("member", r.Member);
        w.WriteString("memberRace", r.MemberRace);
        w.WriteNumber("memberRadius", Math.Round(r.MemberRadius, 2));
        w.WriteString("memberRadiusClass", RadiusClass.Name(r.MemberRadius));
        w.WriteString("memberTask", r.MemberTask);
        w.WriteNumber("distance", Math.Round(r.Distance));
        w.WriteString("memberAt", Where(r.MemberAt));
        w.WriteString("leaderAt", Where(r.LeaderAt));
        w.WriteString("path", r.PathState);
        w.WriteNumber("blocked", r.Blocked);
        w.WriteBoolean("recentBlock", r.RecentBlock);
        w.WriteBoolean("recentNoPath", r.RecentNoPath);
        w.WriteBoolean("wider", r.Wider);
        w.WriteBoolean("slower", r.Slower);
        w.WriteString("cause", Camel(r.Cause.ToString()));
        w.WriteNumber("tick", r.Tick);
        w.WriteNumber("minute", r.Minute);
        w.WriteEndObject();
    }

    static void MoveJson(Utf8JsonWriter w, MoveRecord m)
    {
        w.WriteStartObject();
        w.WriteString("kind", m.Kind.ToString());
        w.WriteString("name", m.Name);
        w.WriteString("race", m.Race);
        w.WriteNumber("squad", m.Squad);
        w.WriteBoolean("player", m.Player);
        w.WriteString("at", Where(m.At));
        w.WriteString("goal", Where(m.Goal));
        w.WriteNumber("count", m.Count);
        w.WriteNumber("seconds", Math.Round(m.Seconds, 1));
        if (m.Why is not null) w.WriteString("why", m.Why);
        w.WriteNumber("tick", m.Tick);
        w.WriteEndObject();
    }

    /// <summary>
    /// Writes both files into <paramref name="folder"/> (created if needed) and returns the text file's path. Also keeps a copy named by the
    /// session's start, so earlier sessions stay (the newest 20).
    /// </summary>
    public static string Write(string folder, Session s, Context c)
    {
        Directory.CreateDirectory(folder);
        string text = Text(s, c), json = Json(s, c);
        string textPath = Path.Combine(folder, TextFile);
        File.WriteAllText(textPath, text);
        File.WriteAllText(Path.Combine(folder, JsonFile), json);

        string stamp = s.StartedAt.ToString("yyyyMMdd-HHmmss", Inv);
        string sessions = Path.Combine(folder, "sessions");
        Directory.CreateDirectory(sessions);
        File.WriteAllText(Path.Combine(sessions, $"path-telemetry-{stamp}.txt"), text);
        File.WriteAllText(Path.Combine(sessions, $"path-telemetry-{stamp}.json"), json);
        foreach (var old in Directory.GetFiles(sessions, "path-telemetry-*.txt").OrderByDescending(f => f, StringComparer.Ordinal).Skip(20))
        {
            File.Delete(old);
            File.Delete(Path.ChangeExtension(old, ".json"));
        }

        return textPath;
    }
}
