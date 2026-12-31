using System.Numerics;
using System.Reflection;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace PathBench;

/// <summary>
/// The game's own headless probe world (<c>ProbeWorld</c> in meitou-tools.dll, internal there, so reached by reflection): the save loaded as
/// <c>meitou-tools probe</c> loads it, with the navmesh for the 3x3 zones round the leader (or streamed with <c>--stream</c>). Its paths are
/// answered synchronously in the tick (<c>SynchronousPaths</c>), on the main thread.
/// </summary>
sealed class ProbeHandle : IDisposable
{
    readonly object _probe;
    readonly MethodInfo _tick;

    public World World { get; }
    public NavSystem? Nav { get; }
    public WorldLevelData Levels { get; }
    public GameDatabase Db { get; }

    ProbeHandle(object probe)
    {
        _probe = probe;
        var type = probe.GetType();
        _tick = type.GetMethod("Tick", [typeof(int)])!;
        World = (World)type.GetProperty("World")!.GetValue(probe)!;
        Nav = (NavSystem?)type.GetProperty("Nav")!.GetValue(probe);
        Levels = (WorldLevelData)type.GetProperty("Levels")!.GetValue(probe)!;
        Db = (GameDatabase)type.GetProperty("Db")!.GetValue(probe)!;
    }

    /// <summary>
    /// Loads <paramref name="save"/> (a copy) with the install's load order, as <c>meitou-tools probe &lt;save&gt; ... --nav [--stream] [--at x,z]</c>.
    /// </summary>
    public static ProbeHandle Load(string game, string save, bool stream, Vector2? at, ulong seed = 1)
    {
        var tools = Assembly.LoadFrom(Path.Combine(game, "meitou-tools.dll"));
        var probeType = tools.GetType("ProbeWorld", throwOnError: true)!;
        var install = GameInstall.Locate() ?? throw new InvalidOperationException("Kenshi install not found (as meitou-tools: the release folder's config)");
        var order = LoadOrder.FromInstall(install);
        var load = probeType.GetMethod("Load", BindingFlags.Public | BindingFlags.Static)!;
        object? probe = load.Invoke(null, [install, order, save, true, at, seed, stream]);
        return probe is null ? throw new InvalidOperationException("the save has no player character") : new ProbeHandle(probe);
    }

    /// <summary>
    /// Runs <paramref name="ticks"/> ticks as the probe does (zones streamed, if streaming, between ticks).
    /// </summary>
    public void Tick(int ticks) => _tick.Invoke(_probe, [ticks]);

    /// <summary>
    /// The player squad's leader slot, else the first player character's.
    /// </summary>
    public int? LeaderSlot()
    {
        if (World.Squads.Find(World.Player.Squad) is { Leader.IsNone: false } squad) return squad.Leader.Slot;

        var t = World.Characters;
        for (int i = 0; i < t.HighWater; i++)
            if (t.Next[i].Alive && t.Cold(i) is { IsPlayer: true }) return i;
        return null;
    }

    public void Dispose() => (_probe as IDisposable)?.Dispose();
}
