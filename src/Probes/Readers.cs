using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Probes;

/// <summary>
/// The goal-pocket hint of a repeating limit-hit or no-path request: the goal's polygon (area, building, door) and a flood from it that does
/// not cross door polygons, capped at <see cref="Cap"/> polygons. A flood that ends below the cap with doors on its border means the goal sits in
/// a pocket that only those doors join to the rest: with them shut its region is the pocket, with them open it is larger. Width is not taken
/// into account (any walker size), so it is an upper bound of the pocket. Read-only on the navmesh the request searched (an immutable
/// <c>NavWorld</c>); the door states are read as the search reads them.
/// </summary>
static class Pocket
{
    public const int Cap = 300;

    public static string Describe(NavmeshWalkability walk, Vector3 goal)
    {
        var w = walk.World;
        if (!w.TryFindGoalPolygon(goal, out var g, out _)) return "goal: no polygon near it";

        var mesh = w.Mesh(g.Zone);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"goal polygon {AreaName(mesh.Areas[g.Polygon])}");
        if (mesh.BuildingOf is { } bo && bo[g.Polygon] >= 0 && mesh.BuildingIds is { } bi) sb.Append(", building ").Append(bi[bo[g.Polygon]]);
        if (DoorOf(mesh, g.Polygon) is { } gd) sb.Append(", a door polygon of ").Append(gd).Append(walk.Doors.IsClosed(gd) ? " (closed)" : " (open)");

        var seen = new HashSet<long> { g.Key };
        var queue = new Queue<NavRef>();
        queue.Enqueue(g);
        var doors = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        bool capped = false;
        while (queue.Count > 0)
        {
            var p = queue.Dequeue();
            var m = w.Mesh(p.Zone);
            void Visit(NavRef q)
            {
                if ((uint)q.Zone >= (uint)w.ZoneCount) return;
                var qm = w.Mesh(q.Zone);
                if ((uint)q.Polygon >= (uint)qm.PolygonCount || !qm.Kept[q.Polygon] || !seen.Add(q.Key)) return;
                if (DoorOf(qm, q.Polygon) is { } id || qm.Areas[q.Polygon] == NavArea.Door)
                {
                    string door = DoorOf(qm, q.Polygon) ?? "unnamed door";
                    doors[door] = DoorOf(qm, q.Polygon) is { } d && walk.Doors.IsClosed(d);
                    return;
                }
                if (seen.Count > Cap)
                {
                    capped = true;
                    return;
                }
                queue.Enqueue(q);
            }
            foreach (int n in m.Neighbours[p.Polygon])
                if (n >= 0) Visit(new NavRef(p.Zone, n));
            var links = m.LinksOf(p.Polygon);
            for (int i = 0; i + 1 < links.Length; i += 2) Visit(new NavRef(p.Zone, links[i + 1]));
            foreach (var link in w.LinksOf(p)) Visit(link.To);
            if (capped) break;
        }

        if (capped) sb.Append($"; no pocket: over {Cap} polygons reachable without crossing a door (same region with doors open or shut, as far as that tells)");
        else if (doors.Count == 0) sb.Append(CultureInfo.InvariantCulture, $"; an island of {seen.Count} polygons with no door on its border (cut off either way)");
        else
            sb.Append(CultureInfo.InvariantCulture, $"; POCKET of {seen.Count - doors.Count} polygons joined to the rest only through door(s) ")
                .Append(string.Join(", ", doors.Take(4).Select(d => $"{d.Key} ({(d.Value ? "closed" : "open")} now)")))
                .Append(doors.Count > 4 ? $" and {doors.Count - 4} more" : "")
                .Append(": the goal's region differs with the doors shut (the pocket) and open (joined)");
        return sb.ToString();
    }

    static string? DoorOf(ZoneNavMesh m, int polygon) =>
        m.DoorOf is { } d && m.DoorIds is { } ids && d[polygon] >= 0 && d[polygon] < ids.Length ? ids[d[polygon]] : null;

    public static string AreaName(byte a) => a switch
    {
        0 => "null area", 1 => "ground", 2 => "water", 3 => "door", 4 => "waist water", 5 => "deep water", _ => $"area {a}",
    };
}

/// <summary>
/// Works out a block detail from a <see cref="BlockCapture"/> at the end of the tick (the sampler, serial phase, where reading the world is
/// allowed): the held step (can it be stood on, does it cross a wall, what the slide gives), the path window, whether the walker can cut to the
/// current and the previous waypoint (the movement system's own <c>CanCut</c>, by reflection), the height gap to the nearest navmesh, the
/// characters within two radii, whether the goal is occupied, the AI task and target, and the last position seen on the mesh. Every item that
/// cannot be read is listed as skipped with why. Never throws.
/// </summary>
static class BlockReader
{
    static Func<IWalkability, Vector3, Vector3, bool, float, bool>? s_canCut;
    static string? s_canCutWhy;

