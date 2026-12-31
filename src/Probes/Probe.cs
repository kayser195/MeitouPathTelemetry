using System.Reflection;
using HarmonyLib;

namespace MeitouPathTelemetry.Probes;

/// <summary>
/// How a probe stands after installing.
/// </summary>
enum ProbeState
{
    /// <summary>Not installed yet.</summary>
    Idle,
    /// <summary>Patched and counting.</summary>
    Active,
    /// <summary>The game has no such method (another MeitouClient version): left out.</summary>
    Missing,
    /// <summary>The method is small enough for the JIT to inline it into its callers, where a patch silently does nothing: left out.</summary>
    Inlinable,
    /// <summary>Harmony refused the patch: left out.</summary>
    PatchFailed,
    /// <summary>Switched off after its patch code failed <see cref="Probe.FaultLimit"/> times.</summary>
    Faulted,
    /// <summary>An optional probe whose target this MeitouClient version does not have (expected: nothing to measure there).</summary>
    NotInVersion,
}

/// <summary>
/// One read-only Harmony probe: its target, its state, how often it fired and failed. A probe whose patch code throws counts the fault and keeps
/// the game going; after <see cref="FaultLimit"/> faults it switches itself off (logged once).
/// </summary>
sealed class Probe(string name, string type, string method, string[] parameters)
{
    /// <summary>
    /// Other targets tried in order when the first is missing or may be inlined (another MeitouClient version moved the work): type, method,
    /// parameters, and the versions it stands for.
    /// </summary>
    public (string Type, string Method, string[] Parameters, string Versions)[] Alternatives { get; init; } = [];

    /// <summary>The versions the first target stands for (shown in the report's probe table).</summary>
    public string Versions { get; init; } = "";

    /// <summary>An optional probe: a missing target means "not in this version", not a fault.</summary>
    public bool Optional { get; init; }

    /// <summary>Why each target tried before the one used was not taken (empty when the first one was).</summary>
    public List<string> Tried { get; } = [];

    /// <summary>The versions the target in use stands for.</summary>
    public string UsedVersions { get; private set; } = "";

    /// <summary>
    /// Faults after which a probe switches itself off.
    /// </summary>
    public const int FaultLimit = 5;

    /// <summary>
    /// The JIT's largest inlining candidate in IL bytes (CoreCLR <c>DEFAULT_MAX_INLINE_SIZE</c>): a method this size or smaller, not marked
    /// NoInlining, may be inlined (tiered compilation is off in MeitouClient, so a caller compiles once, possibly with the inlined copy).
    /// </summary>
    public const int InlineLimit = 100;

    public string Name { get; } = name;
    public string TypeName { get; private set; } = type;
    public string MethodName { get; private set; } = method;

    /// <summary>
    /// The parameter type names the target must have (as <see cref="Type.Name"/>, by-ref types ending in &amp;); null matches any.
    /// </summary>
    public string[] Parameters { get; private set; } = parameters;

    /// <summary>The IL size of the target in use (0 when none).</summary>
    public int Il { get; private set; }

    public ProbeState State { get; private set; }

    /// <summary>
    /// Why it is not active, or the target's IL size when it is.
    /// </summary>
    public string Detail { get; private set; } = "";

    /// <summary>
    /// Whether its patch code runs (read on hot paths).
    /// </summary>
    public volatile bool On;

    long _fired, _faults;
    int _logged;

    public long Fired => Interlocked.Read(ref _fired);
    public long Faults => Interlocked.Read(ref _faults);

    public void Hit() => Interlocked.Increment(ref _fired);

    /// <summary>
    /// The target in words: Type.Method(parameters).
    /// </summary>
    public string Target => $"{TypeName[(TypeName.LastIndexOf('.') + 1)..]}.{MethodName}({string.Join(", ", Parameters)})";

