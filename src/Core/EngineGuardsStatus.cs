using System.Reflection;
using System.Runtime.CompilerServices;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// MeitouPathfinding's engine guards as this mod sees them: read by reflection from the loaded <c>MeitouPathfinding.Engine</c> assembly
/// (<c>EngineGuards.Counters</c>, <c>Guard</c>, <c>Remember</c>), with no reference to it. Read-only, off the hot path (session start and each
/// report), and never throws: a missing assembly reads "not installed", any other shape "unreadable".
/// </summary>
static class EngineGuardsStatus
{
    public const string AssemblyName = "MeitouPathfinding.Engine", TypeName = "MeitouPathfinding.Engine.EngineGuards";

    /// <summary>What was read: <see cref="Kind"/> is "installed", "not installed" or "unreadable" (with <see cref="Why"/>).</summary>
    public sealed record Snapshot(string Kind, string Skip = "", string Memo = "", long Skipped = 0, long SkippedPolygons = 0, long SkippedAtLimit = 0,
        long MemoHits = 0, long ReRuns = 0, long NotReady = 0, long Faults = 0, string? Why = null, string? SkipWhy = null, string? MemoWhy = null)
    {
        public bool Installed => Kind == "installed";

        /// <summary>Every other number the guards expose (counters, memo, labels), as "where.Name" and its value.</summary>
        public IReadOnlyList<(string Name, double Value)> Extras { get; init; } = [];

        /// <summary>The groups the report asks for (memo clears by cause, label world joins, fall-through reasons, swaps): their values, or null
        /// when this version of the guards has none.</summary>
        public IReadOnlyList<(string Group, string? Values)> Groups { get; init; } = [];
    }

    /// <summary>The counters the guards line itself shows (left out of the extras).</summary>
    static readonly string[] Shown = ["Skipped", "SkippedPolygons", "SkippedAtLimit", "MemoHits", "Materialized", "NotReady", "Faults"];

    /// <summary>The numbers of <paramref name="o"/>'s public instance properties (long, int, double), named "<paramref name="where"/>.Name".</summary>
    static IEnumerable<(string, double)> Numbers(object? o, string where)
    {
        if (o is null) yield break;
        foreach (var p in o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            object? v;
            try
            {
                v = p.GetValue(o);
            }
            catch
            {
                continue;
            }
            if (v is long l) yield return ($"{where}.{p.Name}", l);
            else if (v is int i) yield return ($"{where}.{p.Name}", i);
            else if (v is double d) yield return ($"{where}.{p.Name}", d);
        }
    }

