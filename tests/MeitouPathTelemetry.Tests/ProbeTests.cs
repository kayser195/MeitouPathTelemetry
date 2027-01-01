using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using MeitouPathTelemetry.Core;
using MeitouPathTelemetry.Probes;

namespace MeitouPathTelemetry.Tests;

/// <summary>
/// Targets for the probe guard: a missing method, a tiny one the JIT may inline, a tiny one marked NoInlining, and a large one.
/// </summary>
static class Targets
{
    public static int Tiny(int x) => x + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int TinyKept(int x) => x + 1;

    public static int Fired;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Large(int x)
    {
        int s = 0;
        for (int i = 0; i < x; i++) s += i * i % 7 + (i ^ x) + (i << 2) - (i >> 1) + i % 3 + i % 5 + i % 11 + i % 13 + i % 17 + i % 19 + i % 23;
        for (int i = 0; i < x; i++) s -= i * 3 % 5 + (i | x) + i % 29 + i % 31 + i % 37 + i % 41 + i % 43 + i % 47;
        return s;
    }

    public static void Postfix() => Fired++;
}

/// <summary>
/// The probe guard (missing, inlinable, faults) and the real probes on the game's own methods of the version the tests are built against.
/// </summary>
static class ProbeTests
{
    static readonly Assembly Self = typeof(Targets).Assembly;
    const string T = "MeitouPathTelemetry.Tests.Targets";

