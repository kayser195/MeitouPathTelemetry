using Meitou.Modding;

namespace MeitouPathTelemetry;

/// <summary>
/// The settings page (docs/modding.md "Settings"). Every value acts at once; none changes what the game does.
/// </summary>
public sealed class TelemetrySettings
{
    const string Report = "Report", Squads = "Squad cohesion", Stuck = "Stuck walkers", Lines = "Event lines";

    /// <summary>
    /// Set by the mod: writes the report now and returns where.
    /// </summary>
    internal Func<string>? WriteReport;

    /// <summary>
    /// Set by the mod: the one-line summary shown on the page.
    /// </summary>
    internal Func<string>? Summary;

    internal string ReportFolder = "";
    internal string LastWritten = "";

    [Setting("Collect path telemetry", Hint = "Counts path requests, searches and movement events, and looks for walkers that make no progress. "
        + "Read-only: it never changes what the game does. Off, the probes stay installed but return at once.")]
    public bool Collect { get; set; } = true;

    [Setting("Write report now", Button = "Write report", Hint = "Writes path-telemetry.txt and path-telemetry.json into the report folder now "
        + "(it is also written every 10 minutes and when the game closes).", SubGroup = Report)]
    public Action WriteNow => () => LastWritten = WriteReport?.Invoke() ?? "";

    [Setting("So far", Hint = "This session's totals (read-only).", SubGroup = Report, MaxLength = 200)]
    public string Status { get => Summary?.Invoke() ?? ""; set { } }

    [Setting("Report folder", Hint = "Where the report is written (read-only). sessions/ keeps the last 20 sessions.", SubGroup = Report, MaxLength = 300)]
    public string Folder { get => ReportFolder; set { } }

    [Setting("Measure squad cohesion", Hint = "Watches each squad whose leader is walking and reports a member that stays far from the leader "
        + "(a separation), with what it was doing and what happened before.", SubGroup = Squads)]
    public bool Cohesion { get; set; } = true;

    [Setting("Separated beyond (units)", Hint = "A member farther than this from its moving leader counts as away (a formation is 25-110 "
        + "units deep; 120 is past every formation slot).", Min = 40, Max = 500, Step = 10, SubGroup = Squads, VisibleWhen = nameof(Cohesion))]
    public float SeparationDistance { get; set; } = 120;

    [Setting("Separated for (seconds)", Hint = "How many game seconds a member must stay away while its leader moves before it is reported, "
        + "once per stretch.", Min = 2, Max = 60, Step = 1, SubGroup = Squads, VisibleWhen = nameof(Cohesion))]
    public float SeparationSeconds { get; set; } = 8;

    [Setting("No progress after (seconds)", Hint = "A walker on a path that stays within the distance below for this many game seconds is reported "
        + "as stuck, once per stretch.", Min = 3, Max = 60, Step = 1, SubGroup = Stuck)]
    public float StuckSeconds { get; set; } = 10;

    [Setting("Least progress (units)", Hint = "How far a walker must get from where a stretch began to count as moving (a human is about 4 units "
        + "wide; 20 is a few strides).", Min = 5, Max = 100, Step = 1, SubGroup = Stuck)]
    public float StuckDistance { get; set; } = 20;

    [Setting("Grace after loading (seconds)", Hint = "No walker is reported stuck in this many game seconds after a world loads (everyone is still "
        + "settling and asking for paths).", Min = 0, Max = 120, Step = 5, SubGroup = Stuck)]
    public float LoadGraceSeconds { get; set; } = 20;

    [Setting("Hotspots and sample", Hint = "Groups the events by place (cells of 200 units) for the hotspot tables, and keeps a random sample of "
        + "event lines from the whole session.", SubGroup = Lines)]
    public bool Hotspots { get; set; } = true;

    [Setting("Sampled lines", Hint = "How many event lines the random sample of the whole session keeps.", Min = 0, Max = 500, Step = 10,
        SubGroup = Lines, VisibleWhen = nameof(Hotspots))]
    public int SampleLines { get; set; } = 100;

    [Setting("Keep event lines", Hint = "Keeps a line with positions for each listed event (searches at the iteration limit, block limits, given-up "
        + "walks, held and dropped orders, stuck walkers). Off: counting only.", SubGroup = Lines)]
    public bool KeepLines { get; set; } = true;

    [Setting("Limit-hit lines", Hint = "How many searches at the iteration limit are listed per session (the first ones); later ones are "
        + "counted, placed in the hotspots and may appear in the sample.", Min = 0, Max = 2000, Step = 10, SubGroup = Lines, VisibleWhen = nameof(KeepLines))]
    public int LimitLineCap { get; set; } = 100;

    [Setting("Blocked and stuck lines", Hint = "How many movement events (block limits, given-up walks, held and dropped orders, stuck walkers) "
        + "and how many separations are listed per session (the first ones); later ones are counted, placed in the hotspots and may appear in "
        + "the sample.", Min = 0, Max = 2000, Step = 10, SubGroup = Lines, VisibleWhen = nameof(KeepLines))]
    public int MoveLineCap { get; set; } = 100;
}
