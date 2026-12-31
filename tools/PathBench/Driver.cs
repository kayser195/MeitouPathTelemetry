using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PathBench;

/// <summary>
/// <c>all</c>: every scenario <c>--runs</c> times per mode (telemetry off and on), each run in its own process (a fresh JIT, fresh statics, the
/// engine's process-wide counters from zero), the modes interleaved run by run so drift in the machine falls on both alike. Then the spread of
/// each number over the runs, and the telemetry's overhead (on against off).
/// </summary>
static class Driver
{
    /// <summary>
    /// The numbers compared run to run (scenario-wide ones first, then per class).
    /// </summary>
    static readonly string[] Metrics =
    [
        "tickMeanMs", "tickP99Ms", "tickMaxMs", "paths", "pathMeanMs", "failed", "provisional", "searches", "expanded", "limitHits", "submitted",
        "short_n", "short_meanMs", "short_p50Ms", "short_p99Ms", "short_maxMs",
        "mid_n", "mid_meanMs", "mid_p50Ms", "mid_p99Ms", "mid_maxMs",
        "long_n", "long_meanMs", "long_p50Ms", "long_p99Ms", "long_maxMs",
        "walkersMoved", "walkersArrived", "walkerMeanGapLeft", "maxSpread", "endSpread", "separations", "secondsAway", "leaderArrivedSeconds",
        "regroupSeconds", "membersWithin", "telemetrySeparations", "samplerMsPerTick", "samplerMaxMs", "gc0", "gc1", "gc2", "gcPauseMs", "allocatedKB",
    ];

    public static int RunAll(string[] args, string game)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string save = Path.GetFullPath(Options.Require(args, "--save"));
        string outDir = Path.GetFullPath(Options.Require(args, "--out"));
        int runs = int.Parse(Options.Value(args, "--runs") ?? "5");
        var scenarios = (Options.Value(args, "--scenarios") ?? string.Join(",", Bench.Scenarios.Select(s => s.Name))).Split(',');
        var modes = (Options.Value(args, "--modes") ?? "off,on").Split(',');
        Directory.CreateDirectory(outDir);
        string self = typeof(Driver).Assembly.Location;

        foreach (string scenario in scenarios)
            for (int rep = 1; rep <= runs; rep++)
                foreach (string mode in modes)
                {
                    var clock = Stopwatch.StartNew();
                    int code = Child(self, ["run", "--scenario", scenario, "--rep", rep.ToString(), "--telemetry", mode, "--save", save, "--out", outDir,
                        "--game", game], Path.Combine(outDir, "runs", $"{scenario}-{mode}-{rep}.log"));
                    Console.WriteLine($"{scenario} {mode} {rep}: exit {code} in {clock.Elapsed.TotalSeconds:0} s");
                }

        Summarize(outDir);
        return 0;
    }

    static int Child(string dll, string[] args, string log)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(dll);
        foreach (string a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var output = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        p.WaitForExit();
        File.WriteAllText(log, output.ToString());
        return p.ExitCode;
    }

    /// <summary>
    /// Reads every run's result.json and writes summary.csv (one row per scenario, mode and number: mean, min, max, spread) and summary.md.
    /// The spread is the largest distance of a run from the mean, in percent of the mean.
    /// </summary>
    public static void Summarize(string outDir)
    {
        var results = Directory.GetDirectories(Path.Combine(outDir, "runs"))
            .Select(d => Path.Combine(d, "result.json")).Where(File.Exists)
            .Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()).ToList();
        var csv = new StringBuilder("scenario,mode,metric,runs,mean,min,max,spreadPercent\n");
        var md = new StringBuilder();
        foreach (var byScenario in results.GroupBy(r => r.GetProperty("scenario").GetString()!))
        {
            md.AppendLine($"## {byScenario.Key}\n");
            md.AppendLine("| number | mode | runs | mean | min | max | spread ± % |");
            md.AppendLine("|---|---|---|---|---|---|---|");
            foreach (string metric in Metrics)
                foreach (var byMode in byScenario.GroupBy(r => r.GetProperty("telemetry").GetBoolean() ? "on" : "off").OrderBy(g => g.Key))
                {
                    var values = byMode.Where(r => r.TryGetProperty(metric, out _)).Select(r => r.GetProperty(metric).GetDouble()).ToList();
                    if (values.Count == 0) continue;
                    double mean = values.Average(), spread = mean == 0 ? 0 : values.Max(v => Math.Abs(v - mean)) / Math.Abs(mean) * 100;
                    csv.AppendLine(FormattableString.Invariant($"{byScenario.Key},{byMode.Key},{metric},{values.Count},{mean:0.####},{values.Min():0.####},{values.Max():0.####},{spread:0.0}"));
                    md.AppendLine(FormattableString.Invariant($"| {metric} | {byMode.Key} | {values.Count} | {mean:0.###} | {values.Min():0.###} | {values.Max():0.###} | {spread:0.0} |"));
                }
            md.AppendLine();
            Overhead(byScenario.ToList(), md);
        }

        File.WriteAllText(Path.Combine(outDir, "summary.csv"), csv.ToString());
        File.WriteAllText(Path.Combine(outDir, "summary.md"), md.ToString());
        Console.WriteLine(md.ToString());
    }

    static void Overhead(List<JsonElement> runs, StringBuilder md)
    {
        double Mean(string mode, string metric) => runs.Where(r => (r.GetProperty("telemetry").GetBoolean() ? "on" : "off") == mode)
            .Select(r => r.GetProperty(metric).GetDouble()).DefaultIfEmpty(double.NaN).Average();

        foreach (string metric in new[] { "tickMeanMs", "tickP99Ms", "pathMeanMs", "short_meanMs", "short_p50Ms", "gcPauseMs", "allocatedKB" })
        {
            double off = Mean("off", metric), on = Mean("on", metric);
            if (double.IsNaN(off) || double.IsNaN(on) || off == 0) continue;
            md.AppendLine(FormattableString.Invariant($"overhead {metric}: off {off:0.0000}, on {on:0.0000}, {(on - off) / off * 100:+0.0;-0.0} %  "));
        }
        md.AppendLine();
    }
}
