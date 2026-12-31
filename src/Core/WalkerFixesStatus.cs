using System.Collections;
using System.Globalization;
using System.Reflection;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// MeitouPathfinding's walker fixes (1.3.1 and later) as this mod sees them: <c>MeitouPathfinding.Engine.Walkers.Snapshot()</c> read by
/// reflection from the loaded assembly, with no reference to it. Every name it returns is kept, in its order, so a later MeitouPathfinding
/// that adds a counter shows it without a change here. Read-only, off the hot path (the first frame, every 5 game minutes, each report), and
/// never throws: no assembly reads "not installed"; no <c>Walkers</c> type or no <c>Snapshot</c> method (MeitouPathfinding 1.2.x, 1.3.0)
/// "not available"; anything else "unreadable".
/// </summary>
static class WalkerFixesStatus
{
    public const string AssemblyName = "MeitouPathfinding.Engine", TypeName = "MeitouPathfinding.Engine.Walkers", MethodName = "Snapshot";

    /// <summary>The fixes MeitouPathfinding 1.3.1 has, by the prefix of their names, and how the report calls them. A prefix not here is shown
    /// under its own name.</summary>
    static readonly (string Prefix, string Label)[] KnownFixes =
        [("backoff", "back-off"), ("recover", "off-mesh recovery"), ("longsteps", "long steps in pieces"), ("floorband", "wall floor band")];

    /// <summary>Prefixes that are not a fix: whether each fix could be patched, whether the world uses it, the walkers system.</summary>
    static readonly string[] NotFixes = ["installed", "world", "system"];

    /// <summary>What was read at <see cref="GameMinute"/>: <see cref="Kind"/> is "available", "not installed", "not available" or "unreadable" (with
    /// <see cref="Why"/>); <see cref="Values"/> every name and number <c>Snapshot()</c> returned, in its order.</summary>
    public sealed record Snapshot(string Kind, IReadOnlyList<(string Name, double Value)> Values, string? Why = null, long GameMinute = 0)
    {
        public bool Available => Kind == "available";

        public double? this[string name]
        {
            get
            {
                foreach (var (n, v) in Values)
                    if (n == name) return v;
                return null;
            }
        }

        public Snapshot At(long minute) => this with { GameMinute = minute };
    }

    public static Snapshot NotRead => new("not read", []);

    static long s_faults;

    /// <summary>Reads that failed (an exception, or a Snapshot() of another shape) since the game started: the reader's own faults.</summary>
    public static long Faults => Interlocked.Read(ref s_faults);

    /// <summary>Counts one fault of the reader (also the frame's own code round it).</summary>
    public static void Fault() => Interlocked.Increment(ref s_faults);

    static Snapshot Unreadable(string why)
    {
        Fault();
        return new("unreadable", [], why);
    }

    /// <summary>The walker fixes in the process now.</summary>
    public static Snapshot Read() => Read(AppDomain.CurrentDomain.GetAssemblies());

    /// <summary>The walker fixes from the first <see cref="AssemblyName"/> among <paramref name="assemblies"/> (the tests give their own).</summary>
    internal static Snapshot Read(IEnumerable<Assembly> assemblies)
    {
        try
        {
            var asm = assemblies.FirstOrDefault(a => a.GetName().Name == AssemblyName);
            return asm is null ? new("not installed", []) : Read(asm.GetType(TypeName));
        }
        catch (Exception e)
        {
            return Unreadable(e.GetType().Name);
        }
    }

