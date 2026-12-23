using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static unsafe class RepairWindowTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Repair window: {message}");
    }

    internal static void Run()
    {
        AgentRepair agent = default;
        agent.AddonId = 71;
        agent.IsSelfRepairOpen = agent.UseSelfRepair = true;
        agent.Filter = AgentRepair.ItemFilter.Equipped;
        Check(RepairWindow.IsEquippedSelfRepair(&agent, 71), "self-repair on the equipped page");
        Check(!RepairWindow.IsEquippedSelfRepair(&agent, 72), "another repair window");
        foreach (var filter in Enum.GetValues<AgentRepair.ItemFilter>())
        {
            agent.Filter = filter;
            Check(RepairWindow.IsEquippedSelfRepair(&agent, 71) == (filter == AgentRepair.ItemFilter.Equipped),
                $"filter {filter}");
        }
        agent.Filter = AgentRepair.ItemFilter.Equipped;
        agent.UseSelfRepair = false;
        Check(!RepairWindow.IsEquippedSelfRepair(&agent, 71), "NPC repair");
        agent.UseSelfRepair = true;
        agent.NpcRepairCallback = (NpcRepairCallback*)1;
        Check(!RepairWindow.IsEquippedSelfRepair(&agent, 71), "NPC callback");
        agent.NpcRepairCallback = null;
        agent.RepairAutoAddonId = 75;
        Check(!RepairWindow.IsEquippedSelfRepair(&agent, 71), "all pages");
        Check(RepairWindow.OwnsPrompt(14, 14, 14) && !RepairWindow.OwnsPrompt(0, 0, 0) &&
            !RepairWindow.OwnsPrompt(14, 14, 15) && !RepairWindow.OwnsPrompt(14, 15, 15) &&
            !RepairWindow.OwnsPrompt(14, 15, 14), "only the prompt opened and still bound to this repair");
        int opened = 0;
        ushort seen = 0;
        RepairWindowState Observe(int bound, ushort visible) => RepairWindow.BindPrompt(ref opened, ref seen, bound, visible);
        Check(Observe(0, 0) == RepairWindowState.Busy && Observe(0, 14) == RepairWindowState.Busy &&
            Observe(14, 14) == RepairWindowState.Prompt && Observe(15, 15) == RepairWindowState.Foreign,
            "late repair-agent binding does not authorize a replacement");
        opened = seen = 0;
        Check(Observe(10, 0) == RepairWindowState.Busy && Observe(10, 10) == RepairWindowState.Prompt &&
            Observe(10, 0) == RepairWindowState.Foreign, "wait for rendering but never rebind after disappearance");
        opened = seen = 0;
        Check(Observe(0, 18) == RepairWindowState.Busy && Observe(19, 18) == RepairWindowState.Foreign,
            "visible prompt differs from subsequently bound ID");

        const string heading = "要修理当前所有装备吗？\n";
        const string high = "消耗：8级暗物质 × 3";
        const string low = "消耗：6级暗物质 × 1";
        const string substitute = "缺少所需的触媒，将会消耗高级触媒来进行作业。";
        var cost = new Dictionary<uint, int> { [33916] = 3 };
        Check(RepairWindow.Matches(heading + high, cost), "one dark matter grade");
        Check(RepairWindow.Matches(heading + high + "\n" + substitute, cost), "substituted grade");
        foreach (var text in new[]
        {
            "", heading, heading + "费用：3,000\uE049", heading + high + "\n费用：1\uE049",
            "要修理下列装备吗？\n采集帽\n" + high, "确定要接连将装备中、兵装库、物品分页内\n所有可以修理的装备都修好吗？\n" + high,
            "确定要舍弃吗？\n" + high, heading + high + "0", heading + high + " 金币", heading + low,
            heading + high + "\n" + low, heading + high + "\n" + substitute + "已更改",
        }) Check(!RepairWindow.Matches(text, cost), $"unexpected confirmation: {text}");
        cost.Add(10386, 1);
        Check(RepairWindow.Matches(heading + low + "\r\n" + high, cost), "all expected grades in any order");
        Check(!RepairWindow.Matches(heading + high + "\n" + high, cost), "duplicated grade");
        Check(!RepairWindow.Matches(heading + high, cost), "missing grade");
        Check(!RepairWindow.Matches(heading + "消耗：0级暗物质 × 1", new Dictionary<uint, int> { [10335] = 1 }),
            "dark matter cluster is not a repair material");
        Console.WriteLine("PASS: equipped self-repair, dialog ownership and exact CN material totals.");
    }
}
