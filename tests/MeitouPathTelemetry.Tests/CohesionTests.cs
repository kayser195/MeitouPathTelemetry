using System.Numerics;
using Meitou.Simulation.Movement;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Tests;

/// <summary>
/// 0.2.0's logic: the separation rule and its causes, the stuck rules, the hotspot map (cells, top list, per-minute busiest, caps), the
/// reservoir sample, the recent-event window, the separation totals, and all of it under many threads.
/// </summary>
static class CohesionTests
{
    const long Need = 240;   // 8 s at 30 ticks a second

    static SeparationRecord Sep(bool player = false, float memberRadius = 4, string race = "Shek", SeparationCause cause = SeparationCause.FellBehind,
        bool block = false, bool noPath = false, float x = 100, float z = 100, long minute = 0) =>
        new(7, player, "Leader", "Greenlander", 4, "Member", race, memberRadius, "Follow", 150, new Vector3(x, 0, z), Vector3.Zero, "exact", 0, block,
            noPath, false, cause, 600, minute);

    public static readonly (string Name, Action<Checks> Run)[] All =
    [
        ("cohesion: a member that was near and stays away while the leader moves is separated once, then ends with its length", c =>
        {
            var t = new CohesionTracker();
            c.Equal(CohesionTracker.Step.None, t.Observe(3, 1, false, true, 50, 1, Need, out _, out _), "near first");
            int separated = 0;
            long tick;
            for (tick = 16; tick <= 600; tick += 15)
                if (t.Observe(3, 1, true, false, 150 + tick / 10f, tick, Need, out long held, out _) == CohesionTracker.Step.Separated)
                {
                    separated++;
                    c.That(held >= Need, "held at least the time", held.ToString());
                }
            c.Equal(1, separated, "once per stretch");
            c.Equal(1, t.SeparatedCount, "away now");
            var end = t.Observe(3, 1, false, true, 60, tick, Need, out long total, out float max);
            c.Equal(CohesionTracker.Step.Ended, end, "back within the distance ends it");
            c.Equal(tick - 16, total, "length from the stretch's first look");
            c.That(max >= 150 + 585 / 10f - 1, "farthest kept", max.ToString("0"));
            c.Equal(0, t.SeparatedCount, "none away");
        }),
        ("cohesion: never near its leader (a guard at its post) never separates; a short stretch does not count", c =>
        {
            var t = new CohesionTracker();
            bool any = false;
            for (long tick = 1; tick <= 3000; tick += 15) any |= t.Observe(1, 1, true, false, 500, tick, Need, out _, out _) == CohesionTracker.Step.Separated;
            c.That(!any, "member never near: none");

            t.Observe(2, 1, false, true, 10, 1, Need, out _, out _);
            for (long tick = 16; tick < 16 + Need; tick += 15) any |= t.Observe(2, 1, true, false, 200, tick, Need, out _, out _) == CohesionTracker.Step.Separated;
            c.That(!any, "under the time: none");
        }),
        ("cohesion: the leader stopping ends the stretch; the member, still away, starts no new one until it has been back", c =>
        {
            var t = new CohesionTracker();
            t.Observe(4, 1, false, true, 10, 1, Need, out _, out _);
            for (long tick = 16; tick <= 400; tick += 15) t.Observe(4, 1, true, false, 300, tick, Need, out _, out _);
            c.Equal(CohesionTracker.Step.Ended, t.Observe(4, 1, false, false, 300, 415, Need, out _, out _), "leader stopped: ended");
            bool again = false;
            for (long tick = 430; tick <= 1500; tick += 15) again |= t.Observe(4, 1, true, false, 300, tick, Need, out _, out _) == CohesionTracker.Step.Separated;
            c.That(!again, "still away, the leader moving again: no new separation");
            t.Observe(4, 1, false, true, 20, 1515, Need, out _, out _);
            for (long tick = 1530; tick <= 2000; tick += 15) again |= t.Observe(4, 1, true, false, 300, tick, Need, out _, out _) == CohesionTracker.Step.Separated;
            c.That(again, "back once, away again: a new separation");
        }),
        ("cohesion: another character in the slot or a member leaving ends the stretch", c =>
        {
            var t = new CohesionTracker();
            t.Observe(5, 1, false, true, 10, 1, Need, out _, out _);
            for (long tick = 16; tick <= 400; tick += 15) t.Observe(5, 1, true, false, 300, tick, Need, out _, out _);
            c.Equal(CohesionTracker.Step.Ended, t.Observe(5, 2, true, false, 300, 415, Need, out _, out _), "new generation ends it");
            c.Equal(CohesionTracker.Step.None, t.Observe(5, 2, true, false, 300, 430, Need, out _, out _), "the new one was never near");
            t.Observe(6, 1, false, true, 10, 1, Need, out _, out _);
            for (long tick = 16; tick <= 400; tick += 15) t.Observe(6, 1, true, false, 300, tick, Need, out _, out _);
            c.Equal(1, t.Ongoing(400).Count(), "one under way");
            c.Equal(CohesionTracker.Step.Ended, t.Leave(6, 415, out long held, out _), "leaving ends it");
            c.That(held > 0, "with its length");
            c.Equal(CohesionTracker.Step.None, t.Leave(999, 415, out _, out _), "an unknown slot: nothing");
        }),
        ("cohesion: the cause rule's order (blocked, no path, own walk, wider, slower, busy, fell behind)", c =>
        {
            c.Equal(SeparationCause.Blocked, Core.Cohesion.CauseOf(true, true, true, true, true, true), "blocked first");
            c.Equal(SeparationCause.NoPath, Core.Cohesion.CauseOf(false, true, true, true, true, true), "then no path");
            c.Equal(SeparationCause.OwnWalk, Core.Cohesion.CauseOf(false, false, true, true, true, false), "then own walk");
            c.Equal(SeparationCause.Wider, Core.Cohesion.CauseOf(false, false, false, true, true, true), "then wider");
            c.Equal(SeparationCause.Slower, Core.Cohesion.CauseOf(false, false, false, false, true, true), "then slower");
            c.Equal(SeparationCause.Busy, Core.Cohesion.CauseOf(false, false, false, false, false, true), "then busy");
            c.Equal(SeparationCause.FellBehind, Core.Cohesion.CauseOf(false, false, false, false, false, false), "else fell behind");
            c.That(Sep(memberRadius: 7).Wider && !Sep(memberRadius: 4.3f).Wider, "wider: radius over the leader's by more than 0.5");
            c.Equal("huge (>16)", RadiusClass.Name(37.5f), "turtle class");
            c.Equal("medium (5-10)", RadiusClass.Name(7), "garru class");
            c.Equal("human (<=5)", RadiusClass.Name(4), "human class");
        }),
        ("stuck rules: grace after a load, not walking, a follower near its slot; a walk with a far goal is kept", c =>
        {
            c.Equal(StuckDrop.LoadGrace, StuckRules.Drop(100, 600, CharacterTask.GoTo, 5000, 50), "within the grace");
            c.Equal(StuckDrop.NotWalking, StuckRules.Drop(700, 600, CharacterTask.Treat, 5000, 50), "treating");
            c.Equal(StuckDrop.NotWalking, StuckRules.Drop(700, 600, CharacterTask.Attack, 5000, 50), "fighting");
            c.Equal(StuckDrop.FollowerAtSlot, StuckRules.Drop(700, 600, CharacterTask.Follow, 30, 50), "follower at its slot");
            c.Equal((StuckDrop?)null, StuckRules.Drop(700, 600, CharacterTask.Follow, 80, 50), "follower far from its aim: kept");
            c.Equal((StuckDrop?)null, StuckRules.Drop(700, 600, CharacterTask.GoTo, 1450, 50), "walk with a far goal: kept");
            c.Equal((StuckDrop?)null, StuckRules.Drop(700, 0, CharacterTask.GoTo, 5, 50), "grace 0: kept");
        }),
        ("session: a dropped stuck candidate is counted by rule", c =>
        {
            var s = new Session();
            s.DropStuck(StuckDrop.NotWalking);
            s.DropStuck(StuckDrop.NotWalking);
            s.DropStuck(StuckDrop.LoadGrace);
            c.Equal(2L, s.StuckDrops[(int)StuckDrop.NotWalking], "not walking");
            c.Equal(1L, s.StuckDrops[(int)StuckDrop.LoadGrace], "grace");
            s.Reset();
            c.Equal(0L, s.StuckDrops.Sum(), "reset");
        }),
        ("hotspots: events cluster into 200-unit cells with counts by kind, minutes and distinct characters and squads", c =>
        {
            var h = new HotspotMap();
            h.Add(HotKind.GiveUp, 10, 10, 3, "a", 1);
            h.Add(HotKind.GiveUp, 190, 199, 5, "b", 1);
            h.Add(HotKind.LimitHit, 150, 20, 4, null, -1);
            h.Add(HotKind.Separation, 210, 10, 4, "a", 2);
            h.Add(HotKind.Stuck, -10, 10, 4, "c", 3);
            var top = h.Top(30);
            c.Equal(3, top.Count, "three cells");
            var first = top[0];
            c.Equal(3L, first.Total, "the busiest holds three");
            c.Equal(2L, first.Counts[(int)HotKind.GiveUp], "two give-ups");
            c.Equal(1L, first.Counts[(int)HotKind.LimitHit], "one limit hit");
            c.Equal((3L, 5L), (first.FirstMinute, first.LastMinute), "first and last minute");
            c.Equal(2, first.Characters, "two characters (the request knows none)");
            c.Equal(1, first.Squads, "one squad");
            c.Equal(new Vector2(100, 100), first.Centre, "cell centre");
            c.Equal(new Vector2(-100, 100), HotspotMap.CentreOf(HotspotMap.KeyOf(-10, 10)), "negative side");
            h.Add(HotKind.Stuck, float.NaN, 0, 4, "x", 1);
            c.Equal(5L, h.Total, "a non-finite position is ignored");
        }),
        ("hotspots: the top list is ordered and capped; the busiest cell of each minute", c =>
        {
            var h = new HotspotMap();
            for (int cell = 0; cell < 50; cell++)
                for (int k = 0; k <= cell; k++) h.Add(HotKind.BlockLimit, cell * 200 + 50, 50, cell / 10, null, -1);
            var top = h.Top(30);
            c.Equal(30, top.Count, "30 listed");
            c.That(top.Zip(top.Skip(1)).All(p => p.First.Total >= p.Second.Total), "most first");
            c.Equal(50L, top[0].Total, "the busiest has 50");
            var minutes = h.ByMinute();
            c.Equal(5, minutes.Count, "five minutes");
            c.That(minutes.Select(m => m.Minute).SequenceEqual([0L, 1, 2, 3, 4]), "in order");
            c.Equal(50, minutes[^1].Count, "minute 4's busiest cell holds 50");
            c.Equal(new Vector2(49 * 200 + 100, 100), minutes[^1].Centre, "at the last cell");
        }),
        ("hotspots: an event placed with an older minute joins the minute being counted", c =>
        {
            var h = new HotspotMap();
            h.Add(HotKind.Stuck, 5, 5, 3, null, -1);
            h.Add(HotKind.Stuck, 5, 5, 2, null, -1);
            h.Add(HotKind.Stuck, 5, 5, 4, null, -1);
            var m = h.ByMinute();
            c.That(m.Select(x => x.Minute).SequenceEqual([3L, 4]), "minutes 3 and 4 only", string.Join(",", m.Select(x => x.Minute)));
            c.Equal(2, m[0].Count, "minute 3 took the late event");
            c.Equal((3L, 4L), (h.Top(1)[0].FirstMinute, h.Top(1)[0].LastMinute), "the cell's minutes");
        }),
        ("hotspots: at most 4096 cells (later new cells only counted), at most 64 distinct names per cell", c =>
        {
            var h = new HotspotMap();
            for (int i = 0; i < HotspotMap.MaxCells + 100; i++) h.Add(HotKind.Stuck, i * 200 + 1, 1, 0, null, -1);
            c.Equal(HotspotMap.MaxCells, h.CellCount, "cells capped");
            c.Equal(100L, h.Overflow, "the rest counted");
            var one = new HotspotMap();
            for (int i = 0; i < 100; i++) one.Add(HotKind.GiveUp, 5, 5, 0, "n" + i, i);
            var cell = one.Top(1)[0];
            c.That(cell.Characters == HotspotMap.DistinctCap && cell.CharactersCapped, "names capped and marked");
            c.That(cell.Squads == HotspotMap.DistinctCap && cell.SquadsCapped, "squads capped and marked");
        }),
        ("reservoir: keeps everything while under its size; past it, late events are as likely as early ones", c =>
        {
            var r = new Reservoir<int>(100);
            for (int i = 0; i < 50; i++) r.Offer(i);
            c.That(r.Snapshot().SequenceEqual(Enumerable.Range(0, 50)), "all kept under the size");
            var big = new Reservoir<int>(100);
            for (int i = 0; i < 100_000; i++) big.Offer(i);
            var kept = big.Snapshot();
            c.Equal(100, kept.Count, "100 kept");
            c.Equal(100, kept.Distinct().Count(), "no repeats");
            int late = kept.Count(v => v >= 50_000);
            c.That(late is >= 30 and <= 70, "about half from the second half", late.ToString());
            c.That(kept.Any(v => v >= 90_000), "the last tenth shows");
            c.Equal(100_000L, big.Seen, "seen");
            big.Limit = 10;
            c.Equal(10, big.Snapshot().Count, "a lower limit keeps fewer");
            var none = new Reservoir<int>(100) { Limit = 0 };
            none.Offer(1);
            c.That(none.Snapshot().Count == 0 && none.Seen == 1, "limit 0: none kept, still seen");
        }),
        ("recent events: a block or a missing path counts for 30 s, per character, and the map stays bounded", c =>
        {
            var r = new RecentEvents();
            object a = new(), b = new();
            r.Block(a, 1000);
            r.NoPath(b, 1000);
            c.Equal((true, false), r.Within(a, 1500, 900), "a blocked 500 ticks ago");
            c.Equal((false, false), r.Within(a, 2000, 900), "a: past the window");
            c.Equal((false, true), r.Within(b, 1100, 900), "b: no path");
            c.Equal((false, false), r.Within(new object(), 1100, 900), "someone else: nothing");
            c.Equal((false, false), r.Within(a, 900, 900), "a tick before it (another world's clock): nothing");
            for (int i = 0; i < RecentEvents.Cap + 10; i++) r.Block(new object(), 2000 + i);
            c.That(r.Count <= RecentEvents.Cap, "bounded", r.Count.ToString());
        }),
        ("separation totals: shares, means and rankings", c =>
        {
            var s = new Session();
            s.RecordSeparation(Sep(player: true, memberRadius: 37.5f, race: "Swamp Turtle", cause: SeparationCause.Wider), true);
            s.RecordSeparation(Sep(player: true, memberRadius: 7, race: "Garru", cause: SeparationCause.Wider, block: true), true);
            s.RecordSeparation(Sep(race: "Shek", cause: SeparationCause.Blocked, block: true), true);
            s.RecordSeparation(Sep(race: "Shek", cause: SeparationCause.FellBehind, noPath: true), false);
            s.Cohesion.Ended(10, 200);
            s.Cohesion.Ended(30, 600);
            var v = s.Cohesion.Snapshot();
            c.Equal((2L, 2L), (v.Player, v.Npc), "player and NPC squads");
            c.Equal(2L, v.Wider, "two wider");
            c.Equal(2L, v.RecentBlock, "two blocked before");
            c.Equal(1L, v.RecentNoPath, "one without a path before");
            c.Equal(20.0, v.MeanSeconds, "mean duration");
            c.Equal(30.0, v.MaxSeconds, "max duration");
            c.Equal(400.0, v.MeanDistance, "mean farthest");
            c.Equal("Shek", v.ByRace[0].Race, "Shek ranks first");
            c.Equal(1L, v.ByRadius[3], "one huge");
            c.Equal(2L, v.ByCause[(int)SeparationCause.Wider], "by cause");
            c.Equal(3, s.SeparationLines.Kept, "lines kept (one was count-only)");
            c.Equal(4L, s.Hotspots.Total, "every separation placed");
            c.Equal(4L, s.Sample.Seen, "and sampled");
        }),
        ("stress: 16 threads record paths, moves and separations into the counters, hotspots and sample at once; every count exact", c =>
        {
            var s = new Session();
            s.MoveLines.Limit = 100;
            Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 16 }, t =>
            {
                for (int i = 0; i < 3000; i++)
                {
                    s.GameMinute = i / 300;
                    s.RecordPath(new PathRecord(new Vector3(t * 300, 0, i % 7 * 300), new Vector3(t * 300 + 50, 0, 0), 4, false, 100, 5, Outcome.Exact,
                        i % 10 == 0, false, 0), true);
                    s.RecordMove(new MoveRecord(i % 2 == 0 ? MoveEvent.GaveUpNpc : MoveEvent.BlockedRepath, "w" + t, "Shek", t, false,
                        new Vector3(t * 300, 0, 0), Vector2.Zero, 1, i, 0, null), true);
                    if (i % 100 == 0) s.Recent.Block(s, i);
                    if (i % 50 == 0)
                        lock (s) s.RecordSeparation(Sep(x: t * 300, z: i), true);
                }
            });
            c.Equal(48000L, s.Paths, "paths");
            c.Equal(4800L, s.LimitHitPaths, "limit hits");
            c.Equal(24000L, s.Count(MoveEvent.GaveUpNpc), "give-ups");
            c.Equal(24000L, s.Count(MoveEvent.BlockedRepath), "re-asks (not placed)");
            c.Equal(16L * 60, s.Cohesion.Snapshot().Total, "separations");
            c.Equal(4800L + 24000 + 960, s.Hotspots.Total, "hotspot events: limit hits, give-ups, separations");
            c.Equal(4800L + 24000 + 960, s.Sample.Seen, "sampled the same");
            c.Equal(100, s.Sample.Snapshot().Count, "sample at its limit");
            c.Equal(100, s.MoveLines.Kept, "first 100 move lines");
            var minutes = s.Hotspots.ByMinute();
            c.That(s.Hotspots.Top(30).Count == 30, "top 30");
            c.That(minutes.Count is >= 1 and <= 10 && minutes.Zip(minutes.Skip(1)).All(p => p.First.Minute < p.Second.Minute),
                "at most ten minutes, each once, in order (a late event joins the current minute)", minutes.Count.ToString());
        }),
    ];
}