    /// <summary>The extras and the asked-for groups, read from the guards' type; any failure leaves them empty.</summary>
    static (List<(string, double)> Extras, List<(string, string?)> Groups) More(Type type, object counters)
    {
        var extras = new List<(string, double)>();
        // A part the guards' type declares but has not built yet (the memo and the label store exist only once the guards are installed in a world).
        bool memoUnbuilt = false, labelsUnbuilt = false;
        try
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            extras.AddRange(Numbers(counters, "counters").Where(x => !Shown.Contains(x.Item1["counters.".Length..])));
            var memoProperty = type.GetProperty("Memo", flags);
            object? memo = memoProperty?.GetValue(null);
            memoUnbuilt = memoProperty is not null && memo is null;
            extras.AddRange(Numbers(memo, "memo"));
            var labelsProperty = type.GetProperty("Labels", flags);
            object? labels = labelsProperty?.GetValue(null);
            labelsUnbuilt = labelsProperty is not null && labels is null;
            extras.AddRange(Numbers(labels, "labels"));
        }
        catch
        {
        }
        string? Group(Func<string, bool> match)
        {
            var found = extras.Where(x => match(x.Item1[(x.Item1.IndexOf('.') + 1)..])).ToList();
            return found.Count == 0 ? null : string.Join(", ", found.Select(x => $"{x.Item1} {Num(x.Item2)}"));
        }
        var groups = new List<(string, string?)>
        {
            ("memo clears by cause", Group(n => n.Contains("Clear", StringComparison.Ordinal) && n != "Cleared") ?? (memoUnbuilt ? NotBuilt : null)),
            ("memo clears in all", Group(n => n == "Cleared" || n == "MemoCleared") ?? (memoUnbuilt ? NotBuilt : null)),
            ("label world joins", Group(n => n is "WorldsJoined" or "PassedOver") ?? (labelsUnbuilt ? NotBuilt : null)),
            ("fall-through reasons", Group(n => n.StartsWith("Kept", StringComparison.Ordinal) || n.StartsWith("FallThrough", StringComparison.Ordinal)
                || n.StartsWith("Fell", StringComparison.Ordinal))),
            ("navmesh swaps", Group(n => n.Contains("Swap", StringComparison.Ordinal))),
        };
        return (extras, groups);
    }

    /// <summary>The text for a group whose part exists in this MeitouPathfinding but is not built yet.</summary>
    public const string NotBuilt = "not running yet (the guards have not built it: no world installed)";

    static string Num(double v) => v == Math.Floor(v) && Math.Abs(v) < 1e15 ? ((long)v).ToString(System.Globalization.CultureInfo.InvariantCulture)
        : v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The report's lines for the extras and groups (after the guards line).</summary>
    public static List<string> MoreLines(Snapshot s)
    {
        var lines = new List<string>();
        if (!s.Installed) return lines;
        foreach (var (group, values) in s.Groups) lines.Add($"{group}: {values ?? "not available in this version"}");
        if (s.Extras.Count > 0) lines.Add("all other numbers: " + string.Join(", ", s.Extras.Select(x => $"{x.Name} {Num(x.Value)}")));
        return lines;
    }

    /// <summary>The guards in the process now.</summary>
    public static Snapshot Read()
    {
        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
            if (asm is null) return new("not installed");
            return Read(asm.GetType(TypeName));
        }
        catch (Exception e)
        {
            return new("unreadable", Why: e.GetType().Name);
        }
    }

    /// <summary>The guards read from <paramref name="type"/> (the EngineGuards class, or a stand-in in the tests).</summary>
    internal static Snapshot Read(Type? type)
    {
        try
        {
            if (type is null) return new("unreadable", Why: "no type " + TypeName);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            var counters = type.GetProperty("Counters", flags)?.GetValue(null);
            if (counters is null) return new("unreadable", Why: "no Counters");
            object? guard = type.GetProperty("Guard", flags)?.GetValue(null), remember = type.GetProperty("Remember", flags)?.GetValue(null);
            string skip = State(guard), memo = State(remember);
            if (skip.Length == 0 || memo.Length == 0) return new("unreadable", Why: "no Guard or Remember state");

            var t = counters.GetType();
            long? N(string name) => t.GetProperty(name)?.GetValue(counters) is long v ? v : null;
            var values = new[] { N("Skipped"), N("SkippedPolygons"), N("SkippedAtLimit"), N("MemoHits"), N("Materialized"), N("NotReady"), N("Faults") };
            if (values.Any(v => v is null)) return new("unreadable", Why: "a counter is missing");

            var (extras, groups) = More(type, counters);
            return new("installed", skip, memo, values[0]!.Value, values[1]!.Value, values[2]!.Value, values[3]!.Value, values[4]!.Value,
                values[5]!.Value, values[6]!.Value, SkipWhy: WhyOf(guard), MemoWhy: WhyOf(remember)) { Extras = extras, Groups = groups };
        }
        catch (Exception e)
        {
            return new("unreadable", Why: e.GetType().Name);
        }
    }

    /// <summary>A guard's state ("active", "off", "refused", "faulted") from its (GuardState, string?) tuple; empty when not one.</summary>
    /// <summary>The reason in a guard's (GuardState, string?) tuple, when it has one.</summary>
    static string? WhyOf(object? tuple) => tuple is ITuple { Length: >= 2 } t && t[1] is string { Length: > 0 } why ? why : null;

    static string State(object? tuple) => tuple is ITuple { Length: >= 1 } t && t[0] is Enum e ? e.ToString().ToLowerInvariant() : "";

    /// <summary>
    /// The report's line: "Engine guards: skip active, memo active; skipped N (P polygons est., L at the limit), memo hits M, re-runs R, labels
    /// not ready K, faults F"; the counters are the process's (since the game started), as the guards keep them.
    /// </summary>
    public static string Line(Snapshot s) => s.Kind switch
    {
        "installed" => $"Engine guards: skip {s.Skip}{Because(s.SkipWhy)}, memo {s.Memo}{(s.MemoWhy == s.SkipWhy ? "" : Because(s.MemoWhy))}; skipped {s.Skipped} ({s.SkippedPolygons} polygons est., {s.SkippedAtLimit} at the "
            + $"limit), memo hits {s.MemoHits}, re-runs {s.ReRuns}, labels not ready {s.NotReady}, faults {s.Faults}",
        "not installed" => "Engine guards: not installed",
        "not read" => "Engine guards: not read yet",
        _ => $"Engine guards: unreadable ({s.Why})",
    };

    /// <summary>A refused or faulted guard's reason, as " (why)" (shown once when both guards share it).</summary>
    static string Because(string? why) => why is null ? "" : $" ({why})";
}
