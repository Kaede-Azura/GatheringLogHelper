using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Services;

internal interface IRepairWindow
{
    RepairWindowState State { get; }
    bool TryOpen();
    bool TryRepairAll();
    bool TryConfirm(IReadOnlyDictionary<uint, int> materials);
    bool TryClose();
    void Reset();
}

internal enum RepairOutcome { Pending, Unavailable, Stopped, Paused, Repaired }
internal readonly record struct RepairResult(RepairOutcome Outcome, string Message);
internal sealed record RepairSnapshot(uint Job, uint Territory, InventorySnapshot Bags, RepairStatus Gear)
{
    internal bool Matches(RepairSnapshot other) =>
        Job == other.Job && Territory == other.Territory && Gear.Matches(other.Gear, false) &&
        other.Gear.BlockReason == null && Bags.Matches(other.Bags);

    // Gear and inventory updates can arrive on different frames. Require the complete
    // receipt before releasing the route, including unchanged non-material stacks.
    internal bool Repaired(RepairSnapshot other, IReadOnlyDictionary<uint, int> cost)
    {
        if (Job != other.Job || Territory != other.Territory || Bags.ContentId != other.Bags.ContentId ||
            !Gear.Matches(other.Gear, true)) return false;
        bool Unrelated(InventoryStack stack) => !stack.IsPlain || !cost.ContainsKey(stack.ItemId);
        if (!Bags.Stacks.Where(Unrelated).SequenceEqual(other.Bags.Stacks.Where(Unrelated))) return false;
        foreach (var (id, count) in cost)
            if (Bags.Total(id) - other.Bags.Total(id) != count) return false;
        return true;
    }
}

// One transaction owns the equipment-page window from open until the verified close.
// Never resend an action after a timeout, even if the client is still showing the prompt.
internal sealed class RepairService(IRepairWindow window, RepairSnapshot before, long started)
{
    private enum Stage { Prepare, Open, Confirm, Verify, Close }
    private Stage stage;
    private long deadline = started + 4500;
    private readonly IReadOnlyDictionary<uint, int>? cost =
        EquipmentInspector.Required(before.Gear.Pieces, before.Gear.Materials);

    private RepairResult Await(Stage next, long now)
    {
        stage = next;
        deadline = now + (next == Stage.Verify ? 12000 : 5000);
        return default;
    }

    internal RepairResult Tick(long now, RepairSnapshot? current, bool ready, bool pause)
    {
        static RepairResult Stop(string reason) => new(RepairOutcome.Stopped, reason + "，已停止。请手动检查修理窗口和装备。");
        static RepairResult Fail(string reason) => new(RepairOutcome.Unavailable, reason);
        var state = window.State;
        if (state == RepairWindowState.Foreign) return Stop("出现其他窗口或确认框，未操作");
        if (now >= deadline)
            return stage == Stage.Prepare ? Fail("角色或背包暂时无法修理") :
                Stop(stage == Stage.Verify ? "修理结果未确认，未重复提交" : "等待修理窗口超时");
        if (stage <= Stage.Confirm)
        {
            if (pause)
                return stage == Stage.Prepare ? new(RepairOutcome.Paused, "") : Stop("暂停时修理窗口已打开，未确认修理");
            if (current == null || !before.Matches(current)) return Stop("修理前装备或背包发生变化");
            if (before.Job is not (16 or 17) || before.Territory == 0 ||
                before.Gear.Character != before.Bags.ContentId || cost is not { Count: > 0 } ||
                cost.Values.Sum() != before.Gear.Pieces.Count(p => p.Damaged))
                return Stop("无法核实修理对象或暗物质用量");
            if (!ready) return default;
            switch (stage)
            {
                case Stage.Prepare:
                    if (state != RepairWindowState.Closed) return Stop("已有修理窗口");
                    return window.TryOpen() ? Await(Stage.Open, now) : Fail("当前无法打开自行修理窗口");
                case Stage.Open:
                    if (state is RepairWindowState.Opening or RepairWindowState.Busy) return default;
                    if (state != RepairWindowState.Ready || !window.TryRepairAll()) return Stop("无法确认身上装备修理页");
                    return Await(Stage.Confirm, now);
                case Stage.Confirm:
                    if (state is RepairWindowState.Ready or RepairWindowState.Busy) return default;
                    if (state != RepairWindowState.Prompt || !window.TryConfirm(cost))
                        return Stop("无法核实修理确认框或暗物质用量，未确认");
                    return Await(Stage.Verify, now);
            }
        }

        if (state == RepairWindowState.Prompt) return Stop("修理后出现额外确认框，未操作");
        if (!ready || current == null || !before.Repaired(current, cost!)) return default;
        if (state == RepairWindowState.Closed)
            return new(RepairOutcome.Repaired, $"已修理 {cost!.Values.Sum()} 件装备 · 最低耐久 {current.Gear.Minimum}%");
        if (stage == Stage.Verify && window.TryClose()) return Await(Stage.Close, now);
        return default;
    }
}