    /// <summary>The last on-mesh position per slot, and the tick it was seen (the sampler writes it).</summary>
    static (Vector3 At, long Tick)[] s_onMesh = new (Vector3, long)[256];

    public static void Prepare()
    {
        try
        {
            var m = typeof(MovementSystem).GetMethod("CanCut", BindingFlags.NonPublic | BindingFlags.Static, null,
                [typeof(IWalkability), typeof(Vector3), typeof(Vector3), typeof(bool), typeof(float)], null);
            if (m is null || m.ReturnType != typeof(bool)) s_canCutWhy = "MovementSystem.CanCut(IWalkability, Vector3, Vector3, Boolean, Single) not in this version";
            else s_canCut = m.CreateDelegate<Func<IWalkability, Vector3, Vector3, bool, float, bool>>();
        }
        catch (Exception e)
        {
            s_canCutWhy = $"CanCut unreadable ({e.GetType().Name})";
        }
    }

    /// <summary>Notes where a walker stands now when it is on the mesh (the sampler).</summary>
    public static void Track(int slot, Vector3 at, long tick)
    {
        if (slot >= s_onMesh.Length) Array.Resize(ref s_onMesh, Math.Max(slot + 64, s_onMesh.Length * 2));
        s_onMesh[slot] = (at, tick);
    }

    /// <summary>
    /// True when the walker's last on-mesh fix is within 1 unit of <paramref name="at"/>: it stands where it was seen on the mesh, so the fix
    /// only moves forward in time (no surface test needed).
    /// </summary>
    public static bool StillAt(int slot, Vector3 at, long tick)
    {
        if (slot >= s_onMesh.Length || s_onMesh[slot].Tick <= 0 || Vector3.DistanceSquared(s_onMesh[slot].At, at) > 1) return false;
        s_onMesh[slot].Tick = tick;
        return true;
    }

    public static void Clear() => Array.Clear(s_onMesh);

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string P(Vector3 v) => string.Create(Inv, $"({v.X:0.#}, {v.Y:0.#}, {v.Z:0.#})");

