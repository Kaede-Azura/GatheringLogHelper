using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using System.Numerics;

namespace GatheringLogHelper.Services;

internal enum CordialMode { Off, Auto, Light, Standard, High, Priority }

// One window per dispatched leg. A failed preflight may clear mid-flight, but
// neither a submission nor the first sign of gathering may be replayed.
internal sealed class TravelCordial(long earliest = 0)
{
    internal const int ArrivalRadius = 20;
    private long nextCheck = earliest;
    private bool closed;
    private CordialService.Submission? pending;
    private long receiptDeadline;
    private (long At, uint Territory, Vector3 Position, bool Mounted, int Steps)? travel;
    private (long At, ulong ObjectId, float Distance, bool Approaching)? approach;

    internal bool ShouldCheck(long now, bool gathering, bool paused, bool busy)
    {
        if (gathering) closed = true;
        if (paused || busy) ResetTravel();
        if (closed || paused || busy || now < nextCheck) return false;
        // Even short hops need time for a second trade-state check (at least 150 ms).
        // SleepUntil and Submitted still suppress all probes while cooling or after use.
        nextCheck = now + 200;
        return true;
    }

    internal void SleepUntil(long deadline) => nextCheck = deadline;
    internal void Skip() => closed = true;
    internal void ResetTravel()
    {
        travel = null;
        approach = null;
    }

    // A mounted character can drink immediately. On foot, distinguish approaching the
    // same live point from standing beside it while GBR prepares to mount.
    internal bool NearPoint(long now, ulong objectId, float distance, bool mounted)
    {
        var last = approach;
        approach = null;
        if (objectId == 0 || !(distance is >= 0 and <= ArrivalRadius)) return false;
        bool closing = last is { } prev && prev.ObjectId == objectId && now - prev.At is >= 150 and <= 600 &&
            (prev.Distance - distance >= 0.25f || prev.Approaching && distance <= prev.Distance);
        approach = (now, objectId, distance, closing);
        return mounted || closing;
    }

    // GBR queues a mount before the client exposes Mounting or IsCasting. A leg
    // starting, or even a path being generated, doesn't mean it is safe to drink.
    // Retain the one-second travel samples even when checking for nearby points.
    internal bool StableTravel(long now, uint territory, Vector3 position, bool mounted, bool walkingPath)
    {
        var last = travel;
        if (territory == 0 || !mounted && !walkingPath)
        {
            travel = null;
            return false;
        }
        if (last is { } sample && sample.Territory == territory && sample.Mounted == mounted &&
            now - sample.At is >= 0 and < 1000) return false;
        travel = (now, territory, position, mounted, 0);
        if (last is not { } prev || prev.Territory != territory || prev.Mounted != mounted ||
            now - prev.At is < 750 or > 1800) return false;
        if (mounted) return true;
        // Also support genuinely short foot routes. A mount can be queued while
        // moving, so require two intervals of actual travel with GBR's queue clear.
        var distance = Vector3.DistanceSquared(prev.Position, position);
        if (!float.IsFinite(distance) || distance is < 1 or > 625) return false;
        travel = (now, territory, position, false, prev.Steps + 1);
        return prev.Steps >= 1;
    }

    internal static bool Allowed(ConditionFlag flag) => flag is
        ConditionFlag.NormalConditions or ConditionFlag.Stealthed or ConditionFlag.Mounted or
        ConditionFlag.InFlight or ConditionFlag.Swimming or ConditionFlag.Diving or
        ConditionFlag.WaitingForDuty or ConditionFlag.InDutyQueue or ConditionFlag.OnFreeTrial or
        ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance;

    internal void Submitted(long now, CordialService.Submission use)
    {
        closed = true;
        if (!use.Accepted) return;
        pending = use;
        receiptDeadline = now + 1500;
    }

    // A last-second drink must not count as an unrelated change to the new
    // visit's bag snapshot. This never delays travel or waits for natural GP ticks.
    internal bool AwaitingDebit(long now, Func<InventorySnapshot?> capture) =>
        now < receiptDeadline && pending is { } use &&
        (capture() is not { } bags || use.Dose.Count(bags) == use.Before);
}

