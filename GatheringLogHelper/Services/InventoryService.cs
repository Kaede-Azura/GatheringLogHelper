using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace GatheringLogHelper.Services;

// Bag and slot are zero-based. ItemId is the base ID used in the gathering log.
internal readonly record struct InventoryStack(int Bag, int Slot, uint ItemId, int Quantity, byte Flags)
{
    internal uint RawItemId { get; init; } = ItemId;
    internal ushort SpiritbondOrCollectability { get; init; }
    internal bool IsPlain => Flags == 0 && RawItemId == ItemId && SpiritbondOrCollectability == 0;
    internal bool IsCollectable => Flags == (byte)InventoryItem.ItemFlags.Collectable && Quantity == 1;
}

internal sealed record InventorySnapshot(ulong ContentId, IReadOnlyList<InventoryStack> Stacks)
{
    internal int FreeSlots => 4 * 35 - Stacks.Count;
    internal int Total(uint itemId) => Stacks.Where(s => s.ItemId == itemId).Sum(s => s.Quantity);
    internal bool Matches(InventorySnapshot other)
        => ContentId == other.ContentId && Stacks.SequenceEqual(other.Stacks);
}

// Only a wait result guarantees no request has reached the client and permits a fresh check.
internal readonly record struct InventorySubmission(bool Submitted, bool Wait, string Message, string? Detail = null)
{
    public ushort OpenedDialogId { get; init; }
    public static InventorySubmission Sent(int code) => new(true, false, "", $"客户端返回 {code}");
    public static InventorySubmission Busy(string reason, string? detail = null) => new(false, true, reason, detail);
    public static InventorySubmission Reject(string reason, string? detail = null) => new(false, false, reason, detail);
}

internal interface IInventoryAccess
{
    InventorySnapshot? Capture();
    bool Eligible(InventoryStack stack, bool allowCollectable);
    bool? MinionUnlocked(ulong contentId, uint itemId);
    InventorySubmission TrySubmit(InventorySnapshot expected, InventoryStack target, int quantity, bool full,
        bool useMinion = false);
    DiscardPromptResult ConfirmCollectable(InventorySnapshot expected, InventoryStack target,
        ushort openedDialogId, ushort checkedDialogId);
}

// Allow only the two verified gathering rewards. The notebook bit says nothing
// about whether the character has used the minion item.
internal static class GatheredMinions
{
    internal static uint CompanionId(uint itemId) => itemId switch
    {
        6199 => 38, // 矿爬虫虫
        6209 => 48, // 小小蔓德拉
        _ => 0
    };

    internal static bool Matches(Item row)
    {
        var companion = CompanionId(row.RowId);
        return companion != 0 && row.ItemUICategory.RowId == 81 && row.StackSize == 1 && !row.IsUnique &&
            !row.IsIndisposable && !row.AlwaysCollectable && !row.IsCollectable && row.EquipSlotCategory.RowId == 0 &&
            row.ItemAction.ValueNullable is { } action && action.Action.RowId == 853 &&
            action.Data.Count > 0 && action.Data[0] == companion;
    }

    internal static bool CanProcess(bool? unlocked, bool useMinion) => useMinion ? unlocked == false : unlocked == true;
}

