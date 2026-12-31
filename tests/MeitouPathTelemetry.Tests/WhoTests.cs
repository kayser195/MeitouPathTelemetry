using System.Numerics;
using System.Text.Json;
using Meitou.Simulation;
using MeitouPathTelemetry.Core;
using MeitouPathTelemetry.Probes;

namespace MeitouPathTelemetry.Tests
{
    /// <summary>
    /// 0.4.0: who asks (the who table, repeating requests with names), names per hotspot, the time-sliced logs, the queue timeline and repath
    /// commands, block details in the report, the guards' extra counters, and the new probes on the real game.
    /// </summary>
    static class WhoTests
    {
        static readonly WhoInfo Ann = new("Ann", "Greenlander", 7, false, "GoTo", "JobLabour", "Bob", "Squin Bar", 3, 1);
        static readonly WhoInfo Kay = new("kayser", "Shek", 0, true, "Follow", null, null, null, 4, 2);

        static PathRecord Hopeless(WhoInfo? who, float dx = 0, Outcome outcome = Outcome.Unreachable, bool limit = true) =>
            new(new Vector3(-47248 + dx, 177, 47980), new Vector3(-47298, 190, 47899), 4, false, LatencyHistogram.FromMs(90), limit ? 200002 : 30, outcome,
                limit, false, 0, who);

        static readonly Report.Context Ctx = new("0.38.1", "0.4.0", (0, 0, 0), "test");

