using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GatheringLogHelper.Services;

internal enum TradeReadiness { Blocked, Uncertain, Recheck, Clear }

// Independent of the two InventoryManager offer buffers. The UI has ten
// item quantities, separate gil counters, two states and a lock flag.
internal readonly record struct TradePanel(int Self, int Other, bool Locked, bool Gil, bool Items)
{
    public bool Empty => Self == 0 && Other == 0 && !Locked && !Gil && !Items;
    public string Detail => $"{Self}/{Other} 锁定 {Locked} 金币 {Gil} 物品 {Items}";

    internal static unsafe TradePanel? Read(NumberArrayData* data)
    {
        if (data == null || data->IntArray == null || data->Size < sizeof(TradeNumberArray) / sizeof(int))
            return null;
        var panel = (TradeNumberArray*)data->IntArray;
        bool items = false;
        foreach (ref readonly var slot in panel->ItemData)
            if (slot.Quantity != 0) { items = true; break; }
        return new(panel->SelfState, panel->OtherState, panel->IsLockedIn,
            panel->SendGilCount != 0 || panel->ReceiveGilCount != 0, items);
    }
}

// Zero is outside the enum in the CN API. It is never sufficient evidence of
// an idle client. Keep a short-lived sample of values, never game pointers.
internal readonly record struct TradeSignals(
    TradeState Local, TradeState Remote, bool Syncing, bool Open, bool? AgentActive,
    bool DistanceWarning, bool HasPartner, bool HasGoods, TradePanel? Panel = null)
{
    public bool OfferFlags => DistanceWarning || HasPartner || HasGoods;
    public bool Blocked => Local is not (0 or TradeState.NotTrading) ||
        Remote is not (0 or TradeState.NotTrading) || Syncing || Open || AgentActive == true;

    // Resuming the route after a manual prompt grants no right to touch an
    // inventory slot. Every actual submission still goes through TradeGuard.
    public bool CanResumeRoute => !Blocked && AgentActive == false;

    public string Detail => $"交易状态 {(int)Local}/{(int)Remote}，面板 {Panel?.Detail ?? "未就绪"}，" +
        $"同步 {Syncing}，窗口 {Open}，交易界面 {AgentActive?.ToString() ?? "未就绪"}，距离警告 {DistanceWarning}，有交易对象 {HasPartner}，有交易物品 {HasGoods}";
}

internal sealed class TradeGuard
{
    private (ulong Character, TradeSignals Signals, long Since)? sample;

    internal TradeReadiness Check(ulong character, TradeSignals signals, long now)
    {
        if (character == 0 || signals.Blocked)
        {
            sample = null;
            return TradeReadiness.Blocked;
        }
        // The CN client can report 0/0 plus all three buffer flags even with
        // no trade UI. Only a separately readable, completely empty UI AND
        // two matching samples may resolve that conflict. Never ignore a
        // positive trade state, open window, sync or a nonempty panel.
        bool emptyPanel = signals is { Local: 0, Remote: 0, Panel.Empty: true };
        if (!signals.AgentActive.HasValue || signals.Panel is { Empty: false } || signals.OfferFlags && !emptyPanel)
        {
            sample = null;
            return TradeReadiness.Uncertain;
        }
        if (signals.Local == TradeState.NotTrading && signals.Remote == TradeState.NotTrading)
        {
            sample = null;
            return TradeReadiness.Clear;
        }
        if (sample is not { } previous || previous.Character != character || previous.Signals != signals ||
            now < previous.Since || now - previous.Since > 2000)
        {
            sample = (character, signals, now);
            return TradeReadiness.Recheck;
        }
        return now - previous.Since >= 150 ? TradeReadiness.Clear : TradeReadiness.Recheck;
    }
}

internal sealed partial class InventoryService
{
    private readonly TradeGuard trade = new();

    internal static bool HasOffer(ReadOnlySpan<InventoryItem> slots)
    {
        if (slots.Length != 6) return true;
        for (int i = 0; i < slots.Length; i++)
        {
            ref readonly var item = ref slots[i];
            if (item.IsSymbolic || item.Quantity != 0) return true;
            // Slot 6 is currency. An empty gil slot may still name item 1.
            if (item.ItemId != 0 && !(i == 5 && item.ItemId == 1)) return true;
        }
        return false;
    }

    private unsafe TradeSignals ReadTrade(InventoryManager* manager, bool checkOffers)
    {
        var addon = gui.GetAddonByName<AddonTrade>("Trade");
        var agent = AgentTrade.Instance();
        var stage = checkOffers ? AtkStage.Instance() : null;
        var panel = stage == null ? null : TradePanel.Read(stage->GetNumberArrayData(NumberArrayType.Trade));
        return new(manager->TradeLocalState, manager->TradeRemoteState, manager->TradeIsSyncPending,
            condition[ConditionFlag.TradeOpen] || addon != null && addon->IsVisible,
            agent == null ? null : agent->IsAgentActive(), checkOffers && manager->TradeWarnIfMovedTooFar,
            checkOffers && (manager->TradePartnerEntityId is not (0 or 0xE0000000) || manager->TradePartnerName[0] != 0),
            checkOffers && (HasOffer(manager->TradeItemsLocal) || HasOffer(manager->TradeItemsRemote)), panel);
    }

    internal unsafe TradeReadiness CheckTrade(InventoryManager* manager, out TradeSignals signals)
    {
        signals = ReadTrade(manager, checkOffers: true);
        return trade.Check(playerState.ContentId, signals, Environment.TickCount64);
    }
}
