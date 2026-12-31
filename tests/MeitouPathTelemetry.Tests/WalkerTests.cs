using System.Reflection;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Tests
{
    /// <summary>
    /// The walker-fix reader (0.4.2): MeitouPathfinding absent, an older MeitouPathfinding without Walkers.Snapshot() (1.3.0) or without Walkers
    /// (1.2.x), stand-ins that throw or return something else, a later one with a new fix and counter, the snapshots table, and the real
    /// MeitouPathfinding 1.3.1 Release build when it is found next to this project.
    /// </summary>
    static class WalkerTests
    {
        static WalkerFixesStatus.Snapshot Running(long tick, long backoff, long held, long cursor = 0, long longSteps = 0) => new("available",
        [
            ("installed.backoff", 1), ("installed.recover", 1), ("installed.longsteps", 1), ("installed.floorband", 1),
            ("world.backoff", 1), ("world.recover", 1), ("world.longsteps", 1), ("world.floorband", 1),
            ("system.worldsReady", 1), ("system.commandsApplied", 1), ("system.appliedTick", 1), ("system.lastTick", tick),
            ("backoff.acted", backoff), ("backoff.provisional", 3), ("backoff.asksHeld", held), ("backoff.runsEnded", 2), ("backoff.faults", 0),
            ("recover.acted", cursor), ("recover.recovered", 0), ("recover.cursorBacks", cursor), ("recover.faults", 0),
            ("longsteps.acted", longSteps), ("longsteps.faults", 0), ("floorband.acted", 5), ("floorband.faults", 0), ("faults", 0),
        ]);

        public static readonly (string Name, Action<Checks> Run)[] All =
        [
            ("walkers: MeitouPathfinding absent reads 'not installed'", c =>
            {
                var none = WalkerFixesStatus.Read(Array.Empty<Assembly>());
                c.Equal("not installed", none.Kind, "not installed");
                c.Equal("Walker fixes: not installed (no MeitouPathfinding.Engine loaded)", WalkerFixesStatus.Line(none), "line");
                c.Equal(0, WalkerFixesStatus.FixLines(none).Count, "no fix lines");
                c.Equal("not installed", WalkerFixesStatus.Read([typeof(WalkerTests).Assembly]).Kind, "other assemblies only");
            }),
            ("walkers: an older MeitouPathfinding reads 'not available in this version', never throws", c =>
            {
                var v130 = WalkerFixesStatus.Read(typeof(Fakes.Walkers130.Walkers));
                c.Equal("not available", v130.Kind, "1.3.0: Walkers without Snapshot()");
                c.That(WalkerFixesStatus.Line(v130).StartsWith("Walker fixes: not available in this version (no Walkers.Snapshot() (MeitouPathfinding 1.3.0)"),
                    "line", WalkerFixesStatus.Line(v130));
                var v12 = WalkerFixesStatus.Read((Type?)null);
                c.Equal("not available", v12.Kind, "1.2.x: no Walkers type");
                c.Equal("unreadable", WalkerFixesStatus.Read(typeof(Fakes.WalkersThrow.Walkers)).Kind, "a Snapshot() that throws");
                c.Equal("unreadable", WalkerFixesStatus.Read(typeof(Fakes.WalkersOdd.Walkers)).Kind, "a Snapshot() that returns no list");
                c.Equal("Walker fixes: unreadable (InvalidOperationException)", WalkerFixesStatus.Line(WalkerFixesStatus.Read(typeof(Fakes.WalkersThrow.Walkers))),
                    "the thrown exception named, not the reflection wrapper");
            }),
            ("walkers: no world yet reads 'not running yet'", c =>
            {
                var s = WalkerFixesStatus.Read(typeof(Fakes.WalkersIdle.Walkers));
                c.Equal("available", s.Kind, "available");
                c.That(WalkerFixesStatus.Line(s).StartsWith("Walker fixes: not running yet (no world)"), "line", WalkerFixesStatus.Line(s));
                c.Equal("walkers system not running yet (no world)", WalkerFixesStatus.FixLines(s)[0], "system line");
                c.That(WalkerFixesStatus.FixLines(s)[1].StartsWith("back-off: not running yet (no world); acted 0"), "fix line", WalkerFixesStatus.FixLines(s)[1]);
            }),
            ("walkers: a running world, every counter shown, a later fix and counter too", c =>
            {
                var s = WalkerFixesStatus.Read(typeof(Fakes.WalkersLater.Walkers));
                c.Equal("available", s.Kind, "available");
                c.Equal("Walker fixes: running (tick 15,641), world uses 4 of 5; acted: back-off 97, off-mesh recovery 8, long steps in pieces 41,085, "
                    + "wall floor band 15,238, ladders 2; faults 0", WalkerFixesStatus.Line(s), "line");
                var lines = WalkerFixesStatus.FixLines(s);
                c.That(lines[0].Contains("world uses 4 of 5 fixes (ladders off)"), "system line says why not 5 of 5", lines[0]);
                c.Equal("back-off: on; acted 97; provisional 3, asksHeld 485, runsEnded 12, newCounter 7; faults 0", lines[1], "back-off with a new counter");
                c.Equal("ladders: off in the world (switched off here, or by the host); acted 2; climbed 4; faults 1", lines[5], "a later fix under its own name");
                c.That(lines[^1].StartsWith("every other number: installed.backoff 1"), "the rest listed", lines[^1]);
                c.That(lines[^1].Contains("faults 0") && lines[^1].Contains("system.worldsReady 1"), "every name shown somewhere", lines[^1]);
                var missing = WalkerFixesStatus.Read(typeof(Fakes.WalkersMissing.Walkers));
                c.That(WalkerFixesStatus.FixLines(missing)[1].StartsWith("back-off: not on this game version"), "a fix not patched on this version",
                    WalkerFixesStatus.FixLines(missing)[1]);
                c.That(WalkerFixesStatus.FixLines(missing)[0].Contains("world uses 3 of 4 fixes (back-off not on this game version)"), "and why",
                    WalkerFixesStatus.FixLines(missing)[0]);
                var waiting = WalkerFixesStatus.Read(typeof(Fakes.WalkersWaiting.Walkers));
                c.That(WalkerFixesStatus.FixLines(waiting)[1].StartsWith("back-off: not in the world yet"), "no host's switches yet",
                    WalkerFixesStatus.FixLines(waiting)[1]);
            }),
            ("walkers: the per-5-minute table shows when each fix acted", c =>
            {
                var snaps = new List<WalkerFixesStatus.Snapshot> { Running(1, 0, 0).At(0), Running(9000, 10, 50, 1).At(5), Running(18000, 10, 50, 1).At(10) };
                var t = WalkerFixesStatus.Tables(snaps, Running(20000, 25, 90, 3, 400).At(12));
                c.Equal("back-off (added in each stretch of game time; minutes from the session's start):", t[0], "title");
                c.That(t[1].Contains("game minutes") && t[1].Contains("acted") && t[1].Contains("provisional") && t[1].Contains("asksHeld"), "header", t[1]);
                c.That(System.Text.RegularExpressions.Regex.IsMatch(t[2], @"^  0-5\s+10\s+0\s+50\s+0\s+0$"), "0-5: 10 waits, 50 held", t[2]);
                c.That(System.Text.RegularExpressions.Regex.IsMatch(t[3], @"^  5-10\s+0\s+0\s+0\s+0\s+0$"), "5-10: nothing", t[3]);
                c.That(System.Text.RegularExpressions.Regex.IsMatch(t[4], @"^  10-12\s+15\s+0\s+40\s+0\s+0$"), "10-12 (now): 15 more", t[4]);
                c.That(t.Any(l => l.StartsWith("long steps in pieces", StringComparison.Ordinal)) && t.Count(l => l.EndsWith(":", StringComparison.Ordinal)) == 4,
                    "a table for each of the four fixes");
                c.Equal(0, WalkerFixesStatus.Tables([WalkerFixesStatus.Read(Array.Empty<Assembly>())], WalkerFixesStatus.NotRead).Count, "nothing to tabulate");
            }),
            ("walkers: the report has the section and the summary line", c =>
            {
                var session = new Session();
                session.AddWalkerSnapshot(Running(1, 0, 0).At(0));
                session.AddWalkerSnapshot(Running(9000, 10, 50).At(5));
                var context = new Report.Context("0.40.0", "0.4.2", (0, 0, 0), "test", null, Running(12000, 12, 60).At(7));
                string text = Report.Text(session, context);
                c.That(text.Contains("  Walker fixes: running (tick 12,000), world uses 4 of 4; acted: back-off 12"), "summary line");
                int guards = text.IndexOf("  Engine guards: ", StringComparison.Ordinal), walkers = text.IndexOf("  Walker fixes: running", StringComparison.Ordinal);
                c.That(guards >= 0 && walkers > guards && text[guards..walkers].Count(ch => ch == '\n') == 1, "next to the engine guards line");
                c.That(text.Contains("== Walker fixes (MeitouPathfinding, read by reflection; counters since the game started)"), "the section");
                c.That(text.Contains("  at session start: Walker fixes: running (tick 1)"), "at session start");
                c.That(text.Contains("    back-off: on; acted 12; provisional 3, asksHeld 60"), "the fix line");
                c.That(text.Contains("  per 5 game minutes"), "the table");
                string json = Report.Json(session, context);
                using (var doc = System.Text.Json.JsonDocument.Parse(json))
                {
                    var wf = doc.RootElement.GetProperty("walkerFixes");
                    c.Equal(12, wf.GetProperty("now").GetProperty("values").GetProperty("backoff.acted").GetInt32(), "json: now's values");
                    c.Equal(2, wf.GetProperty("snapshots").GetArrayLength(), "json: the snapshots");
                    c.Equal(5, wf.GetProperty("snapshots")[1].GetProperty("gameMinute").GetInt32(), "json: a snapshot's game minute");
                    c.That(wf.TryGetProperty("readerFaults", out _), "json: reader faults");
                }
                var empty = Report.Text(new Session(), new Report.Context("0.40.0", "0.4.2", (0, 0, 0), "test"));
                c.That(empty.Contains("  Walker fixes: not read yet") && empty.Contains("  at session start: Walker fixes: not read yet"), "nothing read yet");
                for (int i = 0; i < Session.MaxWalkerSnapshots + 5; i++) session.AddWalkerSnapshot(Running(i, i, i).At(i));
                c.Equal(Session.MaxWalkerSnapshots, session.WalkerSnapshots.Count, "bounded");
            }),
            ("walkers: the real MeitouPathfinding 1.3.1 build (bin/Release, when present) reads its Snapshot()", c =>
            {
                string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../MeitouPathfinding/bin/Release/MeitouPathfinding/"
                    + "MeitouPathfinding.Engine.dll"));
                if (!File.Exists(dll))
                {
                    Console.WriteLine($"  (MeitouPathfinding.Engine not found at {dll}: real-assembly check skipped)");
                    return;
                }
                var asm = Assembly.LoadFrom(dll);
                var s = WalkerFixesStatus.Read();
                c.Equal("available", s.Kind, $"available ({s.Why}; MeitouPathfinding.Engine {asm.GetName().Version})");
                foreach (string name in new[] { "installed.backoff", "world.floorband", "system.worldsReady", "system.commandsApplied", "system.appliedTick",
                    "system.lastTick", "backoff.acted", "backoff.provisional", "backoff.asksHeld", "backoff.runsEnded", "backoff.faults", "recover.acted",
                    "recover.recovered", "recover.cursorBacks", "recover.faults", "longsteps.acted", "longsteps.faults", "floorband.acted",
                    "floorband.faults", "faults" })
                    c.That(s[name] is not null, $"the README's name '{name}' read");
                c.Equal("Walker fixes: not running yet (no world); acted: back-off 0, off-mesh recovery 0, long steps in pieces 0, wall floor band 0; "
                    + "faults 0", WalkerFixesStatus.Line(s), "not installed in a world: not running yet");
                foreach (string line in WalkerFixesStatus.FixLines(s)) Console.WriteLine("    real walkers: " + line);
            }),
        ];
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.Walkers130
{
    /// <summary>MeitouPathfinding 1.3.0's shape: counters, no Snapshot().</summary>
    public static class Walkers
    {
        public static long Counters => 0;
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.WalkersThrow
{
    public static class Walkers
    {
        public static IReadOnlyDictionary<string, long> Snapshot() => throw new InvalidOperationException("broken");
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.WalkersOdd
{
    public static class Walkers
    {
        public static int Snapshot() => 4;
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.WalkersIdle
{
    public static class Walkers
    {
        public static IReadOnlyDictionary<string, long> Snapshot() => new Dictionary<string, long>
        {
            ["installed.backoff"] = 1, ["world.backoff"] = 0, ["system.worldsReady"] = 0, ["system.commandsApplied"] = 0, ["system.appliedTick"] = -1,
            ["system.lastTick"] = -1, ["backoff.acted"] = 0, ["backoff.faults"] = 0, ["faults"] = 0,
        };
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.WalkersWaiting
{
    public static class Walkers
    {
        public static IReadOnlyDictionary<string, long> Snapshot() => new Dictionary<string, long>
        {
            ["installed.backoff"] = 1, ["world.backoff"] = 0, ["system.worldsReady"] = 1, ["system.commandsApplied"] = 0, ["system.appliedTick"] = -1,
            ["system.lastTick"] = 40, ["backoff.acted"] = 0, ["backoff.faults"] = 0, ["faults"] = 0,
        };
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.WalkersMissing
{
    public static class Walkers
    {
        public static IReadOnlyDictionary<string, long> Snapshot() => new Dictionary<string, long>
        {
            ["installed.backoff"] = 0, ["installed.recover"] = 1, ["installed.longsteps"] = 1, ["installed.floorband"] = 1,
            ["world.backoff"] = 0, ["world.recover"] = 1, ["world.longsteps"] = 1, ["world.floorband"] = 1,
            ["system.worldsReady"] = 1, ["system.commandsApplied"] = 1, ["system.appliedTick"] = 1, ["system.lastTick"] = 90,
            ["backoff.acted"] = 0, ["backoff.faults"] = 0, ["recover.acted"] = 0, ["recover.faults"] = 0, ["longsteps.acted"] = 0,
            ["longsteps.faults"] = 0, ["floorband.acted"] = 0, ["floorband.faults"] = 0, ["faults"] = 0,
        };
    }
}

namespace MeitouPathTelemetry.Tests.Fakes.WalkersLater
{
    /// <summary>A later MeitouPathfinding: a new counter on the back-off and a fifth fix, switched off.</summary>
    public static class Walkers
    {
        public static IReadOnlyDictionary<string, long> Snapshot() => new Dictionary<string, long>
        {
            ["installed.backoff"] = 1, ["installed.recover"] = 1, ["installed.longsteps"] = 1, ["installed.floorband"] = 1, ["installed.ladders"] = 1,
            ["world.backoff"] = 1, ["world.recover"] = 1, ["world.longsteps"] = 1, ["world.floorband"] = 1, ["world.ladders"] = 0,
            ["system.worldsReady"] = 1, ["system.commandsApplied"] = 2, ["system.appliedTick"] = 1, ["system.lastTick"] = 15641,
            ["backoff.acted"] = 97, ["backoff.provisional"] = 3, ["backoff.asksHeld"] = 485, ["backoff.runsEnded"] = 12, ["backoff.newCounter"] = 7,
            ["backoff.faults"] = 0, ["recover.acted"] = 8, ["recover.recovered"] = 0, ["recover.cursorBacks"] = 8, ["recover.faults"] = 0,
            ["longsteps.acted"] = 41085, ["longsteps.faults"] = 0, ["floorband.acted"] = 15238, ["floorband.faults"] = 0,
            ["ladders.acted"] = 2, ["ladders.climbed"] = 4, ["ladders.faults"] = 1, ["faults"] = 0,
        };
    }
}
