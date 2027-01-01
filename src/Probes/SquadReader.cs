using System.Reflection;
using System.Reflection.Emit;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using MeitouPathTelemetry.Core;

namespace MeitouPathTelemetry.Probes;

/// <summary>
/// Which squad route a path request carries (<c>PathRequest.Squad</c>, its <c>Plan</c> and how that plan went), read through small readers built
/// once at install. When the game's shape differs, <see cref="Why"/> says so and every request counts as <see cref="RouteKind.Other"/>; nothing else turns off.
/// </summary>
static class SquadReader
{
    static Func<PathRequest, object?>? s_squad;
    static Func<object, object?>? s_plan;
    static Func<object, bool>? s_alone, s_own;
    static Func<PathResult, bool>? s_goesOn;
    static Type? s_lead, s_follow;

    /// <summary>Why squad routes cannot be read; null when they can.</summary>
    public static string? Why { get; private set; } = "not prepared";

    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Prepare()
    {
        try
        {
            s_goesOn = typeof(PathResult).GetProperty("GoesOn", Any)?.GetMethod?.CreateDelegate<Func<PathResult, bool>>();
            var squad = typeof(PathRequest).GetProperty("Squad", Any)?.GetMethod;
            var plan = squad?.ReturnType.GetProperty("Plan", Any)?.GetMethod;
            const string group = "Meitou.Simulation.Movement.GroupTravel.";
            s_lead = typeof(PathRequest).Assembly.GetType(group + "LeadPlan");
            s_follow = typeof(PathRequest).Assembly.GetType(group + "FollowPlan");
            var alone = plan?.ReturnType.GetField("Alone", Any);
            var own = s_follow?.GetField("Own", Any);
            string? missing = squad is null ? "PathRequest.Squad" : plan is null ? "SquadRoute.Plan" : s_lead is null ? "LeadPlan" : s_follow is null ? "FollowPlan"
                : alone?.FieldType != typeof(bool) ? "RoutePlan.Alone" : own?.FieldType != typeof(bool) ? "FollowPlan.Own" : null;
            if (missing is not null)
            {
                Why = $"{missing} not in this version";
                return;
            }

            var dm = new DynamicMethod("SquadOf", typeof(object), [typeof(PathRequest)], typeof(PathRequest).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarga_S, (byte)0);
            il.Emit(OpCodes.Call, squad!);
            il.Emit(OpCodes.Ret);
            s_squad = dm.CreateDelegate<Func<PathRequest, object?>>();
            dm = new DynamicMethod("PlanOf", typeof(object), [typeof(object)], typeof(PathRequest).Module, skipVisibility: true);
            il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, squad!.ReturnType);
            il.Emit(OpCodes.Callvirt, plan!);
            il.Emit(OpCodes.Ret);
            s_plan = dm.CreateDelegate<Func<object, object?>>();
            s_alone = Flag(alone!);
            s_own = Flag(own!);
            Why = null;
        }
        catch (Exception e)
        {
            Why = $"{e.GetType().Name}: {e.Message}";
        }
    }

    /// <summary>Whether an answer without a path only says "keep walking the way you have" (a plan's answer, not a failure).</summary>
    public static bool GoesOn(PathResult path) => s_goesOn?.Invoke(path) ?? false;

    static Func<object, bool> Flag(FieldInfo field)
    {
        var dm = new DynamicMethod(field.Name, typeof(bool), [typeof(object)], typeof(PathRequest).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, field.DeclaringType!);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<object, bool>>();
    }

    /// <summary>The request's kind, and whether its plan let the walker go its own way (call it after the request was answered).</summary>
    public static (RouteKind Kind, bool OwnWay) Read(PathRequest request)
    {
        if (Why is not null) return (RouteKind.Other, false);
        if (s_squad!(request) is not { } squad) return (RouteKind.Alone, false);
        if (s_plan!(squad) is not { } plan) return (RouteKind.Shared, false);
        bool alone = s_alone!(plan);
        if (s_follow!.IsInstanceOfType(plan)) return (RouteKind.Follower, alone || s_own!(plan));
        return (s_lead!.IsInstanceOfType(plan) ? RouteKind.Leader : RouteKind.Other, alone);
    }
}
