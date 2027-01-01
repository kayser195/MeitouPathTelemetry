using System.Reflection;
using System.Text.Json;
using Meitou.Data.Fcs;
using Meitou.Modding;

namespace MeitouPathTelemetry.Tests;

/// <summary>
/// The settings page's declarations and the mod's files: the .mod, meitou.json and the versions.
/// </summary>
static class ProjectTests
{
    static string Root
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MeitouPathTelemetry.csproj"))) dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("project root");
        }
    }

    public static readonly (string Name, Action<Checks> Run)[] All =
    [
        ("settings: defaults are on, counting, 10 s and 20 units, 100 lines each, cohesion 120 units for 8 s, 20 s grace, hotspots and 100 sampled", c =>
        {
            var s = new TelemetrySettings();
            c.That(s.Collect, "collect on");
            c.That(s.KeepLines, "event lines on");
            c.Equal(10f, s.StuckSeconds, "stuck seconds");
            c.Equal(20f, s.StuckDistance, "stuck distance");
            c.Equal(100, s.LimitLineCap, "limit lines");
            c.Equal(100, s.MoveLineCap, "move lines");
            c.That(s.Cohesion, "cohesion on");
            c.Equal(120f, s.SeparationDistance, "separation distance");
            c.Equal(8f, s.SeparationSeconds, "separation seconds");
            c.Equal(20f, s.LoadGraceSeconds, "load grace");
            c.That(s.Hotspots, "hotspots on");
            c.Equal(100, s.SampleLines, "sampled lines");
        }),
        ("settings: every number has a range holding its default; VisibleWhen names a bool; the button is an Action", c =>
        {
            var s = new TelemetrySettings();
            foreach (var p in typeof(TelemetrySettings).GetProperties())
            {
                if (p.GetCustomAttribute<SettingAttribute>() is not { } a) continue;

                if (p.PropertyType == typeof(int) || p.PropertyType == typeof(float))
                {
                    double v = Convert.ToDouble(p.GetValue(s));
                    c.That(!double.IsNaN(a.Min) && !double.IsNaN(a.Max) && a.Min <= v && v <= a.Max, $"{p.Name} range holds {v}");
                }
                if (a.VisibleWhen is { Length: > 0 } when)
                    c.That(typeof(TelemetrySettings).GetProperty(when)?.PropertyType == typeof(bool), $"{p.Name} VisibleWhen {when}");
                c.That(p.PropertyType == typeof(Action) || p.CanWrite, $"{p.Name} is a button or settable");
            }
            c.That(typeof(TelemetrySettings).GetProperty(nameof(TelemetrySettings.WriteNow))!.PropertyType == typeof(Action), "Write report is a button");
        }),
        ("settings: MeitouClient's own settings page accepts them (the check a game start runs)", c =>
        {
            var ctor = typeof(ModSettingsGroup).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, [typeof(string), typeof(string), typeof(object)]);
            c.That(ctor is not null, "ModSettingsGroup(string, string, object) found");
            if (ctor is null) return;

            try
            {
                var group = (ModSettingsGroup)ctor.Invoke(["MeitouPathTelemetry", "Path telemetry", new TelemetrySettings()]);
                c.That(group.Settings.Count >= 9, "all settings on the page", group.Settings.Count.ToString());
            }
            catch (TargetInvocationException e)
            {
                c.Fail("refused: " + e.InnerException?.Message);
            }
        }),
        ("the .mod: FCS type 17, no records, header version 8, author kayser195, a plain description", c =>
        {
            string? m0 = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "meitou.json"))).RootElement.GetProperty("gameVersion").GetString();
            var file = FcsReader.ReadFile(Path.Combine(Root, "MeitouPathTelemetry.mod"));
            c.Equal(FcsFileType.V17, file.FileType, "type 17");
            c.Equal(0, file.Records.Count, "no records");
            c.Equal(8, file.Version, "header version 8 (0.5.0)");
            c.That(file.Description.Contains("gate-code pass") && !file.Description.Contains("engine guards"), "mentions the gate pass, not the guards");
            c.That(file.Description.Contains("who asks") && file.Description.Contains("queue"), "mentions who asks and the queue (0.4.0)");
            c.Equal("kayser195", file.Author, "author");
            c.That(file.Description.Contains("changes nothing"), "says it changes nothing");
            c.That(file.Description.Contains("requires MeitouClient 0.61.0 or later") && m0 == ">=0.61.0", "names the version it needs, as meitou.json");
            c.That(file.Description.Contains("Multiplayer"), "multiplayer note");
            c.That(file.Description.Contains("walker fixes") && file.Description.Contains("5-game-minute"), "mentions the walker fixes (0.4.2)");
            c.That(file.Description.Contains("squad"), "mentions squad cohesion");
            c.That(!File.Exists(Path.Combine(Root, "_MeitouPathTelemetry.info")), "no .info yet");
        }),
        ("meitou.json, the project and the DLL agree", c =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "meitou.json")));
            var m = doc.RootElement;
            c.Equal("MeitouPathTelemetry", m.GetProperty("id").GetString(), "id");
            c.Equal(9, m.GetProperty("apiVersion").GetInt32(), "api 9");
            c.Equal("MeitouPathTelemetry.TelemetryMod", m.GetProperty("entry").GetString(), "entry");
            c.That(typeof(TelemetryMod).FullName == m.GetProperty("entry").GetString(), "entry type exists");
            string version = m.GetProperty("version").GetString()!;
            c.That(File.ReadAllText(Path.Combine(Root, "MeitouPathTelemetry.csproj")).Contains($"<Version>{version}</Version>"), "project version " + version);
            c.Equal(version, typeof(TelemetryMod).Assembly.GetName().Version?.ToString(3), "DLL version");
            c.Equal(Core.Telemetry.ModName, m.GetProperty("id").GetString(), "the name constant matches the id");
            c.Equal("0.5.0", version, "version 0.5.0");
            c.Equal(7, Core.Report.Format, "report format 7");
        }),
    ];
}
