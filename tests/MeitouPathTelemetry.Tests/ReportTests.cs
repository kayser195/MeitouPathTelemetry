using System.Numerics;
using System.Text.Json;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Tests;

/// <summary>
/// The report: its sections, positions, caps and JSON shape, and the files it writes.
/// </summary>
static class ReportTests
{
    static Session Filled()
    {
        var s = new Session();
        s.LimitLines.Limit = 2;
        for (int i = 0; i < 5; i++)
            s.RecordPath(new PathRecord(new Vector3(-51400, 1610, 3674), new Vector3(-62461, 329, 16347), 4, false, LatencyHistogram.FromMs(1 + i), 100001,
                Outcome.Unreachable, true, false, 60), true);
        s.RecordPath(new PathRecord(Vector3.Zero, new Vector3(10, 0, 0), 4, true, LatencyHistogram.FromMs(0.05), 3, Outcome.Exact, false, true, 1), true);
        s.RecordMove(new MoveRecord(MoveEvent.OrderHeld, "kayser", "Greenlander", 0, true, new Vector3(-61475, 376, 16143), new Vector2(-61738, 16238),
            4, 900, 0, "navmesh part"), true);
        s.RecordMove(new MoveRecord(MoveEvent.Stuck, "Bar Guard", "Shek", 3, false, new Vector3(1, 2, 3), new Vector2(4, 5), 0, 600, 12, "GoTo"), true);
        s.GameTicks = 1800 * 2;
        s.Minutes.Add(new MinuteCounts(1, 6, 5, 0, 1, 0, 15, 2));
        s.RecordSeparation(new SeparationRecord(0, true, "kayser", "Greenlander", 4, "Swamp Turtle", "Swamp Turtle", 37.5f, "Follow", 454,
            new Vector3(-61457, 380, 16117), new Vector3(-61898, 329, 16221), "exact", 0, false, false, false, SeparationCause.Wider, 900, 0), true);
        s.RecordSeparation(new SeparationRecord(31, false, "Namu", "Greenlander", 4, "Sawano", "Greenlander", 4, "GoTo", 322,
            new Vector3(-56056, 1028, 12468), new Vector3(-55757, 1089, 12351), "exact", 0, false, false, false, SeparationCause.OwnWalk, 1290, 1), true);
        s.Cohesion.Ended(20, 700);
        s.RecordSearch(100001, true, Caller.Request);
        s.RecordSearch(100001, true, Caller.GatePass);
        s.RecordSearch(50000, false, Caller.GatePass);
        s.RecordSearch(10, false, Caller.Other);
        s.RecordGateSearch(LatencyHistogram.FromMs(80));
        s.RecordGatePass(new GatePassRecord(1234, 90, LatencyHistogram.FromMs(475), 49, 24, 0, false, 9, 40, 34, 2, 150001, 1, 17, true, false), true);
        s.RecordGatePass(new GatePassRecord(1300, 95, LatencyHistogram.FromMs(266), 49, 0, 0, false, 9, 40, 0, 0, 0, 0, 17, true, false), true);
        s.RecordSearch(700, false, Caller.PathService);
        s.RecordBookedTwice(5000);
        s.Squads.Record(RouteKind.Alone, 1, 100, LatencyHistogram.FromMs(1), false, false);
        s.Squads.Record(RouteKind.Leader, 3, 9000, LatencyHistogram.FromMs(4), false, false);
        s.Squads.Record(RouteKind.Follower, 1, 200, LatencyHistogram.FromMs(1), false, false);
        s.Squads.Record(RouteKind.Follower, 2, 400, LatencyHistogram.FromMs(1), true, true);
        s.DropStuck(StuckDrop.NotWalking);
        return s;
    }

    static readonly Report.Context Ctx = new("0.61.0", "0.1.0", (100, 1000, 5), "test");

