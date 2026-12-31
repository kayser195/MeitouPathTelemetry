using System.Numerics;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Tests;

/// <summary>
/// The counters, the percentile maths, the capped logs, the ring and the top list, alone and under many threads.
/// </summary>
static class CoreTests
{
    static long Us(double micros) => LatencyHistogram.FromMs(micros / 1000);

    static PathRecord Path(float distance, double ms, Outcome outcome = Outcome.Exact, bool limit = false, int polygons = 10) =>
        new(Vector3.Zero, new Vector3(distance, 0, 0), 4, false, LatencyHistogram.FromMs(ms), polygons, outcome, limit, false, 0);

    public static readonly (string Name, Action<Checks> Run)[] All =
    [
        ("histogram: count, mean and max exact; empty gives 0", c =>
        {
            var h = new LatencyHistogram();
            c.Equal(0.0, h.PercentileMs(0.5), "empty p50");
            c.Equal(0.0, h.MeanMs, "empty mean");
            foreach (double ms in new[] { 1.0, 2.0, 3.0, 10.0 }) h.Record(LatencyHistogram.FromMs(ms));
            c.Equal(4L, h.Count, "count");
            c.Near(4.0, h.MeanMs, 0.001, "mean");
            c.Near(10.0, h.MaxMs, 0.001, "max");
            c.Near(16.0, h.SumMs, 0.001, "sum");
        }),
        ("histogram: percentiles within 5 % on a uniform spread 1..10000 µs", c =>
        {
            var h = new LatencyHistogram();
            for (int us = 1; us <= 10000; us++) h.Record(Us(us));
            c.Near(5.0, h.PercentileMs(0.5), 0.05, "p50 5 ms");
            c.Near(9.9, h.PercentileMs(0.99), 0.05, "p99 9.9 ms");
            c.Near(1.0, h.PercentileMs(0.1), 0.05, "p10 1 ms");
            c.That(h.PercentileMs(1.0) <= h.MaxMs, "p100 never above the max");
        }),
        ("histogram: buckets rise with the duration; tiny and huge values land in the end buckets", c =>
        {
            int last = -1;
            bool rising = true;
            for (double us = 0.5; us < 1e9; us *= 1.07)
            {
                int b = LatencyHistogram.BucketOf(us);
                rising &= b >= last;
                last = b;
            }
            c.That(rising, "monotonic");
            c.Equal(0, LatencyHistogram.BucketOf(0.1), "under 1 µs -> bucket 0");
            c.Equal(LatencyHistogram.Buckets - 1, LatencyHistogram.BucketOf(1e12), "overflow bucket");
            c.Equal(0, LatencyHistogram.BucketOf(double.NaN), "NaN -> bucket 0");
            var h = new LatencyHistogram();
            h.Record(-5);
            c.Equal(1L, h.Count, "a negative duration counts as 0");
        }),
        ("histogram: 16 threads x 20000 records, nothing lost", c =>
        {
            var h = new LatencyHistogram();
            Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 16 }, t =>
            {
                for (int i = 0; i < 20000; i++) h.Record(Us(1 + (i % 100)));
            });
            c.Equal(320000L, h.Count, "count");
            c.Near(50.5 / 1000, h.MeanMs, 0.001, "mean 50.5 µs");
            c.Near(0.1, h.MaxMs, 0.001, "max 100 µs");
        }),
        ("capped log: keeps the first N, counts every one; the limit can be lowered; count-only", c =>
        {
            var log = new CappedLog<int>(200);
            for (int i = 0; i < 500; i++) log.Add(i);
            c.Equal(200, log.Kept, "kept 200");
            c.Equal(500L, log.Offered, "offered 500");
            c.Equal(300L, log.Dropped, "dropped 300");
            var kept = log.Snapshot();
            c.That(kept.SequenceEqual(Enumerable.Range(0, 200)), "the first 200, in order");

            var small = new CappedLog<int>(200) { Limit = 5 };
            for (int i = 0; i < 10; i++) small.Add(i);
            small.CountOnly();
            c.Equal(5, small.Kept, "limit 5 keeps 5");
            c.Equal(11L, small.Offered, "count-only still counts");
            small.Limit = 5000;
            c.Equal(200, small.Limit, "limit clamped to the capacity");
            small.Clear();
            c.Equal(0, small.Kept, "cleared");
        }),
        ("capped log: 32 threads at once keep exactly the cap, no torn entries", c =>
        {
            var log = new CappedLog<(int A, int B)>(200);
            Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 32 }, t =>
            {
                for (int i = 0; i < 1000; i++) log.Add((t * 100000 + i, -(t * 100000 + i)));
            });
            var kept = log.Snapshot();
            c.Equal(200, kept.Count, "kept the cap");
            c.Equal(32000L, log.Offered, "offered all");
            c.That(kept.All(e => e.A == -e.B), "every entry whole");
        }),
        ("ring: keeps the last N in order", c =>
        {
            var ring = new Ring<int>(5);
            c.Equal(0, ring.Snapshot().Count, "empty");
            for (int i = 1; i <= 3; i++) ring.Add(i);
            c.That(ring.Snapshot().SequenceEqual([1, 2, 3]), "partial");
            for (int i = 4; i <= 12; i++) ring.Add(i);
            c.That(ring.Snapshot().SequenceEqual([8, 9, 10, 11, 12]), "the last 5", string.Join(",", ring.Snapshot()));
            c.Equal(12L, ring.Written, "written");
        }),
        ("top list: the 10 largest, largest first, also under 16 threads", c =>
        {
            var top = new TopN<int>(10);
            var rng = new Random(7);
            var keys = Enumerable.Range(0, 5000).Select(_ => (long)rng.Next(1_000_000)).ToArray();
            foreach (long k in keys) top.Offer(k, (int)k);
            var want = keys.OrderByDescending(k => k).Take(10).ToArray();
            c.That(top.Snapshot().Select(e => e.Key).SequenceEqual(want), "serial top 10");

            var shared = new TopN<int>(10);
            Parallel.For(0, 16, t =>
            {
                for (int i = 0; i < 10000; i++) shared.Offer(t * 10000 + i, i);
            });
            c.That(shared.Snapshot().Select(e => e.Key).SequenceEqual(Enumerable.Range(0, 10).Select(i => 159999L - i)), "parallel top 10");
        }),
        ("session: classes by distance at 1000 and 8000; outcomes, polygons and limit hits counted", c =>
        {
            var s = new Session();
            s.RecordPath(Path(999, 1), true);
            s.RecordPath(Path(1000, 1), true);
            s.RecordPath(Path(7999, 1, Outcome.Provisional), true);
            s.RecordPath(Path(8000, 1, Outcome.Unreachable, limit: true, polygons: 100001), true);
            s.RecordPath(Path(20000, 1, Outcome.NotFound), true);
            c.Equal(1L, s.ByReach[(int)Reach.Short].Count, "short");
            c.Equal(2L, s.ByReach[(int)Reach.Mid].Count, "mid (1000 and 7999)");
            c.Equal(2L, s.ByReach[(int)Reach.Long].Count, "long (8000 and 20000)");
            c.Equal(1L, s.Outcomes[(int)Reach.Mid, (int)Outcome.Provisional], "provisional");
            c.Equal(1L, s.OutcomeTotal(Outcome.Unreachable), "unreachable");
            c.Equal(1L, s.LimitHitPaths, "limit hit");
            c.Equal(1, s.LimitLines.Kept, "limit line kept");
            c.Equal(1L, s.Hotspots.Total, "the limit hit placed in a hotspot");
            c.Equal(1L, s.Sample.Seen, "and offered to the sample");
            c.Equal(100001L + 40, s.Polygons, "polygons");
            c.Equal(5L, s.Paths, "paths");
        }),
        ("session: lines off counts without keeping; caps hold", c =>
        {
            var s = new Session();
            s.LimitLines.Limit = 3;
            for (int i = 0; i < 10; i++) s.RecordPath(Path(10, 1, limit: true), keepLines: i % 2 == 0);
            c.Equal(10L, s.LimitHitPaths, "all counted");
            c.Equal(3, s.LimitLines.Kept, "cap 3");
            c.Equal(10L, s.LimitLines.Offered, "offered 10");
            var m = new MoveRecord(MoveEvent.Stuck, "a", "b", 1, false, Vector3.Zero, Vector2.Zero, 0, 0, 10, null);
            s.MoveLines.Limit = 0;
            s.RecordMove(m, true);
            c.Equal(1L, s.Count(MoveEvent.Stuck), "stuck counted");
            c.Equal(0, s.MoveLines.Kept, "cap 0 keeps none");
        }),
        ("session: 16 threads x 5000 paths and moves, every count exact", c =>
        {
            var s = new Session();
            var m = new MoveRecord(MoveEvent.BlockedLimit, "a", "b", 1, false, Vector3.Zero, Vector2.Zero, 1, 0, 0, null);
            Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 16 }, t =>
            {
                for (int i = 0; i < 5000; i++)
                {
                    s.RecordPath(Path(i % 3 == 0 ? 500 : i % 3 == 1 ? 5000 : 9000, 0.01 * (1 + i % 7), limit: i % 1000 == 0), true);
                    s.RecordSearch(10, false);
                    s.RecordMove(m, true);
                }
            });
            c.Equal(80000L, s.Paths, "paths");
            c.Equal(80000L, s.Searches, "searches");
            c.Equal(800000L, s.SearchIterations, "expanded");
            c.Equal(80000L, s.Count(MoveEvent.BlockedLimit), "moves");
            c.Equal(80L, s.LimitHitPaths, "limit hits");
            c.Equal(Session.MaxLines, s.MoveLines.Kept, "move lines at the capacity");
            c.Equal(80000L * 10, s.Polygons, "polygons");
            long byOutcome = Enum.GetValues<Outcome>().Sum(o => s.OutcomeTotal(o));
            c.Equal(80000L, byOutcome, "outcomes add up");
        }),
        ("session: the frequent kinds are counted but never offered to the line log", c =>
        {
            var s = new Session();
            foreach (var kind in new[] { MoveEvent.BlockedRepath, MoveEvent.UnderEnd, MoveEvent.NoPathNpc, MoveEvent.NoPathPlayer, MoveEvent.BlockedLimit })
                s.RecordMove(new MoveRecord(kind, "a", "b", 1, false, Vector3.Zero, Vector2.Zero, 1, 0, 0, null), true);
            c.Equal(1L, s.Count(MoveEvent.BlockedRepath), "re-ask counted");
            c.Equal(1L, s.MoveLines.Offered, "only the block-limit line offered");
            c.Equal(1, s.MoveLines.Kept, "and kept");
        }),
        ("session: reset clears everything", c =>
        {
            var s = new Session();
            s.RecordPath(Path(10, 1, limit: true), true);
            s.RecordSearch(5, true);
            s.GameTicks = 100;
            s.Reset();
            c.Equal(0L, s.Paths, "paths");
            c.Equal(0L, s.Searches, "searches");
            c.Equal(0, s.LimitLines.Kept, "lines");
            c.Equal(0, s.Slowest.Snapshot().Count, "slowest");
            c.Equal(0L, s.GameTicks, "ticks");
        }),
    ];
}