        public static readonly (string Name, Action<Checks> Run)[] All =
        [
            ("sliced log: a busy first slice cannot take every line; later slices keep a share; the limit trims the fullest", c =>
            {
                long minute = 0;
                var log = new SlicedLog<int>(100, () => minute) { Limit = 10 };
                for (int i = 0; i < 50; i++) log.Add(i);
                c.Equal(10, log.Kept, "the first slice fills the log");
                minute = 30;
                for (int i = 100; i < 105; i++) log.Add(i);
                minute = 60;
                for (int i = 200; i < 205; i++) log.Add(i);
                var kept = log.Snapshot();
                c.Equal(10, kept.Count, "still 10");
                c.That(kept.Count(x => x < 100) >= 3 && kept.Count(x => x is >= 100 and < 200) >= 3 && kept.Count(x => x >= 200) >= 3,
                    "each slice keeps a share", string.Join(",", kept));
                c.That(kept.SequenceEqual(kept.OrderBy(x => x)), "in time order");
                c.Equal(60L, log.Offered, "every event counted");
                c.Equal(50L, log.Dropped, "dropped");
                log.Limit = 4;
                c.Equal(4, log.Kept, "lowered limit trims");
                log.Limit = 0;
                c.That(!log.Add(1) && log.Kept == 0, "limit 0 keeps none");
                log.Clear();
                c.Equal(0L, log.Offered, "cleared");
            }),
            ("sliced log: 16 threads at once keep exactly the limit and count every event", c =>
            {
                long minute = 0;
                var log = new SlicedLog<int>(200, () => Interlocked.Read(ref minute)) { Limit = 50 };
                Parallel.For(0, 16, t =>
                {
                    for (int i = 0; i < 2000; i++)
                    {
                        if (t == 0 && i % 100 == 0) Interlocked.Increment(ref minute);
                        log.Add(i);
                    }
                });
                c.Equal(50, log.Kept, "kept at the limit");
                c.Equal(32000L, log.Offered, "offered");
            }),
            ("who table: a request's character finds the latest who of its slot and generation only", c =>
            {
                var t = new WhoTable();
                t.Set(3, Ann);
                t.Set(1000, Kay with { Slot = 1000 });
                c.Equal(Ann, t.Get(new CharacterId(3, 1)), "same generation");
                c.Equal(null, t.Get(new CharacterId(3, 2)), "another generation is not it");
                c.Equal("kayser", t.Get(new CharacterId(1000, 2))?.Name, "grown past the first size");
                c.Equal(null, t.Get(new CharacterId(-1, 0)), "none");
                c.That(Ann.Describe().Contains("task JobLabour") && Ann.Describe().Contains("target Bob") && Ann.Describe().Contains("site Squin Bar"),
                    "describe names task, target and site", Ann.Describe());
            }),
            ("repeating requests: one line per pair, up to 3 names, spacing, results, polygons; no-path without a limit counts too", c =>
            {
                var s = new Session();
                for (int i = 0; i < 6; i++)
                {
                    s.SetGameSeconds(100 + i * 6);
                    s.RecordPath(Hopeless(i % 2 == 0 ? Ann : Kay, dx: i % 3), true);
                }
                s.RecordPath(Hopeless(Ann with { Name = "Cid" }), true);
                s.RecordPath(Hopeless(Ann with { Name = "Dee" }), true);
                s.RecordPath(Hopeless(null), true);
                s.RecordPath(Hopeless(Ann, outcome: Outcome.NotFound, limit: false) with { To = new Vector3(5000, 0, 5000) }, true);
                s.RecordPath(Hopeless(Ann, outcome: Outcome.Exact, limit: false) with { To = new Vector3(9000, 0, 9000) }, true);
                var top = s.Repeats.Top(10, least: 1);
                c.Equal(2, top.Count, "two pairs (an exact request without a limit is not one)");
                var e = top[0];
                c.Equal(9L, e.Count, "starts within the rounding are one pair");
                c.Equal(3, e.Names.Count, "three names kept");
                c.Equal(1L, e.OtherNames, "the fourth counted as others");
                c.Equal(1L, e.Direct, "one not through the path service");
                c.Equal(9L, e.Outcomes[(int)Outcome.Unreachable], "results");
                c.Equal(9L * 200002, e.Polygons, "polygons");
                c.Near(6, e.Spacing().Median, 0.01, "median spacing 6 s");
                c.Equal(1L, top[1].NoPath, "the no-path pair");
                c.Equal(10L, s.Repeats.Total, "every limit-hit or no-path request counted (not the exact one)");
            }),
            ("repeating requests: the pocket hint is asked once per pair, and the table is capped", c =>
            {
                var t = new RepeatTable();
                int asked = 0;
                for (int i = 0; i < 5; i++) t.Add(Hopeless(Ann), i, 0, () => { asked++; return "POCKET of 34 polygons"; });
                c.Equal(1, asked, "asked once");
                c.Equal("POCKET of 34 polygons", t.Top(1)[0].Pocket, "kept");
                for (int i = 0; i < RepeatTable.MaxPairs + 10; i++) t.Add(Hopeless(Ann) with { To = new Vector3(i * 100, 0, 0) }, 0, 0, null);
                c.Equal(RepeatTable.MaxPairs, t.Count, "capped");
                c.That(t.Overflow > 0, "overflow counted");
            }),
            ("hotspots: up to 5 characters per cell, each with race, squad, counts by kind and minutes; limit hits carry who asked", c =>
            {
                var s = new Session();
                s.GameMinute = 4;
                s.RecordPath(Hopeless(Ann), true);
                for (int i = 0; i < 8; i++)
                    s.RecordMove(new MoveRecord(MoveEvent.GaveUpNpc, "w" + i, "Shek", i, false, new Vector3(-47248, 0, 47980), Vector2.Zero, 3, 100, 0, null), true);
                var h = s.Hotspots.Top(1)[0];
                c.Equal(HotspotMap.NamedCap, h.Named.Count, "five named");
                var ann = h.Named.First(n => n.Name == "Ann");
                c.That(ann.Race == "Greenlander" && ann.Squad == 7 && ann.Counts[(int)HotKind.LimitHit] == 1 && ann.FirstMinute == 4, "Ann's line");
                c.Equal(9, h.Characters, "all counted as characters");
                string text = Report.Text(s, Ctx);
                c.That(text.Contains("== Who is in the hotspots") && text.Contains("Ann (Greenlander, squad 7) 1 events") && text.Contains("and 4 more"),
                    "the report's hotspot names", Extract(text, "== Who is in the hotspots"));
            }),
            ("queue timeline: per-second peaks, bursts with zones and tasks, repath marks and resubmits", c =>
            {
                var q = new QueueTimeline(() => 3);
                q.Repath(10, 5, 3, 2, [1, 2, 3], 0);
                for (int i = 0; i < 60; i++) q.Submit(5, 3, i, i + 1, "21.42", "GoTo");
                q.Submit(6, 3, 1, 2, "20.43", "Follow");
                q.Observe(7, 3, 0);
                var seconds = q.SecondsKept();
                c.That(seconds.Count == 3 && seconds[0].Peak == 60 && seconds[0].Submits == 60 && seconds[0].FromRepath == 3, "second 5",
                    string.Join(" ", seconds));
                c.Equal(0, seconds[1].FromRepath, "a slot's mark is used once");
                var bursts = q.Bursts.Snapshot();
                c.That(bursts.Count == 1 && bursts[0].Zones.StartsWith("21.42 x60") && bursts[0].Tasks.StartsWith("GoTo") && bursts[0].RepathCommands == 1,
                    "one burst over 50", string.Join(" ", bursts));
                var r = q.Repaths()[0];
                c.That(r.Marked == 3 && r.Resubmitted == 3 && r.Zones == 2, "the repath: 3 marked, 3 asked again");
                c.Equal((61L, 3L), (q.Totals.Submits, q.Totals.FromRepath), "totals");
            }),
            ("report 0.4.0: repeating requests, queue, block details, guards groups, who on limit lines; JSON carries them", c =>
            {
                var s = new Session();
                for (int i = 0; i < 3; i++)
                {
                    s.SetGameSeconds(i * 5);
                    s.RecordPath(Hopeless(Ann), true);
                }
                s.Queue.Submit(1, 0, 1, 70, "21.42", "GoTo");
                s.Queue.Observe(2, 0, 0);
                s.BlockDetails.Add(new BlockDetail(new BlockCapture(MoveEvent.GaveUpNpc, 1, 1, "Ann", "Greenlander", 7, false, 900, 0, new Vector3(1, 2, 3),
                    new Vector2(4, 5), 4, 2, 6, int.MaxValue, [], 0, null, -1, 1, "JobLabour", -1, 0, null, 3), "can cut to the current waypoint NO",
                    "height gap (no navmesh: Flat)"));
                var ctx = Ctx with { Guards = EngineGuardsStatus.Read(typeof(Fakes.Rich.EngineGuards)) };
                string text = Report.Text(s, ctx);
                foreach (string part in new[] { "== Repeating requests", "Ann (Greenlander, squad 7, GoTo, task JobLabour, target Bob, site Squin Bar) x3",
                             "== Path queue timeline", "seconds above 50 waiting (1 listed", "== Block details", "can cut to the current waypoint NO",
                             "skipped: height gap (no navmesh: Flat)", "memo clears by cause: memo.ClearedWorld 5, memo.ClearedDoors 2",
                             "navmesh swaps: not available in this version", "label world joins: labels.WorldsJoined 61", "by Ann (Greenlander",
                             "peak-waiting", "report format 6" })
                    c.That(text.Contains(part), $"text has '{part}'");
                using var doc = JsonDocument.Parse(Report.Json(s, ctx));
                var root = doc.RootElement;
                c.Equal(6, root.GetProperty("reportFormat").GetInt32(), "format 6");
                c.Equal(3L, root.GetProperty("repeats")[0].GetProperty("count").GetInt64(), "repeats");
                c.Equal("Ann", root.GetProperty("repeats")[0].GetProperty("who")[0].GetProperty("character").GetProperty("name").GetString(), "who");
                c.Equal(70, root.GetProperty("queue").GetProperty("maxPeak").GetInt32(), "queue peak");
                c.Equal(1, root.GetProperty("blockDetails").GetArrayLength(), "block details");
                c.Equal("Ann", root.GetProperty("limitHits")[0].GetProperty("who").GetProperty("name").GetString(), "who on a limit line");
                c.Equal("not available in this version",
                    root.GetProperty("engineGuards").GetProperty("now").GetProperty("groups").GetProperty("navmesh swaps").GetString(), "a missing group");
            }),
            ("guards: the older shape (no memo, no labels) reads every group as not available, never fails", c =>
            {
                var g = EngineGuardsStatus.Read(typeof(Fakes.Good.EngineGuards));
                c.Equal("installed", g.Kind, "installed");
                c.That(g.Groups.Count == 5 && g.Groups.All(x => x.Values is null), "every group not available",
                    string.Join("; ", g.Groups.Select(x => $"{x.Group}={x.Values}")));
                c.That(EngineGuardsStatus.MoreLines(g).All(l => l.EndsWith("not available in this version")), "the lines say so");
                var rich = EngineGuardsStatus.Read(typeof(Fakes.Rich.EngineGuards));
                c.That(rich.Extras.Any(x => x.Name == "counters.KeptSameRegion" && x.Value == 311), "extra counters read", string.Join(",", rich.Extras));
                c.That(rich.Groups.First(x => x.Group == "fall-through reasons").Values!.Contains("counters.KeptSqueeze 3"), "fall-through group");
            }),
            ("real probes 0.4.0: path-answer, submit-path and repath patch on this version", c =>
            {
                foreach (var p in new[] { ProbeSet.PathAnswer, ProbeSet.SubmitPath, ProbeSet.Repath })
                    c.Equal(ProbeState.Active, p.State, $"{p.Name} ({p.Target}) {p.Detail}");
                c.Equal("Answer", ProbeSet.PathAnswer.MethodName, "path-answer on Answer itself");
            }),
        ];

        static string Extract(string text, string header)
        {
            int at = text.IndexOf(header, StringComparison.Ordinal);
            return at < 0 ? "(missing)" : text[at..Math.Min(text.Length, at + 400)];
        }
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.Rich
{
    readonly record struct Counters(long Skipped, long SkippedPolygons, long SkippedAtLimit, long NotReady, long Materialized, long MemoHits, long Faults,
        long KeptSameRegion, long KeptSqueeze);

    sealed class Memo
    {
        public long Cleared => 7;
        public long ClearedWorld => 5;
        public long ClearedDoors => 2;
        public int Count => 12;
    }

    sealed class Labels
    {
        public long WorldsJoined => 61;
        public long PassedOver => 0;
    }

    static class EngineGuards
    {
        public static Counters Counters => new(3, 300003, 3, 7, 1, 4, 0, 311, 3);
        public static (GuardState State, string? Why) Guard => (GuardState.Active, null);
        public static (GuardState State, string? Why) Remember => (GuardState.Active, null);
        public static Memo Memo => new();
        public static Labels Labels => new();
    }
}
