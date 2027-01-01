using HarmonyLib;

namespace MeitouPathTelemetry.Probes;

/// <summary>
/// The Harmony patches other mods have on the game's navigation and movement code, read when a report is written, so a reader can tell the
/// game's own behaviour from a mod's. Changes made without Harmony are not seen.
/// </summary>
static class OtherMods
{
    public sealed record Patched(string Owner, string Method, string Kinds);

    /// <summary>This mod's own Harmony id (set at install), left out of the list.</summary>
    public static string OwnId = "";

    static readonly string[] Spaces = ["Meitou.Simulation.Navigation", "Meitou.Simulation.Movement"];

    /// <summary>Every patch, by owner and method; null with the reason in <paramref name="why"/> when Harmony could not be read.</summary>
    public static IReadOnlyList<Patched>? Read(out string? why)
    {
        why = null;
        try
        {
            var found = new List<Patched>();
            foreach (var method in Harmony.GetAllPatchedMethods().ToList())
            {
                string space = method.DeclaringType?.Namespace ?? "";
                if (!Spaces.Any(s => space == s || space.StartsWith(s + ".", StringComparison.Ordinal))) continue;
                if (Harmony.GetPatchInfo(method) is not { } info) continue;

                (string Kind, IEnumerable<Patch> Patches)[] kinds =
                    [("prefix", info.Prefixes), ("postfix", info.Postfixes), ("transpiler", info.Transpilers), ("finalizer", info.Finalizers)];
                var byOwner = kinds.SelectMany(k => k.Patches.Select(p => (p.owner, k.Kind))).Where(p => p.owner != OwnId).GroupBy(p => p.owner);
                string name = $"{method.DeclaringType!.Name}.{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})";
                found.AddRange(byOwner.Select(g => new Patched(g.Key, name, string.Join(", ", g.Select(p => p.Kind).Distinct()))));
            }
            return [.. found.OrderBy(p => p.Owner, StringComparer.Ordinal).ThenBy(p => p.Method, StringComparer.Ordinal)];
        }
        catch (Exception e)
        {
            why = $"{e.GetType().Name}: {e.Message}";
            return null;
        }
    }
}