    /// <summary>
    /// The navmesh behind the world's walkability: the game wraps it in the internal <c>NavAdapter</c> (its <c>Navmesh</c> property), read once by reflection; null on open terrain or another shape.
    /// </summary>
    internal static NavmeshWalkability? Unwrap(IWalkability walk)
    {
        if (walk is NavmeshWalkability direct) return direct;
        var type = walk.GetType();
        if (!ReferenceEquals(type, s_adapterType))
        {
            s_adapterType = type;
            s_adapterNavmesh = type.GetProperty("Navmesh", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is { } p
                && p.PropertyType == typeof(NavmeshWalkability) && p.GetIndexParameters().Length == 0 ? p : null;
        }
        return s_adapterNavmesh?.GetValue(walk) as NavmeshWalkability;
    }

    static Type? s_adapterType;
    static PropertyInfo? s_adapterNavmesh;

    public static BlockDetail Analyse(World world, in BlockCapture c)
    {
        var detail = new List<string>();
        var skipped = new List<string>();
        var walk = world.Walkability;
        var cap = c;
        void Item(string name, Func<string?> read)
        {
            try
            {
                if (read() is { } text) detail.Add(text);
            }
            catch (Exception e)
            {
                skipped.Add($"{name} ({e.GetType().Name})");
            }
        }

        Item("held step", () =>
        {
            Vector2 st;
            string what;
            if (cap.Step is { } given)
            {
                st = given;
                what = "held step (from the game)";
            }
            else
            {
                // AsksAgainBlocked is not handed the step: the step toward the current waypoint, one tick at walking pace, stands in for it.
                int k = cap.Cursor - cap.WindowStart;
                if (k < 0 || k >= cap.Window.Length)
                {
                    skipped.Add("held step (not handed over at a block limit, and no current waypoint)");
                    return null;
                }
                var to = new Vector2(cap.Window[k].X - cap.At.X, cap.Window[k].Z - cap.At.Z);
                float len = to.Length();
                float reach = Math.Max(cap.Radius, 1);
                st = new Vector2(cap.At.X, cap.At.Z) + (len > reach ? to / len * reach : to);
                what = "step toward the current waypoint (estimated: the game does not hand the held step over at a block limit)";
            }
            var step = new Vector2(st.X - cap.At.X, st.Y - cap.At.Z);
            bool stands = walk.TryStand(st.X, st.Y, cap.At.Y, out float y);
            var slid = walk.Slide(cap.At, step, 0.05f);
            return string.Create(Inv, $"{what} to ({st.X:0.#}, {st.Y:0.#}) {step.Length():0.##} long: stands {(stands ? $"yes at {y:0.#}" : "NO")}, "
                + $"crosses a wall {(slid != step ? "YES" : "no")} (slide gives ({slid.X:0.###}, {slid.Y:0.###}))");
        });
        Item("path", () =>
        {
            var sb = new StringBuilder();
            sb.Append(Inv, $"waypoint {cap.Cursor} of {cap.PathLength} (exact to {(cap.Exact == int.MaxValue ? "end" : cap.Exact.ToString(Inv))})");
            for (int k = 0; k < cap.Window.Length; k++)
                sb.Append(Inv, $" [{cap.WindowStart + k}{(cap.WindowStart + k == cap.Cursor ? "*" : "")}] {P(cap.Window[k])}");
            return sb.ToString();
        });
        Item("can cut", () =>
        {
            if (s_canCut is not { } canCut)
            {
                skipped.Add($"can cut ({s_canCutWhy ?? "not prepared"})");
                return null;
            }
            int cur = cap.Cursor - cap.WindowStart;
            // The finer test, which the game itself uses for a walker that has been blocked.
            string Cut(int k) => k >= 0 && k < cap.Window.Length ? (canCut(walk, cap.At, cap.Window[k], true, 10f) ? "yes" : "NO") : "none";
            return $"can cut to the current waypoint {Cut(cur)}, to the previous {Cut(cur - 1)}";
        });
        Item("height gap", () =>
        {
            if (Unwrap(walk) is not { } nw)
            {
                skipped.Add($"height gap (no navmesh: {walk.GetType().Name})");
                return null;
            }
            var heights = new List<float>();
            nw.World.HeightsAt(cap.At.X, cap.At.Z, heights);
            if (heights.Count > 0)
            {
                float gap = heights.Min(h => MathF.Abs(h - cap.At.Y));
                return string.Create(Inv, $"height gap to the navmesh {gap:0.#} ({heights.Count} layer(s) here); on the surface {(walk.IsOnSurface(cap.At.X, cap.At.Z, cap.At.Y) ? "yes" : "NO")}");
            }
            return nw.World.TryFindPolygon(cap.At, 60, out _, out var snapped)
                ? string.Create(Inv, $"no navmesh under the walker; nearest polygon {Vector3.Distance(cap.At, snapped):0.#} away (height {snapped.Y - cap.At.Y:+0.#;-0.#})")
                : "no navmesh under the walker or within 60";
        });
        Item("neighbours", () =>
        {
            var table = world.Characters;
            var next = table.Next;
            float reach = Math.Max(cap.Radius, 1) * 2;
            var near = new List<string>();
            var atGoal = new List<string>();
            int n = 0, g = 0;
            for (int j = 0; j < next.Length; j++)
            {
                if (j == cap.Slot || !next[j].Alive || next[j].Dormant) continue;
                var pj = next[j].Position;
                float d = Vector2.Distance(new(pj.X, pj.Z), new(cap.At.X, cap.At.Z));
                float dg = Vector2.Distance(new(pj.X, pj.Z), cap.Goal);
                if (d > reach && dg > 40) continue;
                var cold = table.Cold(j);
                if (cold is null) continue;
                if (d <= reach && MathF.Abs(pj.Y - cap.At.Y) <= reach)
                {
                    n++;
                    if (near.Count < 3) near.Add(string.Create(Inv, $"{cold.Name} {d:0.#} away"));
                }
                if (dg <= cap.Radius + CombatSteering.Radius(cold))
                {
                    g++;
                    if (atGoal.Count < 2) atGoal.Add(cold.Name);
                }
            }
            return string.Create(Inv, $"characters within two radii ({reach:0.#}): {n}{(near.Count > 0 ? " (" + string.Join(", ", near) + ")" : "")}; goal occupied: "
                + $"{(g == 0 ? "no" : $"YES, {g} ({string.Join(", ", atGoal)})")}");
        });
        Item("task", () =>
        {
            string target = "";
            if (cap.TargetSlot >= 0)
            {
                var id = new CharacterId(cap.TargetSlot, cap.TargetGeneration);
                target = world.Characters.IsAlive(id) ? $", target {world.Characters.Cold(id.Slot)?.Name}" : ", target gone";
            }
            return $"task {(CharacterTask)cap.Task}{(cap.Row is null ? ", no AI task running" : $", AI task {cap.Row}")}{target}{(cap.Site is null ? "" : $", site {cap.Site}")}";
        });
        Item("last on mesh", () =>
        {
            var m = cap.Slot < s_onMesh.Length ? s_onMesh[cap.Slot] : default;
            if (m.Tick <= 0)
            {
                skipped.Add("last position on the mesh (not seen on the mesh yet)");
                return null;
            }
            return string.Create(Inv, $"last seen on the mesh at {P(m.At)}, {Vector3.Distance(m.At, cap.At):0.#} away, {(cap.Tick - m.Tick) * world.TickSeconds:0.#} s before");
        });
        return new BlockDetail(c, string.Join("; ", detail), string.Join(", ", skipped));
    }
}
