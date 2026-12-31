using System.Numerics;
using Meitou.Data.World;

namespace PathBench;

/// <summary>
/// <c>survey</c>: what a scenario's spots are picked from: the leader, the towns by distance, and the town gates round the loaded zones.
/// </summary>
static class Survey
{
    public static int Run(string[] args, string game)
    {
        string out_ = Options.Value(args, "--out") ?? Path.Combine(Path.GetTempPath(), "pathbench");
        Vector2? at = Options.Value(args, "--at") is { } s ? Bench.Spot(s) : null;
        string save = SaveCopy.Make(Options.Require(args, "--save"), Path.Combine(out_, "work"), "survey");
        using var probe = ProbeHandle.Load(game, save, stream: false, at);
        probe.Tick(300);

        var leader = probe.LeaderSlot() is { } l ? probe.World.Characters.Next[l].Position : Vector3.Zero;
        Console.WriteLine(FormattableString.Invariant($"leader at {leader.X:0}, {leader.Y:0}, {leader.Z:0} (zone {WorldLayout.ZoneOf(leader.X, leader.Z)})"));

        Console.WriteLine("towns by distance:");
        foreach (var town in probe.Levels.Towns()
                     .Select(t => (t, Name: probe.Db.Find(t.TownId)?.Name ?? t.TownId, D: Vector2.Distance(new(t.Position.X, t.Position.Z), new(leader.X, leader.Z))))
                     .OrderBy(t => t.D).Take(40))
            Console.WriteLine(FormattableString.Invariant($"  {town.D,7:0}  {town.Name}  at {town.t.Position.X:0}, {town.t.Position.Y:0}, {town.t.Position.Z:0}"));

        Console.WriteLine("gates (squads posted at a town gate):");
        var seen = new HashSet<string>();
        foreach (var squad in probe.World.Squads.All)
        {
            if (squad.Ai?.Gate is not { } gate || !seen.Add(gate.Building.Key.ToString())) continue;

            float d = Vector2.Distance(new(gate.Door.X, gate.Door.Z), new(leader.X, leader.Z));
            Console.WriteLine(FormattableString.Invariant(
                $"  {d,7:0}  door {gate.Door.X:0}, {gate.Door.Y:0}, {gate.Door.Z:0} out {gate.Out.X:0.00}, {gate.Out.Y:0.00} squad '{squad.Name}' gate {gate.Building.Key}"));
        }

        Console.WriteLine("large races (pathfind footprint radius > 6) and records that use them:");
        var db = probe.Db;
        var big = db.OfType(Meitou.Data.Fcs.FcsRecordType.Race).Where(r => r.GetFloat("pathfind footprint radius", 4) > 6)
            .ToDictionary(r => r.StringId, r => (r.Name, Radius: r.GetFloat("pathfind footprint radius", 4)));
        foreach (var type in new[] { Meitou.Data.Fcs.FcsRecordType.AnimalCharacter, Meitou.Data.Fcs.FcsRecordType.Character })
            foreach (var rec in db.OfType(type))
                foreach (var race in rec.GetReferences("race"))
                    if (big.TryGetValue(race.TargetStringId, out var r))
                        Console.WriteLine(FormattableString.Invariant($"  {r.Radius,5:0.#}  {r.Name,-24} {type,-16} '{rec.StringId}' {rec.Name}"));

        return 0;
    }
}
