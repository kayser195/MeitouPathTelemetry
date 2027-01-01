namespace MeitouPathTelemetry.Core;

/// <summary>How the path service answers a request: for the walker alone, or through the squad routes, where a group shares one plan.</summary>
enum RouteKind
{
    /// <summary>No squad route: the walker's own search.</summary>
    Alone,
    /// <summary>A squad route without a plan (an order to a group): one path found once, each walker joined to it.</summary>
    Shared,
    /// <summary>A plan's leader: it finds the way.</summary>
    Leader,
    /// <summary>A plan's follower: it joins the leader's way.</summary>
    Follower,
    /// <summary>Another plan, such as a shortcut (or, when squad routes cannot be read, every request).</summary>
    Other,
}

/// <summary>
/// The requests the path service answered, by <see cref="RouteKind"/>: how many, their searches, polygons and time, and how often a plan's
/// walker went its own way after all. Written by path threads (<see cref="Interlocked"/>).
/// </summary>
sealed class SquadRoutes
{
    public readonly record struct Counts(long Requests, long Searches, long Polygons, long Ticks, long OwnWay, long NoPath);

    static readonly int Kinds = Enum.GetValues<RouteKind>().Length;
    readonly long[] _n = new long[Kinds * 6];

    public void Record(RouteKind kind, int searches, long polygons, long ticks, bool ownWay, bool noPath)
    {
        int at = (int)kind * 6;
        Interlocked.Increment(ref _n[at]);
        Interlocked.Add(ref _n[at + 1], searches);
        Interlocked.Add(ref _n[at + 2], polygons);
        Interlocked.Add(ref _n[at + 3], ticks);
        if (ownWay) Interlocked.Increment(ref _n[at + 4]);
        if (noPath) Interlocked.Increment(ref _n[at + 5]);
    }

    public Counts Of(RouteKind kind)
    {
        int at = (int)kind * 6;
        long N(int i) => Interlocked.Read(ref _n[at + i]);
        return new(N(0), N(1), N(2), N(3), N(4), N(5));
    }

    public long Requests => Enum.GetValues<RouteKind>().Sum(k => Of(k).Requests);

    public void Clear() => Array.Clear(_n);
}
