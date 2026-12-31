namespace MeitouPathTelemetry.Core;

/// <summary>
/// The process-wide telemetry state the static Harmony patch methods write to. Harmony patches are process-wide too, so there is one session per
/// game run (every world of it), reset only by <see cref="Session.Reset"/>.
/// </summary>
static class Telemetry
{
    /// <summary>
    /// The mod's name, in one place (reports, folder, log): change it here when renaming the mod.
    /// </summary>
    public const string ModName = "MeitouPathTelemetry";

    public static readonly Session Session = new();

    /// <summary>
    /// Whether the probes and the sampler record anything (the "Collect path telemetry" setting). Off, every patch returns after this read.
    /// </summary>
    public static volatile bool On = true;

    /// <summary>
    /// Whether event lines are kept (limit-hit searches, block limits, held and dropped orders, given-up walks, stuck walkers); off, they are only
    /// counted.
    /// </summary>
    public static volatile bool Lines = true;

    /// <summary>
    /// Whether events are clustered into hotspots and sampled (the "Hotspots" setting).
    /// </summary>
    public static volatile bool Hotspots = true;

    /// <summary>
    /// Whether the sampler measures squad cohesion (the "Squad cohesion" setting).
    /// </summary>
    public static volatile bool Cohesion = true;
}
