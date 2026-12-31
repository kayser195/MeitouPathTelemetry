using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Tests
{
    /// <summary>
    /// The engine-guards reader: the real MeitouPathfinding.Engine when its build is found next to this project, stand-ins of the same shape, a
    /// missing assembly and shapes that differ (never a throw).
    /// </summary>
    static class GuardsTests
    {
        public static readonly (string Name, Action<Checks> Run)[] All =
        [
            ("guards: a stand-in of EngineGuards' shape reads as the line", c =>
            {
                var g = EngineGuardsStatus.Read(typeof(Fakes.Good.EngineGuards));
                c.Equal("installed", g.Kind, "installed");
                c.Equal("Engine guards: skip active, memo off; skipped 3 (300003 polygons est., 3 at the limit), memo hits 4, re-runs 1, labels not ready 7, "
                    + "faults 0", EngineGuardsStatus.Line(g), "line");
            }),
            ("guards: another shape reads 'unreadable', never throws", c =>
            {
                c.Equal("unreadable", EngineGuardsStatus.Read(typeof(Fakes.NoCounters.EngineGuards)).Kind, "no Counters");
                var refused = EngineGuardsStatus.Read(typeof(Fakes.Refused.EngineGuards));
                c.Equal("Engine guards: skip refused (NavQuery.FindPath(...) IL size 48, expected 136), memo refused; skipped 0 (0 polygons est., 0 at the "
                    + "limit), memo hits 0, re-runs 0, labels not ready 0, faults 0", EngineGuardsStatus.Line(refused),
                    "a refused guard's reason, shown once when both share it");
                c.That(!EngineGuardsStatus.Line(refused).Contains("expected 136), memo refused (NavQuery"), "the shared reason not repeated",
                    EngineGuardsStatus.Line(refused));
                c.Equal("unreadable", EngineGuardsStatus.Read(typeof(Fakes.WrongCounter.EngineGuards)).Kind, "a counter of another type");
                c.Equal("unreadable", EngineGuardsStatus.Read(typeof(Fakes.Throws.EngineGuards)).Kind, "a getter that throws");
                c.Equal("unreadable", EngineGuardsStatus.Read(null).Kind, "no type");
                c.That(EngineGuardsStatus.Line(EngineGuardsStatus.Read(null)).StartsWith("Engine guards: unreadable"), "unreadable line");
            }),
            ("guards: with no MeitouPathfinding.Engine loaded, 'not installed'", c =>
            {
                bool loaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == EngineGuardsStatus.AssemblyName);
                if (loaded) return;
                c.Equal("not installed", EngineGuardsStatus.Read().Kind, "not installed");
                c.Equal("Engine guards: not installed", EngineGuardsStatus.Line(EngineGuardsStatus.Read()), "line");
            }),
            ("guards: the real MeitouPathfinding.Engine (its Release build, when present) reads as installed", c =>
            {
                string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../MeitouPathfinding/bin/Release/MeitouPathfinding/"
                    + "MeitouPathfinding.Engine.dll"));
                if (!File.Exists(dll))
                {
                    Console.WriteLine($"  (MeitouPathfinding.Engine not found at {dll}: real-assembly check skipped)");
                    return;
                }
                System.Reflection.Assembly.LoadFrom(dll);
                var g = EngineGuardsStatus.Read();
                c.Equal("installed", g.Kind, $"installed ({g.Why})");
                c.Equal("off", g.Skip, "skip off before Install");
                c.That(EngineGuardsStatus.Line(g).StartsWith("Engine guards: skip off, memo off; skipped 0"), "line", EngineGuardsStatus.Line(g));
                var more = EngineGuardsStatus.MoreLines(g);
                foreach (string line in more) Console.WriteLine("    real guards: " + line);
                c.Equal(5, g.Groups.Count, "five groups, each read, not built yet or 'not available in this version'");
                c.Equal(EngineGuardsStatus.NotBuilt, g.Groups.First(x => x.Group == "memo clears in all").Values, "1.2.x before Install: the memo exists, not built");
                c.Equal(EngineGuardsStatus.NotBuilt, g.Groups.First(x => x.Group == "label world joins").Values, "1.2.x before Install: the label store, not built");
                c.That(g.Groups.First(x => x.Group == "fall-through reasons").Values?.Contains("counters.KeptSameRegion 0") == true, "1.2.x: fall-through counters read");
            }),
        ];
    }
}

namespace MeitouPathTelemetry.Tests.Fakes
{
    enum GuardState { Off, Active, Refused, Faulted }

    readonly record struct Counters(long Skipped, long SkippedPolygons, long SkippedAtLimit, long NotReady, long Materialized, long MemoHits, long Faults);

    namespace Good
    {
        static class EngineGuards
        {
            public static Counters Counters => new(3, 300003, 3, 7, 1, 4, 0);
            public static (GuardState State, string? Why) Guard => (GuardState.Active, null);
            public static (GuardState State, string? Why) Remember => (GuardState.Off, null);
        }
    }

    namespace Refused
    {
        static class EngineGuards
        {
            public static Counters Counters => new(0, 0, 0, 0, 0, 0, 0);
            public static (GuardState State, string? Why) Guard => (GuardState.Refused, "NavQuery.FindPath(...) IL size 48, expected 136");
            public static (GuardState State, string? Why) Remember => (GuardState.Refused, "NavQuery.FindPath(...) IL size 48, expected 136");
        }
    }

    namespace NoCounters
    {
        static class EngineGuards
        {
            public static (GuardState State, string? Why) Guard => (GuardState.Active, null);
            public static (GuardState State, string? Why) Remember => (GuardState.Active, null);
        }
    }

    namespace WrongCounter
    {
        readonly record struct Other(int Skipped);

        static class EngineGuards
        {
            public static Other Counters => new(1);
            public static (GuardState State, string? Why) Guard => (GuardState.Active, null);
            public static (GuardState State, string? Why) Remember => (GuardState.Active, null);
        }
    }

    namespace Throws
    {
        static class EngineGuards
        {
            public static Counters Counters => throw new InvalidOperationException("test");
            public static (GuardState State, string? Why) Guard => (GuardState.Active, null);
            public static (GuardState State, string? Why) Remember => (GuardState.Active, null);
        }
    }
}
