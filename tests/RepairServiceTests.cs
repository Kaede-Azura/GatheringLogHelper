using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class RepairServiceTests
{
    private sealed class Window : IRepairWindow
    {
        public RepairWindowState State { get; set; } = RepairWindowState.Closed;
        public string Calls = "";
        public bool Accept = true;
        public bool TryOpen() { Calls += "O"; State = RepairWindowState.Opening; return true; }
        public bool TryRepairAll() { Calls += "R"; State = RepairWindowState.Busy; return true; }
        public bool TryConfirm(IReadOnlyDictionary<uint, int> materials)
        {
            if (materials.Count != 1 || materials[33916] != 2) throw new Exception("wrong grade or quantity");
            Calls += "Y";
            return Accept;
        }
        public bool TryClose() { Calls += "C"; return true; }
        public void Reset() => State = RepairWindowState.Closed;
    }

    internal static void Run()
    {
        static void Check(bool ok, string why)
        {
            if (!ok) throw new Exception("Repair: " + why);
        }

        static RepairSnapshot Snapshot(int min = 5999, int count = 25, int delta = 0) =>
            new(16, 399, new InventorySnapshot(7, [new(0, 1, 33916, count, 0), new(0, 2, 1001, 10, 0)]),
                new RepairStatus(7, [new(0, 24, "工具", min + delta, 8), new(2, 505, "帽子", 24500 + delta, 7),
                    new(3, 501, "外套", 35000, 8)], new Dictionary<int, int> { [8] = count }, null));
        var start = Snapshot();
        var end = Snapshot(count: 23, delta: 30000);
        var low = Snapshot(1799).Gear;
        var preferences = new Preferences();
        var policy = RepairPolicy.For(preferences);
        Check(policy == new RepairPolicy(RepairMode.Notify, 20, false), "new settings");
        Check(policy.Evaluate(Snapshot(6000).Gear).Action == RepairAction.None, "threshold exclusive");
        Check(policy.Evaluate(start.Gear).Action == RepairAction.Warn, "never spend in notification mode");
        Check(policy.Evaluate(low).Action == RepairAction.Stop, "5% is critical on CN GBR");
        Check(policy.Evaluate(Snapshot(1800).Gear).Action == RepairAction.Warn, "6% still allowed");
        preferences.Repair = RepairMode.Automatic;
        policy = RepairPolicy.For(preferences);
        Check(policy.Evaluate(Snapshot(6000).Gear).Action == RepairAction.None &&
            policy.Evaluate(start.Gear).Action == RepairAction.Repair,
            "shared single-point and continuous policy repairs only below threshold");
        Check(policy.Evaluate(start.Gear).Action == RepairAction.Repair &&
            policy.Evaluate(low).Action == RepairAction.Repair, "automatic including critical gear");
        Check(policy.Evaluate(start.Gear with { BlockReason = "材料不足" }).Action == RepairAction.Warn &&
            policy.Evaluate(low, "技能不可用").Action == RepairAction.Stop, "conditional fallback");
        var strict = policy with { StopOnFailure = true };
        Check(strict.Evaluate(start.Gear, "无法修理").Action == RepairAction.Stop &&
            strict.Evaluate(null).Action == RepairAction.Stop, "stop on failure");
        Check((policy with { Mode = RepairMode.Disabled }).Evaluate(low).Action == RepairAction.None,
            "disabled makes no requests");
        Check(RepairPolicy.For(new Preferences { Repair = (RepairMode)99, RepairThreshold = -100 }) ==
            new RepairPolicy(RepairMode.Notify, 10, false), "unrecognized mode never spends");

        var w = new Window();
        var service = new RepairService(w, start, 0);
        RepairOutcome Step(long now, RepairSnapshot? view, bool ready = true, bool pause = false) =>
            service.Tick(now, view, ready, pause).Outcome;
        void ToPrompt()
        {
            w = new Window();
            service = new RepairService(w, start, 0);
            Check(Step(100, start, false) == RepairOutcome.Pending && w.Calls == "", "wait until idle");
            Check(Step(200, start) == RepairOutcome.Pending && w.Calls == "O", "open once");
            Step(300, start);
            w.State = RepairWindowState.Ready;
            Step(400, start);
            Step(500, start);
            w.State = RepairWindowState.Prompt;
            Step(600, start, false);
            Check(w.Calls == "OR", "do not confirm on an unverified frame");
        }

        Check(Step(4500, start, false) == RepairOutcome.Unavailable && w.Calls == "", "busy timeout before opening");
        service = new RepairService(w, start, 0);
        Check(Step(200, start, pause: true) == RepairOutcome.Paused && w.Calls == "", "pause before opening");
        w.State = RepairWindowState.Foreign;
        Check(Step(200, start) == RepairOutcome.Stopped && w.Calls == "", "user window");
        ToPrompt();
        Check(Step(650, start, pause: true) == RepairOutcome.Stopped && w.Calls == "OR", "pause at prompt");
        foreach (var changed in new RepairSnapshot?[] {
            null, start with { Job = 17 }, start with { Territory = 400 }, Snapshot(5900), Snapshot(count: 21),
            start with { Gear = start.Gear with { Character = 8 } },
            start with { Bags = start.Bags with { ContentId = 8 } },
            start with { Gear = start.Gear with { BlockReason = "等级不足" } } })
        {
            ToPrompt();
            Check(Step(700, changed) == RepairOutcome.Stopped && w.Calls == "OR", "mutation before submit");
        }
        ToPrompt();
        w.State = RepairWindowState.Foreign;
        Check(Step(700, start) == RepairOutcome.Stopped && w.Calls == "OR", "other prompt");
        ToPrompt();
        w.Accept = false;
        Check(Step(700, start) == RepairOutcome.Stopped && w.Calls == "ORY", "mismatched quote");
        ToPrompt();
        Step(700, start);
        w.State = RepairWindowState.Busy;
        Step(800, end, false);
        Step(900, Snapshot(delta: 30000));
        Step(1100, Snapshot(count: 23));
        Step(1200, end with { Bags = end.Bags with { Stacks = [end.Bags.Stacks[0]] } });
        Check(w.Calls == "ORY", "wait for complete matching equipment and inventory updates");
        Step(1400, end, pause: true);
        Step(1600, end, pause: true);
        w.State = RepairWindowState.Closed;
        Check(Step(1800, end, pause: true) == RepairOutcome.Repaired && w.Calls == "ORYC", "close only once");
        ToPrompt();
        Step(700, start);
        w.State = RepairWindowState.Busy;
        Check(Step(13000, start) == RepairOutcome.Stopped && w.Calls == "ORY", "never repeat missing receipt");
        Console.WriteLine("PASS: repair policy, confirmation ownership, interrupted requests and gear/bag receipts");
    }
}
