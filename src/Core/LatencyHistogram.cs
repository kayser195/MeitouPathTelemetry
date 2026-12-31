using System.Diagnostics;

namespace MeitouPathTelemetry.Core;

/// <summary>
/// A lock-free histogram of durations: count, sum and maximum are exact; percentiles come from log-spaced buckets, 8 per doubling, so a
/// percentile is within about 4.5 % of the true value (the bucket's geometric middle, clamped to the exact maximum). Every member may be called
/// from any thread at once; <see cref="Record"/> allocates nothing.
/// </summary>
sealed class LatencyHistogram
{
    /// <summary>
    /// Buckets per doubling of the duration.
    /// </summary>
    public const int PerDoubling = 8;

    /// <summary>
    /// The lower edge of bucket 1 in microseconds; bucket 0 holds everything shorter.
    /// </summary>
    public const double FloorMicros = 1;

    /// <summary>
    /// Number of buckets: 1 µs up to 2^28 µs (about 4.5 minutes), then one overflow bucket.
    /// </summary>
    public const int Buckets = 28 * PerDoubling + 2;

    readonly long[] _buckets = new long[Buckets];
    long _count, _sumTicks, _maxTicks;

    /// <summary>
    /// How many durations were recorded.
    /// </summary>
    public long Count => Interlocked.Read(ref _count);

    /// <summary>
    /// The longest, in milliseconds (0 when empty).
    /// </summary>
    public double MaxMs => ToMs(Interlocked.Read(ref _maxTicks));

    /// <summary>
    /// The mean, in milliseconds (0 when empty).
    /// </summary>
    public double MeanMs
    {
        get
        {
            long n = Count;
            return n == 0 ? 0 : ToMs(Interlocked.Read(ref _sumTicks)) / n;
        }
    }

    /// <summary>
    /// The total, in milliseconds.
    /// </summary>
    public double SumMs => ToMs(Interlocked.Read(ref _sumTicks));

    /// <summary>
    /// Records one duration in <see cref="Stopwatch"/> ticks.
    /// </summary>
    public void Record(long ticks)
    {
        if (ticks < 0) ticks = 0;
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _sumTicks, ticks);
        long max = Volatile.Read(ref _maxTicks);
        while (ticks > max)
        {
            long seen = Interlocked.CompareExchange(ref _maxTicks, ticks, max);
            if (seen == max) break;
            max = seen;
        }

        Interlocked.Increment(ref _buckets[BucketOf(ToMicros(ticks))]);
    }

    /// <summary>
    /// The bucket of a duration in microseconds.
    /// </summary>
    public static int BucketOf(double micros)
    {
        if (!(micros >= FloorMicros)) return 0;
        int b = 1 + (int)(Math.Log2(micros / FloorMicros) * PerDoubling);
        return Math.Min(b, Buckets - 1);
    }

    /// <summary>
    /// The geometric middle of bucket <paramref name="b"/> in microseconds.
    /// </summary>
    public static double MiddleMicros(int b) => b == 0 ? FloorMicros / 2 : FloorMicros * Math.Pow(2, (b - 1 + 0.5) / PerDoubling);

    /// <summary>
    /// The <paramref name="p"/> quantile (0..1) in milliseconds, nearest-rank over the buckets; 0 when empty.
    /// </summary>
    public double PercentileMs(double p)
    {
        long n = Count;
        if (n == 0) return 0;

        long rank = Math.Max(1, (long)Math.Ceiling(Math.Clamp(p, 0, 1) * n));
        long seen = 0;
        for (int b = 0; b < Buckets; b++)
        {
            seen += Interlocked.Read(ref _buckets[b]);
            if (seen >= rank) return Math.Min(MiddleMicros(b) / 1000, MaxMs);
        }

        return MaxMs;
    }

    /// <summary>
    /// Clears everything (not atomic with concurrent recording: for a new session).
    /// </summary>
    public void Clear()
    {
        Array.Clear(_buckets);
        Interlocked.Exchange(ref _count, 0);
        Interlocked.Exchange(ref _sumTicks, 0);
        Interlocked.Exchange(ref _maxTicks, 0);
    }

    /// <summary>
    /// Stopwatch ticks to milliseconds.
    /// </summary>
    public static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Stopwatch ticks to microseconds.
    /// </summary>
    public static double ToMicros(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Milliseconds to Stopwatch ticks.
    /// </summary>
    public static long FromMs(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);
}