internal sealed class CordialService(IDataManager data, InventoryService inventory)
{
    internal static readonly string[] Labels =
        ["关闭", "按缺口自动", "轻型强心剂", "强心剂", "高级强心剂", "高级 → 优质 → 普通"];

    private const int CooldownGroup = 69; // The sheet is one-based, ActionManager is zero-based.
    private long guardUntil;
    private ulong owner;

    internal TravelCordial BeginLeg(ulong character)
    {
        if (owner != character) guardUntil = 0;
        owner = character;
        return new(guardUntil);
    }

    internal readonly record struct Dose(CordialMode Kind, uint ItemId, bool Hq, int Gain)
    {
        internal uint UseId => ItemUtil.GetRawId(ItemId, Hq ? ItemKind.Hq : ItemKind.Normal);
        internal string Name => (Hq ? "优质" : "") + Labels[(int)Kind];

        internal bool Matches(InventoryStack stack) =>
            stack.ItemId == ItemId && stack.Bag is >= 0 and < 4 && stack.Slot is >= 0 and < 35 &&
            stack.Quantity is > 0 and <= 999 && stack.SpiritbondOrCollectability == 0 &&
            stack.Flags == (Hq ? (byte)InventoryItem.ItemFlags.HighQuality : 0) &&
            (stack.RawItemId == ItemId || stack.RawItemId == UseId);

        internal int Count(InventorySnapshot bags) => bags.Stacks.Where(Matches).Sum(s => s.Quantity);

        internal bool Valid(Item item, bool mounted = false)
        {
            if (item.RowId != ItemId || Hq && !item.CanBeHq || item.Cooldowns == 0 ||
                item.CastTimeSeconds != 0 || item.ItemAction.ValueNullable is not { } action ||
                action.Action.RowId != 1055 || action.Action.ValueNullable is not
                    { CooldownGroup: CordialService.CooldownGroup, CanTargetSelf: true } skill ||
                mounted && !skill.CanUseWhileMounted) return false;
            var values = Hq ? action.DataHQ : action.Data;
            return values.Count > 0 && values[0] == Gain;
        }
    }

    // Descending potency. Priority stops after the three non-light options, even when only
    // light cordials are in stock. The other modes use the smallest sufficient dose.
    private static readonly Dose[] Doses =
    [
        new(CordialMode.High, 12669, false, 400),
        new(CordialMode.Standard, 6141, true, 350),
        new(CordialMode.Standard, 6141, false, 300),
        new(CordialMode.Light, 16911, true, 200),
        new(CordialMode.Light, 16911, false, 150),
    ];

    // With a strict < check, ceil is exact for integer GP, including odd caps.
    internal static int ThresholdGp(int percent, int maxGp) =>
        maxGp <= 0 ? 0 : (int)(((long)maxGp * Math.Clamp(percent, 0, 100) + 99) / 100);

    internal static Dose[] InStock(InventorySnapshot? bags) =>
        bags is not { ContentId: > 0 } ? [] : Doses.Where(d => bags.Stacks.Any(d.Matches)).ToArray();

    internal static Dose? Pick(CordialMode mode, int gp, int maxGp, int targetGp, InventorySnapshot bags)
    {
        int target = Math.Min(maxGp, targetGp);
        if (mode == CordialMode.Off || bags.ContentId == 0 || gp < 0 || gp >= target) return null;
        return PickForGap(mode, target - gp, InStock(bags));
    }

    private static Dose? PickForGap(CordialMode mode, int gap, ReadOnlySpan<Dose> stock)
    {
        Dose? best = null;
        foreach (var dose in stock)
        {
            if (mode == CordialMode.Priority ? dose.Kind == CordialMode.Light
                : mode != CordialMode.Auto && mode != dose.Kind) continue;
            if (mode == CordialMode.Priority) return dose;
            if (best == null || dose.Gain >= gap) best = dose;
        }
        return best;
    }

    internal readonly record struct Overflow(Dose Dose, int AtGp, int Waste, bool Estimated);

