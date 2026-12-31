using System.Numerics;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Tests;

/// <summary>
/// The stuck rule (<see cref="StuckTracker"/>), the part of the sampler that needs no world.
/// </summary>
static class StuckTests
{
    const long Need = 300; // 10 s at 30 ticks a second
    const float Reach = 20;

    public static readonly (string Name, Action<Checks> Run)[] All =
    [
        ("stuck: a walker within the reach for the whole threshold is reported once", c =>
        {
            var t = new StuckTracker();
            int reports = 0;
            for (long tick = 1; tick <= 1000; tick += 15)
            {
                var step = t.Observe(0, true, 1, true, new Vector2(100 + tick % 7, 50), tick, Need, Reach, out _);
                if (step == StuckStep.BecameStuck) reports++;
            }
            c.Equal(1, reports, "one report per stretch");
            c.Equal(1, t.StuckCount, "stuck now");
        }),
        ("stuck: a walker that keeps moving is never reported", c =>
        {
            var t = new StuckTracker();
            bool any = false;
            for (long tick = 1; tick <= 3000; tick += 15)
                any |= t.Observe(0, true, 1, true, new Vector2(tick * 2f, 0), tick, Need, Reach, out _) == StuckStep.BecameStuck;
            c.That(!any, "no report");
        }),
        ("stuck: moving on ends the stretch with its length; then it can be reported again", c =>
        {
            var t = new StuckTracker();
            long held = 0;
            StuckStep step = StuckStep.None;
            for (long tick = 1; tick <= 400; tick += 15) t.Observe(0, true, 1, true, Vector2.Zero, tick, Need, Reach, out _);
            step = t.Observe(0, true, 1, true, new Vector2(500, 0), 451, Need, Reach, out held);
            c.Equal(StuckStep.Ended, step, "ended");
            c.Equal(450L, held, "held 450 ticks (from tick 1)");
            c.Equal(0, t.StuckCount, "no longer stuck");
            int again = 0;
            for (long tick = 466; tick <= 1200; tick += 15)
                if (t.Observe(0, true, 1, true, new Vector2(500, 0), tick, Need, Reach, out _) == StuckStep.BecameStuck) again++;
            c.Equal(1, again, "reported again in the new stretch");
        }),
        ("stuck: stopping walking, another character in the slot, or an unloaded zone begins afresh", c =>
        {
            var t = new StuckTracker();
            for (long tick = 1; tick <= 400; tick += 15) t.Observe(0, true, 1, true, Vector2.Zero, tick, Need, Reach, out _);
            c.Equal(StuckStep.Ended, t.Observe(0, false, 1, true, Vector2.Zero, 420, Need, Reach, out _), "not walking ends it");

            for (long tick = 1; tick <= 400; tick += 15) t.Observe(1, true, 1, true, Vector2.Zero, tick, Need, Reach, out _);
            c.Equal(StuckStep.Ended, t.Observe(1, true, 2, true, Vector2.Zero, 420, Need, Reach, out _), "new generation ends it");
            c.Equal(StuckStep.None, t.Observe(1, true, 2, true, Vector2.Zero, 600, Need, Reach, out _), "the new one starts its own stretch");

            bool any = false;
            for (long tick = 1; tick <= 2000; tick += 15) any |= t.Observe(2, true, 1, false, Vector2.Zero, tick, Need, Reach, out _) == StuckStep.BecameStuck;
            c.That(!any, "never stuck on an unloaded zone");
            c.Equal(0, t.StuckCount, "none stuck");
        }),
        ("stuck: many slots, the count follows", c =>
        {
            var t = new StuckTracker();
            for (long tick = 1; tick <= 400; tick += 15)
                for (int slot = 0; slot < 500; slot++)
                    t.Observe(slot, true, 1, true, slot % 2 == 0 ? Vector2.Zero : new Vector2(tick * 3f, 0), tick, Need, Reach, out _);
            c.Equal(250, t.StuckCount, "the 250 standing walkers");
            t.Clear();
            c.Equal(0, t.StuckCount, "cleared");
        }),
    ];
}