    public static readonly (string Name, Action<Checks> Run)[] All =
    [
        ("probe guard: a missing type or method is left out, not patched", c =>
        {
            var noType = new Probe("x", "No.Such.Type", "M", []);
            c.That(noType.Resolve(Self) is null && noType.State == ProbeState.Missing, "missing type", noType.State.ToString());
            var noMethod = new Probe("x", T, "Nothing", ["Int32"]);
            c.That(noMethod.Resolve(Self) is null && noMethod.State == ProbeState.Missing, "missing method");
            var wrongParams = new Probe("x", T, "Large", ["String"]);
            c.That(wrongParams.Resolve(Self) is null && wrongParams.State == ProbeState.Missing, "other parameters count as missing");
            c.That(!noMethod.On, "left-out probe is off");
        }),
        ("probe guard: a method the JIT may inline is left out; NoInlining or large is kept", c =>
        {
            var tiny = new Probe("x", T, "Tiny", ["Int32"]);
            c.That(tiny.Resolve(Self) is null && tiny.State == ProbeState.Inlinable, "tiny inlinable", tiny.State + " " + tiny.Detail);
            c.That(new Probe("x", T, "TinyKept", ["Int32"]).Resolve(Self) is not null, "NoInlining kept");
            c.That(new Probe("x", T, "Large", ["Int32"]).Resolve(Self) is not null, "large kept");
        }),
        ("probe guard: patching runs the postfix and leaves the result alone", c =>
        {
            var probe = new Probe("x", T, "Large", ["Int32"]);
            var target = probe.Resolve(Self)!;
            int before = Targets.Large(50);
            probe.Patch(new Harmony("tests.guard"), target, null, typeof(Targets).GetMethod(nameof(Targets.Postfix)), null);
            c.Equal(ProbeState.Active, probe.State, "active");
            int fired = Targets.Fired;
            c.Equal(before, Targets.Large(50), "same result");
            c.Equal(fired + 1, Targets.Fired, "postfix ran");
        }),
        ("probe guard: faults are counted; the probe switches off at the limit", c =>
        {
            var probe = new Probe("x", T, "Large", ["Int32"]) { On = true };
            for (int i = 1; i < Probe.FaultLimit; i++) probe.Fault(new InvalidOperationException("test"));
            c.That(probe.On, "still on below the limit");
            probe.Fault(new InvalidOperationException("test"));
            c.That(!probe.On && probe.State == ProbeState.Faulted, "off at the limit", probe.State.ToString());
            c.Equal((long)Probe.FaultLimit, probe.Faults, "faults counted");
        }),
        ("probe: an alternative target is taken when the first may be inlined; an optional probe with no target is 'not in this version'", c =>
        {
            var p = new Probe("alt", T, "Tiny", ["Int32"]) { Alternatives = [(T, "Large", ["Int32"], "later")], Versions = "earlier" };
            c.That(p.Resolve(Self) is not null, "the alternative resolves", p.Detail);
            c.Equal("Large", p.MethodName, "the alternative used");
            c.Equal("later", p.UsedVersions, "its versions");
            c.That(p.Tried.Count == 1 && p.Tried[0].Contains("may be inlined"), "the first, not taken, with why", string.Join("; ", p.Tried));
            var o = new Probe("opt", T, "NoSuchMethod", ["Int32"]) { Optional = true, Versions = "0.38.1" };
            c.That(o.Resolve(Self) is null && o.State == ProbeState.NotInVersion, "optional: not in this version", o.State.ToString());
            var n = new Probe("req", T, "NoSuchMethod", ["Int32"]) { Alternatives = [(T, "Tiny", ["Int32"], "x")] };
            c.That(n.Resolve(Self) is null && n.State == ProbeState.Inlinable && n.Detail.Contains("no method")
                && n.Detail.Contains("may be inlined"), "none usable: every reason given", n.Detail);
        }),
        ("real probes: every target exists in this MeitouClient, is too large to inline, and patches", c =>
        {
            var log = new List<string>();
            ProbeSet.Install(new Harmony("tests.real"), log.Add);
            string game = typeof(NavQuery).Assembly.GetName().Version!.ToString(3);
            foreach (var p in ProbeSet.All)
            {
                c.Equal(ProbeState.Active, p.State, $"{p.Name} ({p.Target}) {p.Detail}");
                c.That(p.Il > Probe.InlineLimit && p.Detail == $"IL {p.Il} bytes", $"{p.Name} IL over {Probe.InlineLimit}", p.Detail);
            }
            c.That(log.Any(l => l.Contains($"probes: {ProbeSet.All.Length} of {ProbeSet.All.Length} active")), "logged all active", string.Join(" | ", log));
            c.That(ProbeSet.RequestsNotMeasured is null && !log.Any(l => l.Contains("not measured")), "path requests measured");
            c.That(SquadReader.Why is null && !log.Any(l => l.Contains("squad routes")), "squad routes can be read", SquadReader.Why);
            var can = typeof(BlockReader).GetField("s_canCut", BindingFlags.NonPublic | BindingFlags.Static)!;
            c.That(can.GetValue(null) is not null, "the game's CanCut found for the block details");
            c.That(ProbeSet.Checked(game) == (game == "0.61.0"), $"{game}: checked versions known");
            c.That(ProbeSet.Checked("0.61.0+9283aa4") && !ProbeSet.Checked("0.60.0"), "a build suffix ignored, unchecked versions named");
            var table = Report.ProbeTable(game);
            c.That(table[1].Contains(ProbeSet.Checked(game) ? "checked on" : "not checked"), "the table says whether the version was checked", table[1]);
            c.That(table.Count >= ProbeSet.All.Length + 2 && table.Any(l => l.Contains("find-path") && l.Contains(ProbeSet.FindPath.Il.ToString())),
                "probe table with IL sizes", string.Join(" | ", table));
        }),
        ("real probes: FindPath returns the same with the probes as without, and is counted", c =>
        {
            // Installed by the test before; a fresh walkability over flat ground with no navmesh answers through its fallback.
            var walk = new NavmeshWalkability((_, _) => 0f);
            var from = new Vector3(100, 0, 100);
            var to = new Vector3(400, 0, 300);
            Telemetry.On = false;
            var off = walk.FindPath(from, to, NavAgent.Human);
            Telemetry.Session.Reset();
            Telemetry.On = true;
            var on = walk.FindPath(from, to, NavAgent.Human);
            c.That(off.Points.SequenceEqual(on.Points) && off.Found == on.Found && off.Exact == on.Exact, "same answer");
            c.Equal(1L, Telemetry.Session.Paths, "counted once");
            c.Equal(1L, Telemetry.Session.ByReach[(int)Reach.Short].Count, "as short");
        }),
        ("squad routes: a request's kind is read from its squad route's plan", c =>
        {
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var property = typeof(PathRequest).GetProperty("Squad", any)!;
            var route = property.PropertyType;
            (RouteKind, bool) Of(string? plan, string? flag)
            {
                object squad = RuntimeHelpers.GetUninitializedObject(route);
                if (plan is not null)
                {
                    var type = route.Assembly.GetType("Meitou.Simulation.Movement.GroupTravel." + plan)!;
                    object p = RuntimeHelpers.GetUninitializedObject(type);
                    if (flag is not null) type.GetField(flag, any)!.SetValue(p, true);
                    route.GetField("<Plan>k__BackingField", any)!.SetValue(squad, p);
                }
                object request = default(PathRequest);
                typeof(PathRequest).GetField("<Squad>k__BackingField", any)!.SetValue(request, squad);
                return SquadReader.Read((PathRequest)request);
            }
            c.Equal((RouteKind.Alone, false), SquadReader.Read(default), "no squad route");
            c.Equal((RouteKind.Shared, false), Of(null, null), "no plan");
            c.Equal((RouteKind.Leader, false), Of("LeadPlan", null), "a leader");
            c.Equal((RouteKind.Leader, true), Of("LeadPlan", "Alone"), "a leader by itself");
            c.Equal((RouteKind.Other, false), Of("ShortcutPlan", null), "another plan");
            c.Equal((RouteKind.Follower, false), Of("FollowPlan", null), "a follower");
            c.Equal((RouteKind.Follower, true), Of("FollowPlan", "Own"), "a follower on its own way");
            c.Equal((RouteKind.Follower, true), Of("FollowPlan", "Alone"), "a follower by itself");
        }),
        ("other mods: another mod's patch on navigation code is listed with its owner, this mod's own and patches elsewhere are not", c =>
        {
            c.That(OtherMods.Read(out string? why) is { Count: 0 }, "only this mod's own so far", why);
            var other = new Harmony("someone.else");
            var target = typeof(NavQuery).GetMethod("RunSearch", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
            var postfix = new HarmonyMethod(typeof(Targets).GetMethod(nameof(Targets.Postfix)));
            other.Patch(target, postfix: postfix);
            other.Patch(typeof(Targets).GetMethod(nameof(Targets.TinyKept)), postfix: postfix);
            var found = OtherMods.Read(out _)!;
            c.That(found.Count == 1 && found[0].Owner == "someone.else" && found[0].Kinds == "postfix" && found[0].Method.StartsWith("NavQuery.RunSearch("),
                "the one patch", string.Join("; ", found));
            string text = Report.Text(new Session(), new Report.Context("0.61.0", "0.5.0", (0, 0, 0), "test"));
            c.That(text.Contains("Other mods patch the game's pathfinding: someone.else (1 methods)") && text.Contains("  someone.else:"), "in the report");
            other.UnpatchAll("someone.else");
            c.That(OtherMods.Read(out _) is { Count: 0 }, "gone again");
        }),
        ("real probes: a patch body that meets bad input catches it and counts a fault", c =>
        {
            var postfix = typeof(ProbeSet).GetMethod("BlockedPostfix", BindingFlags.NonPublic | BindingFlags.Static)!;
            long faults = ProbeSet.Blocked.Faults;
            Telemetry.On = true;
            bool threw = false;
            try
            {
                postfix.Invoke(null, [null, new CharacterHot(), null]);
            }
            catch
            {
                threw = true;
            }
            c.That(!threw, "nothing thrown");
            c.Equal(faults + 1, ProbeSet.Blocked.Faults, "one fault counted");
            c.That(ProbeSet.Blocked.On, "still on after one fault");
        }),
    ];
}
