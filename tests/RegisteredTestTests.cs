using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class RegisteredTestTests
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string text)
        {
            if (!ok) throw new InvalidOperationException($"Registered test: {text}");
            ++checks;
        }

        var node = new GatheringNode(11, 1, GatheringJob.Miner, 0, 5, 22, "T", "Z", NodeKind.Regular, []);
        var item = new GatheringEntry(101, 51, "Ore", 5, false, false, true, [node]);
        var route = new Route(node, item, [item], int.MaxValue, 0) { RegisteredTest = true };
        var goal = new SessionGoal(new() { Goal = GoalMode.All }, [item], []);
        var slot = new Slot(item.ItemId, false, false, false, 85);
        var window = new Frame(4, 4, [slot with { Id = 999 }, slot], false, false);
        var spent = window with { Integrity = 3, Touched = true };
        var old = new InventoryStack(0, 1, item.ItemId, 6, 0);
        var start = new InventorySnapshot(42, [old]);
        var gain = start with { Stacks = [old with { Quantity = 8 }] };
        bool Registered(uint id) => id == item.GatheringItemId;
        Visit Begin(Route? target = null) => new(target ?? route, node.PointId, start, 0);
        Decision Next(Visit v, Frame f, int free = 10) =>
            v.Decide(f, v.Needed(Registered, new()), goal, 900,
                _ => throw new InvalidOperationException("Unexpected GP skill"), true, true, free).Action;
        Pending Send(Visit v, int integrity = 4)
        {
            var pending = new Pending(new(Step.Gather, item.ItemId), window with { Integrity = integrity }, start, 100, 2);
            v.Planner.Sent(pending.Action);
            v.Pending = pending;
            return pending;
        }

        var test = Begin();
        Check(goal.Remaining == 0 && Next(test, window) == new Decision(Step.Gather, item.ItemId),
            "one pinned ordinary hit even with a completed notebook and optional boosts");
        Check(!test.AllVerified(Registered) && test.Needed(_ => false, new()).Count == 0,
            "no vacuous success or test against an unregistered item");
        foreach (var slots in new Slot[][]
        {
            [], [slot with { Id = 999 }], [slot, slot with { Blocked = true }], [slot with { Hidden = true }],
            [slot with { Map = true }], [slot with { Collectable = true }], [slot with { Crystal = true }],
            [slot with { Blocked = true }], [slot with { Chance = 0 }]
        })
        {
            var invalid = window with { Slots = slots };
            Check(Next(test, invalid).Step == Step.Leave &&
                test.UnresolvedTarget(invalid, [item.ItemId], 1, 200) == item, "invalid or ambiguous slot");
        }
        Check(Next(test, window with { Quick = true }).Step == Step.Leave &&
            Next(test, window with { Masterpiece = item.ItemId }).Step == Step.Leave &&
            Next(test, window, 0).Step == Step.Leave, "quick gathering, collectible window and full bags");
        Check(Next(Begin(route with { Node = node with { Kind = NodeKind.Timed } }), window).Step == Step.Leave &&
            Next(Begin(route with { Targets = [item, item with { ItemId = 102 }] }), window).Step == Step.Leave,
            "registered fallback is restricted to one target at a regular node");

        var hit = Send(test);
        test.Observe(start, Registered);
        Check(!hit.Complete(spent, test, 800) && !test.AllVerified(Registered) &&
            Next(test, spent).Step == Step.Leave, "old registration and spent integrity cannot substitute for a gain");
        test.Observe(gain, Registered);
        Check(!hit.Complete(spent, test, 649) && !hit.Complete(window, test, 1000) && !test.AllVerified(Registered),
            "wait for debounce and an exact integrity change");
        Check(hit.Complete(spent, test, 1100) && test.AllVerified(Registered) && !test.AllVerified(_ => false) &&
            test.Receipts[item.ItemId] == 2 && test.Done.Count == 0, "verify only the fresh delta, never add a registration");
        test.Pending = null;
        Check(Next(test, spent).Step == Step.Leave && test.AllVerified(Registered) &&
            test.CleanupMode(DiscardMode.Full, false) == DiscardMode.Full &&
            test.CleanupMode(DiscardMode.Full, true) == DiscardMode.Preview &&
            test.CleanupMode(DiscardMode.Preview, false) == DiscardMode.Preview,
            "no replay and no change to the caller's cleanup grant or pause protection");
        test.Observe(start, Registered);
        Check(!test.AllVerified(Registered), "invalidate gain if inventory changes before settlement");

        var miss = Begin();
        var failed = Send(miss);
        miss.Observe(start, Registered);
        Check(failed.Complete(spent, miss, 3000) && !miss.AllVerified(Registered) &&
            Next(miss, spent).Step == Step.Leave, "unconfirmed swing ends without retry or receipt");

        foreach (var invalid in new[]
        {
            gain with { ContentId = 43 }, gain with { Stacks = [old with { Quantity = 9 }] },
            gain with { Stacks = [old with { Quantity = 8, Flags = 8 }] },
            gain with { Stacks = [old with { Slot = 3, Quantity = 8 }] },
            gain with { Stacks = [old with { Quantity = 4 }, old with { Slot = 3, Quantity = 4 }] },
            gain with { Stacks = [..gain.Stacks, new InventoryStack(0, 2, 102, 1, 0)] }
        })
        {
            var bad = Begin();
            var attempt = Send(bad);
            bad.Observe(invalid, Registered);
            bad.Observe(gain, Registered);
            Check(!attempt.Complete(spent, bad, 1000) && !bad.AllVerified(Registered),
                "a conflicting inventory change cannot become a valid test receipt");
        }
        var changed = Begin();
        var change = Send(changed);
        changed.Observe(gain with { Stacks = [old with { Quantity = 7 }] }, Registered);
        changed.Observe(gain, Registered);
        Check(!change.Complete(spent, changed, 1000) && !changed.AllVerified(Registered),
            "a second change cannot enlarge the receipt");
        var extra = Begin();
        var extraHit = Send(extra);
        extra.Observe(start with { Stacks = [old, old with { Slot = 2, Quantity = 1 }] }, Registered);
        Check(extraHit.Complete(spent, extra, 1000) && extra.AllVerified(Registered) &&
            extra.Receipts[item.ItemId] == 1, "one new stack alongside old stock");
        var last = Begin();
        Send(last, 1);
        last.ClosedAt = 750;
        last.Observe(start, Registered);
        Check(!last.AllVerified(Registered), "last-use closure alone is insufficient");
        last.Observe(gain, Registered);
        Check(last.AllVerified(Registered) && last.Done.Count == 0, "late gain after natural closure");
        var early = Begin();
        Send(early);
        early.ClosedAt = 750;
        early.Observe(gain, Registered);
        Check(!early.AllVerified(Registered), "manual close cannot confirm a swing with integrity remaining");

        var ordinary = Begin(route with { RegisteredTest = false });
        Check(ordinary.Needed(Registered, new()).Count == 0, "normal mode skips existing registrations");
        var original = Send(ordinary);
        ordinary.Observe(gain, Registered);
        Check(!original.Complete(spent, ordinary, 1000) && !ordinary.AllVerified(Registered),
            "normal mode still needs a new registration");
        Console.WriteLine($"PASS: {checks} registered-item single-hit and receipt checks.");
    }
}
