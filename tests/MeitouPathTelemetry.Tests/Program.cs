using System.Globalization;
using MeitouPathTelemetry.Tests;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var checks = new Checks();
foreach (var (name, run) in CoreTests.All.Concat(StuckTests.All).Concat(GuardsTests.All).Concat(WalkerTests.All).Concat(CohesionTests.All).Concat(ProbeTests.All).Concat(ReportTests.All).Concat(ProjectTests.All).Concat(WhoTests.All))
{
    checks.Begin(name);
    try
    {
        run(checks);
    }
    catch (Exception e)
    {
        checks.Fail("threw " + e);
    }
}

Console.WriteLine($"{checks.Tests} tests, {checks.Passed} checks passed, {checks.Failed} failed");
return checks.Failed;

namespace MeitouPathTelemetry.Tests
{
    /// <summary>
    /// The runner's checks: each failure is printed with its test's name.
    /// </summary>
    sealed class Checks
    {
        string _test = "";

        public int Tests { get; private set; }
        public int Passed { get; private set; }
        public int Failed { get; private set; }

        public void Begin(string name)
        {
            _test = name;
            Tests++;
        }

        public void That(bool condition, string what, string? actual = null)
        {
            if (condition)
            {
                Passed++;
                return;
            }

            Fail(what + (actual is null ? "" : " (got " + actual + ")"));
        }

        public void Equal<T>(T expected, T actual, string what) =>
            That(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: {expected}", actual?.ToString());

        public void Near(double expected, double actual, double relative, string what) =>
            That(Math.Abs(actual - expected) <= Math.Abs(expected) * relative, $"{what}: {expected} within {relative:P0}", actual.ToString("0.####"));

        public void Fail(string what)
        {
            Failed++;
            Console.WriteLine($"FAIL {_test}: {what}");
        }
    }
}