    public static readonly (string Name, Action<Checks> Run)[] All =
    [
        ("report: positions name the zone and the coordinates", c =>
        {
            c.Equal("zone 20.32 (-51400, 1610, 3674)", Report.Where(new Vector3(-51400, 1610, 3674)), "3D");
            c.Equal("zone 18.35 (-61738, 16238)", Report.Where(new Vector2(-61738, 16238)), "ground");
        }),
        ("report: the text has every section, the counts and the capped lines", c =>
        {
            string text = Report.Text(Filled(), Ctx);
            foreach (string section in new[] { "== Path requests", "== Slowest 10 requests", "== Requests with a search at the iteration limit: 5 (2 listed",
                         "== Movement events", "== Movement event lines (2 listed of 2", "== Per game minute", "== Probes", "== Summary",
                         "== Squad cohesion", "== Separation lines (the first 2 of 2)", "== Hotspots: the 30 cells", "== Busiest cell of each game minute",
                         "== Random sample of event lines from the whole session", "== A* searches by caller", "== Gate-code passes",
                         "== Squad routes", "== Other mods' patches", "report format 7", "Where the search work went", "== Probe targets on MeitouClient" })
                c.That(text.Contains(section), $"section '{section}'");
            c.That(text.Contains("from zone 20.32 (-51400, 1610, 3674) to zone 18.35 (-62461, 329, 16347)"), "limit line positions");
            c.That(text.Contains("player kayser (Greenlander, squad 0) at zone 18.35 (-61475, 376, 16143)"), "held order line");
            c.That(text.Contains("for 12 s (GoTo)"), "stuck line");
            c.That(text.Contains("2.0 minutes of game time"), "game minutes");
            c.That(text.Contains("MeitouClient 0.61.0"), "game version");
            c.That(text.Contains("player squad 0: Swamp Turtle (Swamp Turtle, radius 37.5 huge (>16), Follow, path exact, blocked 0) 454 units from kayser"),
                "separation line");
            c.That(text.Contains("stuck candidates left out: 0 in the grace after a load, 1 not walking"), "stuck rule counts");
            c.That(text.Contains("by the member's race (top 10):"), "race ranking");
            c.That(text.Contains("polygons expanded in all requests: ") && !text.Contains("polygons expanded in them"), "the request polygons named");
            c.That(text.Contains("passes: 2; total 741 ms, mean 370.5 ms, max 475.0 ms"), "gate pass totals");
            c.That(text.Contains("zones  49 (+24 -0)") && text.Contains("zones  49 (same zone set)"), "zone changes per pass");
            c.That(text.Contains("threads: pool thread 2"), "the pass's thread");
            c.That(text.Contains("Squad routes: 3 of 4 answered requests (75 %) used one: 1 as leader, 2 as follower (1 went their own way), 0 on a path"),
                "the squad routes line", Report.SquadLine(Filled()));
            c.That(text.Contains("the game books 1 searches, 5000 polygons, twice"), "searches booked twice");
            c.That(!text.Contains("ngine guards"), "no engine guards any more");
            var work = Report.SearchWork(Filled());
            c.That(work[2].Contains("path requests") && work[2].Contains("100001") && work[3].Contains("gate pass") && work[3].Contains("150001"),
                "work by caller", string.Join(" | ", work));
            c.That(work[3].Contains("60 %"), "the gate pass's share", work[3]);
        }),
        ("report: the summary is 3-5 lines a player can read, at the top", c =>
        {
            string text = Report.Text(Filled(), Ctx);
            int summary = text.IndexOf("== Summary", StringComparison.Ordinal), paths = text.IndexOf("== Path requests", StringComparison.Ordinal);
            c.That(summary > 0 && summary < paths, "before the path tables");
            var lines = Report.Summary(Filled(), 2);
            c.That(lines.Count is >= 3 and <= 5, "3-5 lines", lines.Count.ToString());
            c.That(lines[0].StartsWith("Separations: 2 (1.0 per game minute): 1 in player squads"), "separations per minute", lines[0]);
            c.That(lines[1].StartsWith("Most common cause: ") && lines[1].Contains("own walk (50 %)") && lines[1].Contains("wider than the leader (50 %)"),
                "the causes", lines[1]);
            c.That(lines[2].StartsWith("Worst hotspots: zone ") && lines[2].Contains("mostly limit hits"), "three worst hotspots", lines[2]);
            c.That(lines.Any(l => l.Contains("1 candidates left out by the rules")), "stuck rule total");
        }),
        ("report: the JSON parses and carries the same numbers", c =>
        {
            using var doc = JsonDocument.Parse(Report.Json(Filled(), Ctx));
            var root = doc.RootElement;
            c.Equal(6L, root.GetProperty("paths").GetProperty("total").GetInt64(), "total");
            c.Equal(5L, root.GetProperty("paths").GetProperty("long").GetProperty("n").GetInt64(), "long n");
            c.Equal(5L, root.GetProperty("paths").GetProperty("long").GetProperty("unreachable").GetInt64(), "long unreachable");
            c.Equal(1L, root.GetProperty("paths").GetProperty("rememberedAnswers").GetInt64(), "remembered");
            c.Equal(2, root.GetProperty("limitHits").GetArrayLength(), "capped limit lines");
            c.Equal(6, root.GetProperty("slowest").GetArrayLength(), "slowest");
            c.Equal(1L, root.GetProperty("movement").GetProperty("orderHeld").GetInt64(), "held");
            c.Equal(2, root.GetProperty("movementLines").GetArrayLength(), "move lines");
            c.Equal(MeitouPathTelemetry.Probes.ProbeSet.All.Length, root.GetProperty("probes").GetArrayLength(), "probes listed");
            c.Equal(7, root.GetProperty("reportFormat").GetInt32(), "report format");
            c.That(root.GetProperty("probes")[0].TryGetProperty("notTaken", out _) && root.GetProperty("probes")[0].TryGetProperty("il", out _),
                "each probe's IL and targets not taken");
            var by = root.GetProperty("searchesByCaller");
            c.Equal(150001L, by.GetProperty("gatePass").GetProperty("polygons").GetInt64(), "gate pass polygons");
            c.Equal(1L, by.GetProperty("pathRequests").GetProperty("limitHits").GetInt64(), "request limit hits");
            c.Equal(1L, by.GetProperty("other").GetProperty("searches").GetInt64(), "other searches");
            var gp = root.GetProperty("gatePasses");
            c.Equal(2L, gp.GetProperty("count").GetInt64(), "passes");
            c.Equal(24, gp.GetProperty("lines")[0].GetProperty("zonesAdded").GetInt32(), "zones added");
            c.Equal("pool", gp.GetProperty("lines")[0].GetProperty("threadKind").GetString(), "thread kind");
            var squads = root.GetProperty("squadRoutes");
            c.Equal(2L, squads.GetProperty("follower").GetProperty("requests").GetInt64(), "followers");
            c.Equal(1L, squads.GetProperty("follower").GetProperty("ownWay").GetInt64(), "a follower on its own way");
            c.Equal(9000L, squads.GetProperty("leader").GetProperty("polygons").GetInt64(), "the leader's polygons");
            c.Equal(1L, by.GetProperty("pathService").GetProperty("searches").GetInt64(), "the path service's own searches");
            c.Equal(1L, root.GetProperty("searches").GetProperty("engineBookedTwice").GetInt64(), "booked twice");
            c.That(!root.TryGetProperty("engineGuards", out _) && root.GetProperty("otherModsPatches").ValueKind == JsonValueKind.Array, "other mods' patches");
            c.Equal(100L, root.GetProperty("searches").GetProperty("engineSearches").GetInt64() + Filled().EngineAtStart.Searches, "engine delta");
            c.Equal(5.0, root.GetProperty("paths").GetProperty("long").GetProperty("maxMs").GetDouble(), "max ms");
            c.That(root.GetProperty("summary").GetArrayLength() is >= 3 and <= 5, "summary lines");
            var co = root.GetProperty("cohesion");
            c.Equal(2L, co.GetProperty("separations").GetInt64(), "separations");
            c.Equal(1L, co.GetProperty("playerSquads").GetInt64(), "player squads");
            c.Equal(1L, co.GetProperty("byCause").GetProperty("wider").GetInt64(), "by cause");
            c.Equal(1L, co.GetProperty("byRadius").GetProperty("huge (>16)").GetInt64(), "by radius");
            c.Equal(2, root.GetProperty("separationLines").GetArrayLength(), "separation lines");
            c.Equal("wider", root.GetProperty("separationLines")[0].GetProperty("cause").GetString(), "cause name");
            var hot = root.GetProperty("hotspots");
            c.Equal(9L, hot.GetProperty("events").GetInt64(), "hotspot events: 5 limit hits, 1 held, 1 stuck, 2 separations");
            c.That(hot.GetProperty("top").GetArrayLength() >= 1 && hot.GetProperty("byMinute").GetArrayLength() >= 1, "top and by minute");
            c.Equal(9, root.GetProperty("sample").GetArrayLength(), "sample (under its size: every event)");
            c.Equal(1L, root.GetProperty("movement").GetProperty("stuckLeftOut").GetProperty("notWalking").GetInt64(), "stuck left out");
            c.Equal(2L, root.GetProperty("minutes")[0].GetProperty("separations").GetInt64(), "separations per minute");
        }),
        ("report: writing puts both files in the folder and keeps the newest 20 sessions", c =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "pathtelemetry-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                string sessions = Path.Combine(dir, "sessions");
                Directory.CreateDirectory(sessions);
                for (int i = 0; i < 25; i++)
                {
                    File.WriteAllText(Path.Combine(sessions, $"path-telemetry-2020010{i / 10}-0000{i % 10:00}.txt"), "old");
                    File.WriteAllText(Path.Combine(sessions, $"path-telemetry-2020010{i / 10}-0000{i % 10:00}.json"), "{}");
                }
                string path = Report.Write(dir, Filled(), Ctx);
                c.That(File.Exists(path) && File.Exists(Path.Combine(dir, Report.JsonFile)), "both files");
                c.Equal(20, Directory.GetFiles(sessions, "*.txt").Length, "20 text sessions kept");
                c.Equal(20, Directory.GetFiles(sessions, "*.json").Length, "20 json sessions kept");
                c.That(Directory.GetFiles(sessions, "*.txt").Any(f => f.Contains(DateTime.Now.Year.ToString())), "this session kept");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }),
    ];
}
