using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace PathBench;

/// <summary>
/// <c>PathBench</c>: the benchmark harness. Commands (run from anywhere; <c>--game</c> is a MeitouClient release folder):
/// <list type="bullet">
/// <item><c>survey --save &lt;quicksave folder&gt; [--at x,z]</c>: prints the leader, the towns and the gates round it (to pick scenario spots).</item>
/// <item><c>run --scenario &lt;name&gt; --save &lt;folder&gt; --out &lt;folder&gt; [--rep n] [--telemetry on|off]</c>: one run in this process.</item>
/// <item><c>all --save &lt;folder&gt; --out &lt;folder&gt; [--runs 5] [--scenarios a,b] [--modes off,on]</c>: every run, each in its own process, then
/// the spread.</item>
/// </list>
/// The save is always copied first (<see cref="SaveCopy"/>); the original is only read.
/// </summary>
static class Program
{
    static int Main(string[] args)
    {
        string game = Options.Value(args, "--game") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local/share/Meitou/versions/0.61.0");
        game = Path.GetFullPath(game);
        Environment.SetEnvironmentVariable("PATHBENCH_GAME", game);
        // The game's assemblies are not copied next to the harness: they load from the release folder, as the game loads them.
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string path = Path.Combine(game, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        return Run(args, game);
    }

    /// <summary>
    /// Kept out of <see cref="Main"/> so no game type is bound before the resolver is in place.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(string[] args, string game)
    {
        if (args.Length == 0) return Usage();

        // The game's tools find the install (and the navmesh cache) from the release folder.
        Directory.SetCurrentDirectory(game);
        return args[0] switch
        {
            "survey" => Survey.Run(args, game),
            "run" => Bench.RunOne(args, game),
            "all" => Driver.RunAll(args, game),
            _ => Usage(),
        };
    }

    static int Usage()
    {
        Console.Error.WriteLine("PathBench survey|run|all --save <quicksave folder> [--out <folder>] [--game <MeitouClient folder>] ... (README \"Benchmark\")");
        return 2;
    }
}

/// <summary>
/// Command-line options.
/// </summary>
static class Options
{
    public static string? Value(string[] args, string name)
    {
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    public static string Require(string[] args, string name) =>
        Value(args, name) ?? throw new ArgumentException($"{name} is required");
}

/// <summary>
/// Copies a save folder to a fresh folder (never the original), and refuses a destination inside the source.
/// </summary>
static class SaveCopy
{
    public static string Make(string source, string workRoot, string name)
    {
        source = Path.GetFullPath(source);
        if (!File.Exists(Path.Combine(source, "quick.save"))) throw new ArgumentException($"{source} holds no quick.save");

        string target = Path.GetFullPath(Path.Combine(workRoot, name));
        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.Ordinal) || target == source)
            throw new ArgumentException("the work folder must not be inside the save");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Copy(source, target);
        return target;
    }

    static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string dir in Directory.GetDirectories(from)) Copy(dir, Path.Combine(to, Path.GetFileName(dir)));
    }
}