    /// <summary>The walker fixes read from <paramref name="type"/> (the Walkers class, or a stand-in in the tests).</summary>
    internal static Snapshot Read(Type? type)
    {
        try
        {
            if (type is null) return new("not available", [], "no " + TypeName + " (MeitouPathfinding before 1.3.0)");
            var method = type.GetMethod(MethodName, BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
            if (method is null) return new("not available", [], "no Walkers.Snapshot() (MeitouPathfinding 1.3.0)");
            if (method.Invoke(null, null) is not IEnumerable entries) return Unreadable("Snapshot() returned no list");

            var values = new List<(string, double)>();
            foreach (object? entry in entries)
            {
                if (entry is null) continue;
                var t = entry.GetType();
                if (t.GetProperty("Key")?.GetValue(entry) is not string name || t.GetProperty("Value")?.GetValue(entry) is not { } value) continue;
                if (Number(value) is { } number) values.Add((name, number));
            }
            return new("available", values);
        }
        catch (Exception e)
        {
            return Unreadable((e is TargetInvocationException { InnerException: { } inner } ? inner : e).GetType().Name);
        }
    }

    static double? Number(object value) => value switch
    {
        long l => l,
        int i => i,
        double d => d,
        float f => f,
        bool b => b ? 1 : 0,
        IConvertible c => TryConvert(c),
        _ => null,
    };

    static double? TryConvert(IConvertible c)
    {
        try
        {
            return c.ToDouble(CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    static string Num(double v) => v == Math.Floor(v) && Math.Abs(v) < 1e15 ? ((long)v).ToString("N0", CultureInfo.InvariantCulture)
        : v.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Whether the walkers system has run in a world (told ready, and its inputs ran).</summary>
    static bool Running(Snapshot s) => s["system.worldsReady"] is > 0 && s["system.lastTick"] is >= 0;

    /// <summary>The fixes' prefixes in the snapshot, the known ones first in their order, then any other (a later fix).</summary>
    public static List<(string Prefix, string Label)> Fixes(Snapshot s)
    {
        var list = KnownFixes.Where(f => s.Values.Any(v => v.Name.StartsWith(f.Prefix + ".", StringComparison.Ordinal))).ToList();
        foreach (var (name, _) in s.Values)
        {
            int dot = name.IndexOf('.');
            if (dot <= 0) continue;
            string prefix = name[..dot];
            if (NotFixes.Contains(prefix) || list.Any(f => f.Prefix == prefix)) continue;
            list.Add((prefix, prefix));
        }
        return list;
    }

    /// <summary>A fix's counters (the part of each name after its prefix), in the snapshot's order.</summary>
    public static List<(string Counter, double Value)> CountersOf(Snapshot s, string prefix) =>
        [.. s.Values.Where(v => v.Name.StartsWith(prefix + ".", StringComparison.Ordinal)).Select(v => (v.Name[(prefix.Length + 1)..], v.Value))];

    /// <summary>
    /// A fix's state as the world uses it: "on", "off in the world", "not in the world yet" (no host's switches applied since the world was
    /// ready) or "not on this game version" (its patch could not be installed). Whether an "off" is the player's switch or a host's cannot be
    /// told from the snapshot (it holds what the world uses, not the local settings).
    /// </summary>
    public static string State(Snapshot s, string prefix)
    {
        if (!Running(s)) return "not running yet (no world)";
        if (s[$"installed.{prefix}"] is 0) return "not on this game version";
        if (s["system.commandsApplied"] is not > 0 || s["system.appliedTick"] is < 0) return "not in the world yet (waiting for the host's switches)";
        return s[$"world.{prefix}"] switch
        {
            1 => "on",
            0 => "off in the world (switched off here, or by the host)",
            _ => "state not given",
        };
    }

    /// <summary>The system line: running and at which tick, the host's switches applied, and how many fixes the world uses (or why not).</summary>
    public static string SystemLine(Snapshot s)
    {
        if (!Running(s)) return "walkers system not running yet (no world)";
        var fixes = Fixes(s);
        int uses = fixes.Count(f => s[$"world.{f.Prefix}"] is 1), missing = fixes.Count(f => s[$"installed.{f.Prefix}"] is 0);
        string world = s["system.commandsApplied"] is > 0 && s["system.appliedTick"] is >= 0
            ? $"world uses {uses} of {fixes.Count} fixes" + (uses < fixes.Count ? $" ({Why(s, fixes, missing)})" : "")
            : "the world has not received the host's switches yet";
        return $"walkers system running at world tick {Num(s["system.lastTick"] ?? 0)}; {Num(s["system.worldsReady"] ?? 0)} world(s) ready, "
            + $"host's switches applied {Num(s["system.commandsApplied"] ?? 0)} time(s), last at tick {Num(s["system.appliedTick"] ?? 0)}; {world}";
    }

    static string Why(Snapshot s, List<(string Prefix, string Label)> fixes, int missing)
    {
        var off = fixes.Where(f => s[$"world.{f.Prefix}"] is not 1).Select(f => f.Label + (s[$"installed.{f.Prefix}"] is 0
            ? " not on this game version" : " off")).ToList();
        return string.Join(", ", off);
    }

    /// <summary>
    /// The one-line form (the Summary and the section's start and now): "Walker fixes: running (tick N), world uses 4 of 4; back-off acted N,
    /// ...; faults F", or why there is nothing to show.
    /// </summary>
    public static string Line(Snapshot s)
    {
        switch (s.Kind)
        {
            case "available":
                break;
            case "not installed":
                return "Walker fixes: not installed (no MeitouPathfinding.Engine loaded)";
            case "not available":
                return $"Walker fixes: not available in this version ({s.Why}; MeitouPathfinding 1.3.1 or later shows them)";
            case "not read":
                return "Walker fixes: not read yet";
            default:
                return $"Walker fixes: unreadable ({s.Why})";
        }
        if (!Running(s)) return "Walker fixes: not running yet (no world)" + Acted(s);

        var fixes = Fixes(s);
        string uses = s["system.commandsApplied"] is > 0 ? $"world uses {fixes.Count(f => s[$"world.{f.Prefix}"] is 1)} of {fixes.Count}"
            : "host's switches not applied yet";
        return $"Walker fixes: running (tick {Num(s["system.lastTick"] ?? 0)}), {uses}" + Acted(s);
    }

    static string Acted(Snapshot s)
    {
        var parts = Fixes(s).Select(f => $"{f.Label} {Num(s[$"{f.Prefix}.acted"] ?? 0)}").ToList();
        return parts.Count == 0 ? "" : $"; acted: {string.Join(", ", parts)}; faults {Num(s["faults"] ?? 0)}";
    }

    /// <summary>The section's lines per fix: state, acted, every other counter, faults; then every name not shown yet.</summary>
    public static List<string> FixLines(Snapshot s)
    {
        var lines = new List<string>();
        if (!s.Available) return lines;
        lines.Add(SystemLine(s));
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (prefix, label) in Fixes(s))
        {
            var counters = CountersOf(s, prefix);
            foreach (var (c, _) in counters) shown.Add(prefix + "." + c);
            string acted = counters.FirstOrDefault(c => c.Counter == "acted") is { Counter: not null } a ? $"acted {Num(a.Value)}" : "acted -";
            string others = string.Join(", ", counters.Where(c => c.Counter is not "acted" and not "faults").Select(c => $"{c.Counter} {Num(c.Value)}"));
            string faults = counters.FirstOrDefault(c => c.Counter == "faults") is { Counter: not null } f ? $"faults {Num(f.Value)}" : "faults -";
            lines.Add($"{label}: {State(s, prefix)}; {acted}{(others.Length > 0 ? "; " + others : "")}; {faults}");
        }
        var rest = s.Values.Where(v => !shown.Contains(v.Name)).Select(v => $"{v.Name} {Num(v.Value)}").ToList();
        if (rest.Count > 0) lines.Add("every other number: " + string.Join(", ", rest));
        return lines;
    }

    /// <summary>
    /// A table per fix of what each counter added between snapshots (<paramref name="snapshots"/>: at session start, every 5 game minutes, and
    /// <paramref name="now"/> last), so the report shows when each fix acted. Empty when none of them could be read.
    /// </summary>
    public static List<string> Tables(IReadOnlyList<Snapshot> snapshots, Snapshot now)
    {
        var lines = new List<string>();
        var all = snapshots.Where(x => x.Available).ToList();
        if (now.Available && (all.Count == 0 || all[^1].GameMinute != now.GameMinute || all[^1].Values.SequenceEqual(now.Values) is false))
            all.Add(now);
        if (all.Count < 2) return lines;

        foreach (var (prefix, label) in Fixes(all[^1]))
        {
            var names = CountersOf(all[^1], prefix).Select(c => c.Counter).ToList();
            if (names.Count == 0) continue;
            lines.Add($"{label} (added in each stretch of game time; minutes from the session's start):");
            var header = new List<string> { "game minutes" };
            header.AddRange(names);
            var rows = new List<List<string>> { header };
            for (int i = 1; i < all.Count; i++)
            {
                var row = new List<string> { $"{all[i - 1].GameMinute}-{all[i].GameMinute}" };
                foreach (string n in names)
                {
                    double? before = all[i - 1][$"{prefix}.{n}"], after = all[i][$"{prefix}.{n}"];
                    row.Add(after is { } x ? Num(x - (before ?? 0)) : "-");
                }
                rows.Add(row);
            }
            var widths = Enumerable.Range(0, header.Count).Select(c => rows.Max(r => r[c].Length)).ToArray();
            foreach (var r in rows) lines.Add("  " + string.Join("  ", r.Select((cell, c) => c == 0 ? cell.PadRight(widths[c]) : cell.PadLeft(widths[c]))));
        }
        return lines;
    }
}
