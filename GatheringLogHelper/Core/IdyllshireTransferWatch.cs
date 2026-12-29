using System.Numerics;

namespace GatheringLogHelper.Core;

internal enum TransferStep { None, Approach, RouteToCrystal, Pending, Retry, Skip }

internal readonly record struct TransferStatus(bool GbrBusy, bool? LifestreamBusy, bool? MovementPending, bool MenuOpen,
    bool CanApproach = false)
{
    internal string? BlockReason => MenuOpen ? "水晶菜单尚未关闭" :
        GbrBusy ? "等待GBR任务" :
        LifestreamBusy == true ? "等待Lifestream任务" :
        LifestreamBusy == null ? "无法读取 Lifestream 状态" :
        MovementPending != false ? "尚未确认寻路已停止" : null;
}

// GBR paths to the crystal's centre beyond 10 yalms and hands off to Lifestream inside.
// Either side of that boundary can stall. Only a change of territory confirms the transfer.
internal sealed class IdyllshireTransferWatch
{
    internal const uint Hinterlands = 399;
    internal const int Delay = 15_000;
    internal const int MaxFailures = 3;
    internal const float Radius = 10;
    internal const float NearRadius = 8, ApproachRadius = 20;
    internal const int SampleInterval = 200, MaxApproaches = 2;
    private const int IdleApproachDelay = 1000, StalledPathDelay = 3000;
    internal static int RetryDelay(float distance) => distance > ApproachRadius ? 5000 : Delay;

    private long? since, retrySince;
    private long lastSample;
    private Vector3 anchor;
    private bool reportedPending, wasIdle, couldApproach;
    internal int Failures { get; private set; }
    internal int Approaches { get; private set; }
    internal int GroundRoutes { get; private set; }
    internal bool Watching => since.HasValue;

    internal static bool Applies(uint here, uint destination) => here == 478 && destination == Hinterlands;

    // An interrupted observation (even a loading screen) does not grant a fresh
    // retry budget. The controller creates a new watch for each dispatched station.
    internal void Interrupt()
    {
        since = retrySince = null;
        reportedPending = wasIdle = couldApproach = false;
    }

    internal TransferStep Observe(long now, Vector3 position, float distance, TransferStatus status)
    {
        if (!float.IsFinite(distance) || distance < 0 || !float.IsFinite(position.LengthSquared()))
        {
            Interrupt();
            return TransferStep.None;
        }

        if (since == null || now < lastSample || now - lastSample > 4 * SampleInterval ||
            Vector3.DistanceSquared(anchor, position) >= .5f * .5f)
        {
            Interrupt();
            since = now;
            anchor = position;
        }
        lastSample = now;

        // Outside the plaza, use only a mesh route after the original path
        // has stopped. Save the short-step budget for the final 8–20 m.
        bool distant = distance > ApproachRadius;
        bool approach = status.CanApproach && distance > NearRadius && (distant
            ? status.MovementPending == false && GroundRoutes < MaxApproaches
            : status.MovementPending != null && Approaches < MaxApproaches);

        // GBR repeatedly tries to path to the elevated crystal. Short bursts of
        // planning are not movement. Keep the position timer but require two
        // fresh clear samples before acting, and never retry over a live path.
        if (distance > Radius && !status.CanApproach || status.MovementPending == true && !approach)
        {
            // Repeated attempts at the same unreachable centre must not
            // reset the timeout forever. Actual movement resets it above.
            if (distance <= Radius || status.MovementPending != true) retrySince = null;
            couldApproach = wasIdle = reportedPending = false;
            return TransferStep.None;
        }
        retrySince ??= now;

        // Queue activity is not proof of arrival. Keep timing while either plugin
        // is busy, but require two clear samples before touching the current task.
        bool clear = approach && !status.MenuOpen && !status.GbrBusy && status.LifestreamBusy == false;
        bool idle = status.BlockReason == null;
        bool confirmedIdle = wasIdle && idle;
        // A failed path leaves GBR waiting for its retry. Only shorten the
        // delay when there is no live movement to interrupt.
        int approachDelay = confirmedIdle ? IdleApproachDelay : StalledPathDelay;
        if (couldApproach && clear && (!distant || confirmedIdle) && now - since >= approachDelay)
        {
            Interrupt();
            if (distant)
            {
                GroundRoutes++;
                return TransferStep.RouteToCrystal;
            }
            Approaches++;
            return TransferStep.Approach;
        }
        couldApproach = clear;
        wasIdle = idle;
        if (now - retrySince < RetryDelay(distance)) return TransferStep.None;
        if (!confirmedIdle)
        {
            if (reportedPending || idle) return TransferStep.None;
            reportedPending = true;
            return TransferStep.Pending;
        }

        since = retrySince = now;
        anchor = position;
        reportedPending = false;
        return ++Failures >= MaxFailures ? TransferStep.Skip : TransferStep.Retry;
    }
}