    // A different dose can be chosen just past each potency boundary. Those
    // boundaries and target-1 are the only possible peaks, even in automatic mode.
    internal static Overflow? OverflowRisk(CordialMode mode, int percent, int maxGp, ReadOnlySpan<Dose> stock)
    {
        int target = ThresholdGp(percent, maxGp);
        if (target <= 0 || mode == CordialMode.Off) return null;
        if (PickForGap(mode, 1, stock) is not { } first)
        {
            // No matching item in the last snapshot. Show the potential cost of
            // restocking this mode's strongest dose, explicitly marked as an estimate.
            if (PickForGap(mode, int.MaxValue, Doses) is not { } strongest) return null;
            int waste = strongest.Gain - (maxGp - target) - 1;
            return waste > 0 ? new(strongest, target - 1, waste, true) : null;
        }
        var worst = new Overflow(first, target - 1, first.Gain - (maxGp - target) - 1, false);
        foreach (var previous in stock)
        {
            int gap = previous.Gain + 1;
            if (gap > target || PickForGap(mode, gap, stock) is not { } dose) continue;
            int waste = dose.Gain - (maxGp - target) - gap;
            if (waste > worst.Waste) worst = new(dose, target - gap, waste, false);
        }
        return worst.Waste > 0 ? worst : null;
    }

    internal static bool CooldownReady(bool active, float elapsed, float total) =>
        !active && float.IsFinite(elapsed) && elapsed >= total && total >= 0;

    // The game reports seconds for the actual item and quality used. Do not
    // hardcode one duration for the whole shared cooldown group.
    internal static long? ReadyAt(long now, float elapsed, float total) =>
        float.IsFinite(elapsed) && elapsed >= 0 && total is > 0 and <= 600 && total > elapsed
            ? now + (long)Math.Ceiling(1000d * (total - elapsed)) : null;

    // guardUntil also covers unconfirmed submissions. Only use the game's shared
    // recast timer as evidence that a cordial is actually cooling down.
    internal static unsafe long? ActiveCooldownEnd(long now)
    {
        var actions = ActionManager.Instance();
        if (actions == null) return null;
        var recast = actions->GetRecastGroupDetail(CooldownGroup - 1);
        return recast != null && recast->IsActive ? ReadyAt(now, recast->Elapsed, recast->Total) : null;
    }

    internal readonly record struct Submission(Dose Dose, int Before, bool Accepted)
    {
        internal string Name => Dose.Name;
    }

    // Null means nothing was sent. Recheck readiness while GBR continues moving.
    internal unsafe Submission? TryUse(TravelCordial leg, CordialMode mode, int gp, int maxGp, int targetGp, bool mounted)
    {
        if (mode == CordialMode.Off || gp < 0 || gp >= Math.Min(maxGp, targetGp))
        {
            leg.Skip();
            return null;
        }
        var actions = ActionManager.Instance();
        var items = InventoryManager.Instance();
        if (actions == null || items == null || actions->AnimationLock > 0 || actions->ActionQueued)
            return null;
        var recast = actions->GetRecastGroupDetail(CooldownGroup - 1);
        if (recast == null) return null;
        if (!CooldownReady(recast->IsActive, recast->Elapsed, recast->Total))
        {
            if (ReadyAt(Environment.TickCount64, recast->Elapsed, recast->Total) is { } deadline)
            {
                guardUntil = deadline;
                leg.SleepUntil(deadline);
            }
            return null;
        }
        if (inventory.CheckTrade(items, out _) != TradeReadiness.Clear ||
            inventory.Capture() is not { } bags) return null;
        if (Pick(mode, gp, maxGp, targetGp, bags) is not { } dose ||
            !data.GetExcelSheet<Item>().TryGetRow(dose.ItemId, out var row) || !dose.Valid(row, mounted))
        {
            leg.Skip();
            return null;
        }
        if (actions->GetActionStatus(ActionType.Item, dose.UseId) != 0 ||
            items->GetInventoryItemCount(dose.ItemId, dose.Hq, false, false) < 1 ||
            inventory.Capture() is not { } current || !bags.Matches(current))
            return null;

        // Allow time for the inventory and shared cooldown to update. Use the hotbar item
        // selector (0xFFFF), not the default extraParam of 0, which specifies bag 1 slot 1.
        guardUntil = Environment.TickCount64 + 5000;
        bool accepted = actions->UseAction(ActionType.Item, dose.UseId, extraParam: ushort.MaxValue);
        return new(dose, dose.Count(current), accepted);
    }
}