    /// <summary>
    /// Counts a fault in the patch code; switches the probe off at the limit and logs that once.
    /// </summary>
    public void Fault(Exception e)
    {
        long n = Interlocked.Increment(ref _faults);
        if (n < FaultLimit) return;

        On = false;
        State = ProbeState.Faulted;
        Detail = $"switched off after {n} faults; last: {e.GetType().Name}: {e.Message}";
        if (Interlocked.Exchange(ref _logged, 1) == 0) ProbeSet.Log?.Invoke($"probe {Name} {Detail}");
    }

    /// <summary>
    /// Finds the target in <paramref name="assembly"/>; null (with the state set) when it is missing or inlinable.
    /// </summary>
    public MethodInfo? Resolve(Assembly assembly)
    {
        var first = (TypeName, MethodName, Parameters, Versions);
        Tried.Clear();
        foreach (var (t, m, ps, versions) in new[] { first }.Concat(Alternatives))
        {
            (TypeName, MethodName, Parameters, UsedVersions) = (t, m, ps, versions);
            if (ResolveOne(assembly) is { } found) return found;
            Tried.Add($"{Target}: {Detail}");
        }
        (TypeName, MethodName, Parameters, UsedVersions) = first;
        if (Optional && Tried.All(x => x.Contains(": no ")))
            return Leave(ProbeState.NotInVersion, Alternatives.Length == 0 ? $"not in this version ({Versions})" : "not in this version");
        if (Tried.Count > 1)
        {
            var reasons = string.Join("; ", Tried);
            Detail = reasons;
        }
        return null;
    }

    MethodInfo? ResolveOne(Assembly assembly)
    {
        Il = 0;
        var type = assembly.GetType(TypeName);
        if (type is null) return Leave(ProbeState.Missing, $"no type {TypeName}");

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var found = type.GetMethods(all).Where(m => m.Name == MethodName && Matches(m)).ToList();
        if (found.Count == 0) return Leave(ProbeState.Missing, $"no method {Target}");
        if (found.Count > 1) return Leave(ProbeState.Missing, $"{found.Count} methods match {Target}");

        var target = found[0];
        if (MayInline(target, out int il)) return Leave(ProbeState.Inlinable, $"IL {il} bytes, may be inlined");

        Il = il;
        Detail = $"IL {il} bytes";
        State = ProbeState.Idle;
        return target;
    }

    /// <summary>
    /// Whether the JIT may inline <paramref name="method"/>: AggressiveInlining, or IL of at most <see cref="InlineLimit"/> bytes without
    /// NoInlining.
    /// </summary>
    public static bool MayInline(MethodInfo method, out int il)
    {
        il = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0;
        var flags = method.MethodImplementationFlags;
        if ((flags & MethodImplAttributes.AggressiveInlining) != 0) return true;
        if ((flags & MethodImplAttributes.NoInlining) != 0) return false;
        return il <= InlineLimit;
    }

    bool Matches(MethodInfo m)
    {
        var ps = m.GetParameters();
        return ps.Length == Parameters.Length && ps.Select(p => p.ParameterType.Name).SequenceEqual(Parameters);
    }

    MethodInfo? Leave(ProbeState state, string detail)
    {
        State = state;
        Detail = detail;
        On = false;
        return null;
    }

    /// <summary>
    /// Patches <paramref name="target"/> with the given patch methods; records the outcome.
    /// </summary>
    public void Patch(Harmony harmony, MethodInfo target, MethodInfo? prefix, MethodInfo? postfix, MethodInfo? finalizer)
    {
        try
        {
            harmony.Patch(target, prefix: Wrap(prefix), postfix: Wrap(postfix), finalizer: Wrap(finalizer));
            State = ProbeState.Active;
            On = true;
        }
        catch (Exception e)
        {
            State = ProbeState.PatchFailed;
            Detail = $"{e.GetType().Name}: {e.Message}";
            On = false;
        }
    }

    static HarmonyMethod? Wrap(MethodInfo? m) => m is null ? null : new HarmonyMethod(m);

    /// <summary>
    /// Marks the probe as left out for a reason found outside <see cref="Resolve"/>.
    /// </summary>
    public void LeaveOut(ProbeState state, string detail) => Leave(state, detail);
}