internal sealed partial class InventoryService(IClientState clientState, IPlayerState playerState,
    ICondition condition, IFramework framework, IDataManager data, IGameGui gui, ISeStringEvaluator strings,
    IUnlockState unlocks) : IInventoryAccess
{
    private bool CanReadInventory => framework.IsInFrameworkUpdateThread && !framework.IsFrameworkUnloading &&
        clientState.IsLoggedIn && playerState.IsLoaded && playerState.ContentId != 0 &&
        !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51] &&
        !condition[ConditionFlag.LoggingOut];

    // Read the separate crystal pouch only for the start warning. It never enters a discard snapshot.
    internal const int CrystalWarningThreshold = 9900;
    internal unsafe string[]? NearlyFullCrystals(ulong character, IReadOnlyList<GatheringEntry> entries)
    {
        if (!CanReadInventory || playerState.ContentId != character) return null;
        var manager = InventoryManager.Instance();
        if (manager == null) return null;
        var pouch = manager->GetInventoryContainer(InventoryType.Crystals);
        if (pouch == null || !pouch->IsLoaded || pouch->Type != InventoryType.Crystals ||
            pouch->GetSize() < 18 || pouch->Items == null) return null;

        return NearlyFullCrystalNames(entries, id => manager->GetItemCountInContainer(id, InventoryType.Crystals));
    }

    internal static string[] NearlyFullCrystalNames(IReadOnlyList<GatheringEntry> entries, Func<uint, int> count) =>
        entries.Where(e => e.ItemId is >= 2 and <= 19 && count(e.ItemId) >= CrystalWarningThreshold)
            .OrderBy(e => e.ItemId).Select(e => e.Name).ToArray();

    // No native pointer may be retained across frames. A partially loaded bag is not an empty bag.
    public unsafe InventorySnapshot? Capture()
    {
        if (!CanReadInventory) return null;

        var cid = playerState.ContentId;
        var manager = InventoryManager.Instance();
        if (manager == null)
            return null;

        var stacks = new List<InventoryStack>(140);
        for (var bag = 0; bag < 4; bag++)
        {
            var type = (InventoryType)bag;
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded || container->Type != type ||
                container->GetSize() != 35 || container->Items == null)
                return null;

            for (var slot = 0; slot < 35; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item == null || item->IsSymbolic)
                    return null;
                if (item->ItemId == 0 && item->Quantity == 0)
                    continue;
                if (item->Container != type || item->Slot != slot || item->ItemId == 0 ||
                    item->Quantity is <= 0 or > 9999)
                    return null;

                var id = ItemUtil.GetBaseId(item->ItemId).Item1;
                if (id == 0)
                    return null;
                stacks.Add(new InventoryStack(bag, slot, id, item->Quantity, (byte)item->Flags)
                {
                    RawItemId = item->ItemId,
                    SpiritbondOrCollectability = item->SpiritbondOrCollectability,
                });
            }
        }

        return cid == playerState.ContentId ? new InventorySnapshot(cid, stacks.AsReadOnly()) : null;
    }

    public bool Eligible(InventoryStack stack, bool allowCollectable)
    {
        if (!data.GetExcelSheet<Item>().TryGetRow(stack.ItemId, out var row) ||
            row.IsIndisposable || row.IsUnique || row.EquipSlotCategory.RowId != 0)
            return false;
        if (GatheredMinions.CompanionId(stack.ItemId) != 0)
            return stack is { IsPlain: true, Quantity: 1, Bag: >= 0 and < 4, Slot: >= 0 and < 35 } &&
                GatheredMinions.Matches(row);
        if (row.ItemUICategory.RowId == 81) return false;
        if (stack.IsCollectable)
            return allowCollectable && (row.IsCollectable || row.AlwaysCollectable);
        return stack.IsPlain && !row.AlwaysCollectable && row.StackSize > 1 &&
               stack.Quantity <= row.StackSize;
    }

    public bool? MinionUnlocked(ulong contentId, uint itemId)
    {
        var companionId = GatheredMinions.CompanionId(itemId);
        if (companionId == 0 || contentId == 0 || !framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading ||
            !clientState.IsLoggedIn || !playerState.IsLoaded || playerState.ContentId != contentId ||
            !data.GetExcelSheet<Item>().TryGetRow(itemId, out var row) || !GatheredMinions.Matches(row) ||
            !data.GetExcelSheet<Companion>().TryGetRow(companionId, out var companion) || !unlocks.IsItemUnlockable(row))
            return null;
        var unlocked = unlocks.IsCompanionUnlocked(companion);
        return unlocked == unlocks.IsItemUnlocked(row) && playerState.IsLoaded && playerState.ContentId == contentId
            ? unlocked : null;
    }

    internal string? ManualDiscardBlock() => ManualDiscardBlock(out _);

    // The repair adapter owns its exact confirmation dialog. Never relax the
    // transaction, motion or pending-inventory checks to accommodate a popup.
    internal unsafe bool RepairReady()
    {
        if (!framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading ||
            condition[ConditionFlag.Mounted] || condition[ConditionFlag.InFlight] ||
            condition[ConditionFlag.Swimming] || condition[ConditionFlag.Diving]) return false;
        var manager = InventoryManager.Instance();
        return manager != null && InventoryBusy(manager, out _) == null &&
            CheckTrade(manager, out _) == TradeReadiness.Clear;
    }

    internal unsafe bool CanResumeAfterRepair()
    {
        var manager = InventoryManager.Instance();
        return manager != null && ReadTrade(manager, checkOffers: false).CanResumeRoute &&
            InventoryBusy(manager, out _) == null;
    }

    internal unsafe string? ManualDiscardBlock(out string? detail)
    {
        detail = null;
        var manager = InventoryManager.Instance();
        if (manager == null) return "暂时无法读取背包";
        if (HasDialog(1) || HasDialog(2)) return "确认框尚未关闭";
        var activity = ReadTrade(manager, checkOffers: false);
        if (!activity.CanResumeRoute)
        {
            detail = activity.Detail;
            return "交易状态尚未确认";
        }
        return InventoryBusy(manager, out detail);
    }

    private static readonly ConditionFlag[] Allowed = [ConditionFlag.NormalConditions, ConditionFlag.Stealthed,
        ConditionFlag.Mounted, ConditionFlag.InFlight, ConditionFlag.Swimming, ConditionFlag.Diving,
        ConditionFlag.WaitingForDuty, ConditionFlag.InDutyQueue, ConditionFlag.OnFreeTrial,
        // A rain umbrella may stay open indefinitely. MountOrOrnamentTransition still blocks.
        ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance, ConditionFlag.UsingFashionAccessory];

    internal static string? InventoryConditionBlock(IReadOnlySet<ConditionFlag> active, out string? detail)
    {
        detail = null;
        if (active.IsSubsetOf(Allowed)) return null;
        detail = "角色状态 " + string.Join("、", active.Except(Allowed));
        if (active.Contains(ConditionFlag.InCombat)) return "角色正在战斗";
        if (active.Contains(ConditionFlag.OccupiedInCutSceneEvent)) return "正在播放过场动画";
        if (active.Contains(ConditionFlag.TradeOpen)) return "交易窗口尚未关闭";
        if (active.Contains(ConditionFlag.MountOrOrnamentTransition) || active.Contains(ConditionFlag.Mounting))
            return "正在切换坐骑或时尚配饰";
        if (active.Contains(ConditionFlag.Gathering) || active.Contains(ConditionFlag.ExecutingGatheringAction))
            return "采集尚未结束";
        if (active.Contains(ConditionFlag.Casting)) return "角色正在咏唱";
        if (active.Contains(ConditionFlag.BetweenAreas) || active.Contains(ConditionFlag.BetweenAreas51)) return "正在切换区域";
        if (active.Contains(ConditionFlag.LoggingOut)) return "角色正在下线";
        return "角色暂时无法操作背包";
    }

    private unsafe string? InventoryBusy(InventoryManager* manager, out string? detail)
    {
        if (InventoryConditionBlock(condition.AsReadOnlySet(), out detail) is { } reason) return reason;
        foreach (ref readonly var operation in manager->PendingOperations)
            if (!operation.IsEmpty && (operation.SourceItemId != 0 || operation.DestinationItemId != 0))
            {
                detail = $"背包操作 {operation.Type}";
                return "背包操作尚未完成";
            }
        return null;
    }

    // A request is never proof of success. DiscardService must observe the exact resulting bags.
    public unsafe InventorySubmission TrySubmit(InventorySnapshot expected, InventoryStack target, int quantity, bool full,
        bool useMinion = false)
    {
        if (quantity <= 0 || quantity > target.Quantity ||
            (quantity < target.Quantity && (!full || !target.IsPlain || expected.FreeSlots == 0)))
            return InventorySubmission.Reject("数量或拆分条件不符");
        if (!framework.IsInFrameworkUpdateThread || clientState.IsPvP || clientState.IsGPosing)
            return InventorySubmission.Reject("当前场景不允许清理");
        if (!Eligible(target, full))
            return InventorySubmission.Reject("物品不符合清理条件");
        if (Capture() is not { } current || !expected.Matches(current) || !current.Stacks.Contains(target))
            return InventorySubmission.Reject("背包或物品位置发生变化");
        var manager = InventoryManager.Instance();
        if (manager == null) return InventorySubmission.Reject("暂时无法读取背包");
        var readiness = CheckTrade(manager, out var signals);
        if (readiness == TradeReadiness.Blocked)
            return InventorySubmission.Reject("交易状态不允许清理", signals.Detail);
        if (readiness is TradeReadiness.Uncertain or TradeReadiness.Recheck)
            return InventorySubmission.Busy("正在核对交易状态", $"{readiness} · {signals.Detail}");
        if (InventoryBusy(manager, out var detail) is { } reason) return InventorySubmission.Busy(reason, detail);

        if (HasDialog(1) || HasDialog(2))
            return InventorySubmission.Reject("有确认框尚未关闭");
        if (useMinion || GatheredMinions.CompanionId(target.ItemId) != 0)
        {
            if (quantity != 1 || !GatheredMinions.CanProcess(MinionUnlocked(expected.ContentId, target.ItemId), useMinion))
                return InventorySubmission.Reject("宠物收录状态已变化或无法确认");
            if (useMinion)
            {
                var actions = ActionManager.Instance();
                if (actions == null || actions->AnimationLock > 0 || actions->ActionQueued ||
                    actions->GetActionStatus(ActionType.Item, target.ItemId) != 0)
                    return InventorySubmission.Busy("宠物暂时无法使用");
                // An unspecified slot could consume a copy held before this visit.
                uint location = (uint)((target.Bag << 8) | target.Slot);
                bool accepted = actions->UseAction(ActionType.Item, target.ItemId, extraParam: location);
                // Never repeat an attempted use. Only the bag delta AND unlock bit confirm it.
                return new InventorySubmission(true, false, "", $"UseAction({target.ItemId}) = {accepted}");
            }
        }
        var type = (InventoryType)target.Bag;
        var slot = (ushort)target.Slot;
        var result = quantity == target.Quantity
            ? manager->DiscardItem(type, slot)
            : manager->SplitItem(type, slot, quantity);
        // A synchronously opened dialog belongs to this exact invocation. For a
        // later popup the inventory agent must independently prove its source.
        return InventorySubmission.Sent(result) with
        {
            OpenedDialogId = target.IsCollectable ? NewlyOpenedDialog() : (ushort)0
        };
    }
}
