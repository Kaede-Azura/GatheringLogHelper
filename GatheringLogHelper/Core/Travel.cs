using System.Numerics;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

// Durations here are real seconds. Map centres are hints, never proof that a node is open.
internal sealed record Trip(int Travel, int Gathering, int SecondsLeft, long ClosesAt)
{
    public int Required => Travel + Gathering;
    public bool TooLate => SecondsLeft <= Required;
    public static int Seconds(int etMinutes) => (int)(etMinutes * 4200L / 1440);

    public static Trip Estimate(Route route, World world, long now)
    {
        var n = route.Node;
        int travel = n.TerritoryId != world.Territory ? 55 :
            world.DistanceTo(n) is { } distance ? 5 + (int)Math.Ceiling(distance / 14f) : 30;
        if (world.Job != n.Job || world.ChangingEquipment) travel += 5;

        // Reserve interaction / latency margin and count a prime + variant as one slot.
        int gather = 8 + (route.Targets.Any(t => !route.IsExtra(t) && t.Hidden) ? 3 : 0);
        foreach (var target in route.Targets)
        {
            if (route.IsExtra(target) || target.ItemId == route.Sublime?.Source.ItemId) continue;
            gather += target.Sublime ? 22 : target.Collectable ? 9 : 3;
        }
        // The current ET minute may already be at its last instant.
        int remaining = Seconds(Math.Max(0, route.MinutesLeft - 1));
        return new(travel, gather, remaining, now + remaining * 1000L);
    }
}

internal enum ClosureState { Wait, Closed, Unsafe }

// The trip estimate intentionally rounds down. It can start a short observation
// period, but only the actual ET schedule AND a closed client interaction end it.
internal sealed record TimedClosure(long StartedAt, bool UnconfirmedSkill = false)
{
    internal const int Timeout = 6000;

    internal static bool NearEnd(Route route, long now) =>
        route is { Node.Kind: NodeKind.Timed, Node.Windows.Count: > 0, OpensIn: 0,
            MinutesLeft: > 0, Trip: { TooLate: false } trip } &&
        now - trip.ClosesAt is >= -1000 and <= 10000;

    internal ClosureState Check(Route route, long now, int et, bool interacting, bool interrupted)
    {
        if (interrupted || now < StartedAt || now - StartedAt >= Timeout || !NearEnd(route, StartedAt))
            return ClosureState.Unsafe;
        if (et < 0 || interacting || Routes.Left(route.Node, et) > 0)
            return ClosureState.Wait;
        return ClosureState.Closed;
    }
}

internal enum RecoveryStep { None, Jump, Ascend, Turn, Skip }

// One watch per dispatched route. Only time spent on an active path counts.
internal sealed class NavigationWatch
{
    internal const int MaxAttempts = 3;
    internal const int Delay = 5000;
    private uint zone;
    private long? since;
    private long lastSample;
    private Vector3 anchor;
    private Vector2 obstruction;
    internal int Attempts { get; private set; }

    internal RecoveryStep Observe(long now, uint territory, Vector3 position, bool navigating, bool flying)
    {
        if (territory != 0 && territory != zone)
        {
            zone = territory;
            Attempts = 0;
            since = null;
        }
        if (!navigating || territory == 0 || !float.IsFinite(position.LengthSquared()))
        {
            since = null;
            return RecoveryStep.None;
        }

        // A jump or an assisted climb is not proof that the route is clear.
        var horizontal = new Vector2(position.X, position.Z);
        if (Attempts > 0 && Vector2.DistanceSquared(horizontal, obstruction) >= 8 * 8)
            Attempts = 0;
        if (since == null || now < lastSample || now - lastSample > 2000 ||
            Vector3.DistanceSquared(position, anchor) >= 1.5f * 1.5f)
        {
            anchor = position;
            since = now;
        }
        lastSample = now;
        if (now - since < Delay) return RecoveryStep.None;
        since = now;
        anchor = position;
        if (Attempts >= MaxAttempts) return RecoveryStep.Skip;
        ++Attempts;
        if (Attempts > 1) return RecoveryStep.Turn;
        obstruction = horizontal;
        return flying ? RecoveryStep.Ascend : RecoveryStep.Jump;
    }
}

internal sealed class ArrivalWatch
{
    private long? missingSince;
    private bool approached;

    // Stop considering the schedule once the interaction starts. Never close a gathering window here.
    public string? Check(Route route, long now, bool interacting, bool nearArea, bool livePoint)
    {
        if (route.Trip is not { } trip || interacting)
        {
            missingSince = null;
            return null;
        }
        if (now >= trip.ClosesAt) return "限时窗口已结束";
        if (livePoint)
        {
            approached = true;
            missingSince = null;
            return null;
        }
        if (nearArea || approached)
        {
            missingSince ??= now;
            if (now - missingSince >= 6000) return "到达后未找到可交互的采集点";
        }
        else missingSince = null;
        return null;
    }
}
