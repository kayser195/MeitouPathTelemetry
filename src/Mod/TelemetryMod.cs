using System.Diagnostics;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using MeitouPathTelemetry.Core;
using MeitouPathTelemetry.Probes;

namespace MeitouPathTelemetry;

/// <summary>
/// Read-only path telemetry for MeitouClient: Harmony probes on the path planner and the movement system (<see cref="ProbeSet"/>), a stuck
/// sampler at the end of each tick (<see cref="StuckSampler"/>), and a session report in the user's data folder (<see cref="Report"/>).
/// It changes nothing the game does and hashes nothing, so it adds no state to the determinism check or to multiplayer.
/// </summary>
public sealed class TelemetryMod : IMod
{
    /// <summary>
    /// Real minutes between automatic report writes.
    /// </summary>
    const double AutoWriteMinutes = 10;

    readonly StuckThresholds _thresholds = new();
    TelemetrySettings _settings = new();
    string _folder = "";
    Action<string> _log = _ => { };
    long _lastWrite = Stopwatch.GetTimestamp();
    int _exitWritten;

    public void Initialize(ModContext context)
    {
        _log = context.Log;
        _folder = ReportFolder(context.Folder);
        _settings = new TelemetrySettings { WriteReport = () => Write("button"), Summary = Summary, ReportFolder = _folder };
        var group = context.AddSettings(_settings);
        Apply();
        group.Changed += _ => Apply();

        Telemetry.Session.Reset();
        ProbeSet.Install(context.Harmony, context.Log);
        _thresholds.FollowerNear = ProbeSet.FollowerNear;
        context.AddSystem("stuck-sampler", build => new StuckSampler(Telemetry.Session, _thresholds, build.Find<MovementSystem>()?.Paths)
        {
            Fault = context.Log,
        }, SystemAnchor.End);
        context.AddFrame(Frame);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => WriteAtExit();
        context.Log($"collecting {(Telemetry.On ? "on" : "off")}; reports go to {_folder}");
    }

    /// <summary>
    /// The report folder: the user's local data folder (as Dr Feelgood's), else the mod's own folder.
    /// </summary>
    static string ReportFolder(string modFolder)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return local.Length > 0 ? Path.Combine(local, Telemetry.ModName) : Path.Combine(modFolder, "reports");
    }

    void Apply()
    {
        Telemetry.On = _settings.Collect;
        Telemetry.Lines = _settings.KeepLines;
        _thresholds.Seconds = _settings.StuckSeconds;
        _thresholds.Distance = _settings.StuckDistance;
        _thresholds.GraceSeconds = _settings.LoadGraceSeconds;
        _thresholds.SeparationDistance = _settings.SeparationDistance;
        _thresholds.SeparationSeconds = _settings.SeparationSeconds;
        Telemetry.Cohesion = _settings.Cohesion;
        Telemetry.Hotspots = _settings.Hotspots;
        Telemetry.Session.LimitLines.Limit = _settings.LimitLineCap;
        Telemetry.Session.MoveLines.Limit = _settings.MoveLineCap;
        Telemetry.Session.SeparationLines.Limit = _settings.MoveLineCap;
        Telemetry.Session.Sample.Limit = _settings.SampleLines;
    }

    void Frame(ModFrame frame)
    {
        // The guards are read once every mod has initialized (the first frame), as the session's start.
        if (Telemetry.Session.GuardsAtStart is null)
        {
            Telemetry.Session.GuardsAtStart = EngineGuardsStatus.Read();
            _log(EngineGuardsStatus.Line(Telemetry.Session.GuardsAtStart));
        }

        // The walker fixes at the session's start (the first frame), then each time the session's game time enters a new 5-minute stretch.
        try
        {
            long stretch = Telemetry.Session.GameMinute / WalkerMinutes;
            if (stretch != _walkerStretch)
            {
                bool first = _walkerStretch < 0;
                _walkerStretch = stretch;
                var walkers = WalkerFixesStatus.Read().At(Telemetry.Session.GameMinute);
                Telemetry.Session.AddWalkerSnapshot(walkers);
                if (first) _log(WalkerFixesStatus.Line(walkers));
            }
        }
        catch
        {
            WalkerFixesStatus.Fault();
        }

        if (Stopwatch.GetElapsedTime(_lastWrite).TotalMinutes < AutoWriteMinutes) return;

        _lastWrite = Stopwatch.GetTimestamp();
        Task.Run(() => Write("every 10 minutes"));
    }

    /// <summary>Game minutes between two walker-fix snapshots.</summary>
    const int WalkerMinutes = 5;

    /// <summary>The 5-minute stretch of game time the last walker-fix snapshot was taken in; -1 before the first.</summary>
    long _walkerStretch = -1;

    void WriteAtExit()
    {
        if (Interlocked.Exchange(ref _exitWritten, 1) == 0) Write("game closed");
    }

    /// <summary>
    /// Writes the report; returns its path, or the error in words. Never throws.
    /// </summary>
    string Write(string origin)
    {
        try
        {
            string path = Report.Write(_folder, Telemetry.Session, ContextNow(origin));
            _lastWrite = Stopwatch.GetTimestamp();
            if (origin == "button") _log($"report written: {path}");
            return path;
        }
        catch (Exception e)
        {
            _log($"report not written: {e.GetType().Name}: {e.Message}");
            return $"not written: {e.Message}";
        }
    }

    internal static Report.Context ContextNow(string origin) => new(
        typeof(World).Assembly.GetName().Version?.ToString(3) ?? "?",
        typeof(Telemetry).Assembly.GetName().Version?.ToString(3) ?? "?",
        NavQuery.Stats, origin, EngineGuardsStatus.Read(), WalkerFixesStatus.Read().At(Telemetry.Session.GameMinute));

    string Summary()
    {
        var s = Telemetry.Session;
        return $"{s.Paths} path requests, {s.LimitHitPaths} at the search limit, {s.Count(MoveEvent.BlockedLimit) + s.Count(MoveEvent.ProvisionalLimit)} "
            + $"block limits, {s.Count(MoveEvent.OrderHeld)} orders held, {s.Count(MoveEvent.OrderDropped)} dropped, {s.Count(MoveEvent.Stuck)} stuck, "
            + $"{s.Separations} separations";
    }
}
