using System.Numerics;

namespace GatheringLogHelper.Core;

internal enum TransferStep { None, Pending, Retry, Skip }

internal readonly record struct TransferStatus(bool GbrBusy, bool? LifestreamBusy, bool? MovementPending, bool MenuOpen)
{
    internal string? BlockReason => MenuOpen ? "水晶菜单尚未关闭" :
        GbrBusy ? "等待GBR任务" :
        LifestreamBusy == true ? "等待Lifestream任务" :
        LifestreamBusy == null ? "无法读取 Lifestream 状态" :
        MovementPending != false ? "尚未确认寻路已停止" : null;
}

// GBR stops pathing at the aetheryte. Only a change of territory confirms the transfer.
internal sealed class IdyllshireTransferWatch
{
    internal const uint Hinterlands = 399;
    internal const int Delay = 15_000;
    internal const int MaxFailures = 3;
    internal const float Radius = 10;

    private long? since;
    private long lastSample;
    private Vector3 anchor;
    private bool reportedPending, wasIdle;
    internal int Failures { get; private set; }
    internal bool Watching => since.HasValue;

    internal static bool Applies(uint here, uint destination) => here == 478 && destination == Hinterlands;

    // An interrupted observation (even a loading screen) does not grant a fresh
    // retry budget. The controller creates a new watch for each dispatched station.
    internal void Interrupt()
    {
        since = null;
        reportedPending = wasIdle = false;
    }

    internal TransferStep Observe(long now, Vector3 position, float distance, TransferStatus status)
    {
        if (status.MovementPending == true || distance is not (>= 0 and <= Radius) ||
            !float.IsFinite(position.LengthSquared()))
        {
            Interrupt();
            return TransferStep.None;
        }

        if (since == null || now < lastSample || now - lastSample > 2000 ||
            Vector3.DistanceSquared(anchor, position) >= 1.5f * 1.5f)
        {
            Interrupt();
            since = now;
            anchor = position;
        }
        lastSample = now;

        // Queue activity is not proof of arrival. Keep timing while either plugin
        // is busy, but require two clear samples before touching the current task.
        bool idle = status.BlockReason == null;
        bool confirmedIdle = wasIdle && idle;
        wasIdle = idle;
        if (now - since < Delay) return TransferStep.None;
        if (!confirmedIdle)
        {
            if (reportedPending || idle) return TransferStep.None;
            reportedPending = true;
            return TransferStep.Pending;
        }

        since = now;
        anchor = position;
        reportedPending = false;
        return ++Failures >= MaxFailures ? TransferStep.Skip : TransferStep.Retry;
    }
}
