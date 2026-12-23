using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Services;

internal sealed partial class RunController
{
    public RepairStatus? RepairInfo { get; private set; }
    public string? RepairNotice { get; private set; }

    private RepairPolicy repairPolicy;
    private RepairService? repair;
    private bool checkAfterJobChange;
    private Vector3? repairPosition;
    private (uint Job, long Until, string Reason)? deferredRepair;

    private void ClearRepair()
    {
        repairWindow.Reset(); // Never click or close a dialog on stop, unload or character change.
        repair = null;
        repairPosition = null;
        checkAfterJobChange = false;
        deferredRepair = null;
        RepairNotice = null;
    }

    private RepairSnapshot? ReadRepair(InventorySnapshot? bags = null)
    {
        bags ??= inventory.Capture();
        if (bags == null || equipment.Read(bags) is not { } gear) return null;
        return new(player.ClassJob.RowId, client.TerritoryType, bags, gear);
    }

    private bool ReportRepair(RepairDecision decision)
    {
        if (decision.Action == RepairAction.Stop)
        {
            Stop(decision.Message + "，已停止。请修理装备后重新开始。");
            return true;
        }
        string? warning = decision.Action == RepairAction.Warn ? decision.Message : null;
        if (warning != null && warning != RepairNotice) Note(warning, EventKind.Issue);
        RepairNotice = warning;
        return false;
    }

    private RepairDecision DecideRepair(RepairSnapshot? snapshot)
    {
        RepairInfo = snapshot?.Gear;
        string? reason = deferredRepair is { } skip && skip.Job == snapshot?.Job && Now < skip.Until
            ? skip.Reason : null;
        return repairPolicy.Evaluate(RepairInfo, reason);
    }

    // For a GBR-managed job change only inspect the new equipment. If it needs repair,
    // give back the navigation first and take an independent snapshot in Plan().
    private bool CheckNewJob(Route route)
    {
        var snapshot = ReadRepair();
        if (snapshot == null) return false;
        checkAfterJobChange = false;
        var decision = DecideRepair(snapshot);
        if (decision.Action != RepairAction.Repair) return ReportRepair(decision);
        gbr.Park();
        Current = null;
        recheckRoute = route.Node.BaseId;
        Change(Phase.Planning, 500);
        return true;
    }

    // At a nearby node GBR can finish changing jobs and open gathering before
    // there's an idle frame. Apply the failure policy without opening another UI.
    private bool CheckGearAtPoint(InventorySnapshot bags)
    {
        checkAfterJobChange = false;
        var decision = DecideRepair(ReadRepair(bags));
        if (decision.Action == RepairAction.Repair)
            decision = repairPolicy.Evaluate(RepairInfo, "已进入采集，本站结束后再检查修理");
        return ReportRepair(decision);
    }

    private bool CheckRepair(InventorySnapshot? bags = null)
    {
        if (repairPolicy.Mode == RepairMode.Disabled || player.ClassJob.RowId is not (16 or 17)) return false;
        var snapshot = ReadRepair(bags);
        var decision = DecideRepair(snapshot);
        if (decision.Action != RepairAction.Repair || snapshot == null) return ReportRepair(decision);
        gbr.CheckIdle();
        if (discard.Busy || Node != null || bagWait != null || PauseRequested)
        { Stop("当前仍有操作未完成，无法安全修理。请检查角色状态。"); return true; }

        RepairNotice = null;
        repairPosition = null;
        repairWindow.Reset();
        repair = new(repairWindow, snapshot, Now);
        Note(decision.Message + " · 准备使用暗物质自行修理");
        Change(Phase.Repairing);
        return true;
    }

    private void TickRepair(long now)
    {
        if (repair == null || discard.Busy || window.Visible || window.Gathering)
        { Stop("修理期间采集或背包状态发生变化，已停止。请手动检查装备。"); return; }
        var local = objects.LocalPlayer;
        bool stationary = local != null && !local.IsCasting && repairPosition is { } prior &&
            Vector3.DistanceSquared(prior, local.Position) < .0001f;
        repairPosition = local?.Position;
        var snapshot = ReadRepair();
        bool ready = stationary && !window.Busy && !condition[ConditionFlag.Occupied39] &&
            inventory.RepairReady();
        var result = repair.Tick(now, snapshot, ready, PauseRequested);
        if (result.Outcome == RepairOutcome.Pending) return;
        if (result.Outcome == RepairOutcome.Stopped) { Stop(result.Message); return; }

        RepairInfo = snapshot?.Gear;
        repairWindow.Reset();
        repair = null;
        if (result.Outcome == RepairOutcome.Unavailable)
        {
            if (!inventory.CanResumeAfterRepair())
            { Stop("修理时交易或背包状态未确认，已停止。请确认交易已结束后重试。"); return; }
            // Nothing was submitted. Don't spin on a mounted/busy character while waiting for a window.
            deferredRepair = (player.ClassJob.RowId, now + 30000, result.Message);
            if (ReportRepair(repairPolicy.Evaluate(RepairInfo, result.Message))) return;
        }
        else if (result.Outcome == RepairOutcome.Repaired)
        {
            deferredRepair = null;
            Note(result.Message);
        }
        Change(Phase.Planning, 400);
        if (PauseRequested) Hold(now);
    }
}
