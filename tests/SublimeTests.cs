using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class SublimeTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Sublime: {reason}");
            count++;
        }

        const uint prime = 37694, result = 37695;
        var node = new GatheringNode(11, 834, GatheringJob.Miner, 0, 90, 22, "T", "Z",
            NodeKind.Timed, [new(0, 120)]);
        var source = new GatheringEntry(prime, 704, "Prime", 90, false, true, true, [node], 3700)
            { SublimeVariantId = 705 };
        var variant = new GatheringEntry(result, 705, "Sublime", 90, false, true, false, [node], 3700)
            { Sublime = true };
        var world = new World(60,22,GatheringJob.Miner,100,100,4000,700);
        var filter = new Filter(Scope: ItemScope.Sublime);
        var route = Routes.Plan([source, variant], filter, world, new(), 0).Single();
        Check(route.Anchor == source && route.Targets.SequenceEqual([variant]), "use already registered prime");
        Check(Routes.Plan([variant], filter, world, new(), 0).Count == 0, "no orphan routes");
        Check(Routes.Plan([variant, source with { Nodes = [node with { BaseId = 1 }] }],
            filter, world, new(), 0).Count == 0, "no source on a different node");
        Check(Routes.Plan([variant, source], filter, world with { Perception = 3699 },
            new(), 0).Count == 0, "perception requirement");
        Check(Routes.Plan([variant, source], filter, world with { Minute = 120 },
            new(), 0).Count == 0, "window end");
        var primaryOnly = Routes.Plan([variant with { Gathered = true }, source with { Gathered = false }],
            new(), world, new(), 0).Single();
        Check(primaryOnly.Sublime == null && primaryOnly.Anchor.ItemId == prime, "ordinary once sublime is known");

        var planner = new NodePlanner { Goal = route.Sublime };
        HashSet<uint> needed = [result];
        var primeSlot = new Slot(prime, false, true, false, 100);
        var slots = new Frame(6, 6, [primeSlot], false, false);
        var normal = new Frame(6, 6, [], true, false, prime, 0, 1000, 200, 150, 100);
        var boosted = normal with { Scrutiny = true, Scour = 450, Meticulous = 400, BrazenMin = 350 };
        var max = normal with { Value = 1000, Integrity = 3, Scour = 0, Meticulous = 0, BrazenMin = 0 };
        Decision Next(Frame frame, int gp = 0, int free = 8, bool wise = false, int quota = 5)
            => planner.Decide(frame, needed, false, false, gp, s => s != Step.Wise || wise, false, true, quota, free);
        void Send(Frame frame, int gp, Step step, uint id = prime)
        {
            var d = Next(frame, gp);
            Check(d.Step == step && d.Id == id, $"expected {step} on {id}, got {d}");
            planner.Sent(d);
        }
        var mixed = slots with { Slots = [primeSlot, new(100, false, false, false, 95)] };
        needed.Add(100);
        Send(mixed, 400, Step.Gather, 100);
        Check(planner.Required == 5, "budget two scrutinies before optional boosts");
        needed.Remove(100);
        Check(Next(slots with { Slots = [primeSlot with { Id = result }] }).Step == Step.Leave,
            "no synthetic variant slot");
        Check(Next(slots with { Slots = [primeSlot with { Blocked = true }] }).Step == Step.Leave,
            "perception-blocked slot");
        foreach (int availableGp in new[] { 300, 350, 400, 500, 699 })
            Check(Next(slots with { Integrity=1 }, availableGp).Step == Step.Restore,
                $"restore the minimum before reserving Scrutiny GP at {availableGp}");
        Check(Next(slots with {Integrity=1},299).Step==Step.Leave &&
              Next(slots with {Integrity=1},0,wise:true).Step==Step.Wise,
            "respect GP cost and prefer the free restore");
        Check(Next(slots with {Slots=[primeSlot with {Chance=95}]},800).Step==Step.Open,
            "no ordinary boost on a collectible slot");
        Send(slots, 400, Step.Open);
        Check(Next(normal with { MaxValue = 0 }).Step == Step.Wait &&
            Next(normal with { Scour = 0 }).Step == Step.Wait, "invalid preview");
        Send(normal, 400, Step.Scrutiny);
        Send(boosted, 200, Step.Scour);
        Send(normal with { Value = 450, Integrity = 5 }, 200, Step.Scrutiny);
        Check(Next(boosted with { Value = 450, Integrity = 5, Meticulous = 350 }).Step == Step.Scour,
            "preserve normal scour when cautious pair would fall short");
        Send(boosted with { Value = 450, Integrity = 5 }, 0, Step.Refine);
        Send(normal with { Value = 850, Integrity = 4 }, 0, Step.Refine);
        Check(Next(normal with { Value = 999 }).Step != Step.Roll, "no roll at 999");
        Check(Next(max with { MaxValue = 1100 }).Step == Step.Wait, "unknown cap");
        Send(max, 0, Step.Roll);
        planner.ConfirmRoll(result);
        needed.Clear();
        Send(max with { Integrity = 2 }, 0, Step.Roll);
        planner.ConfirmRoll(result);
        Check(planner.RollCount == 2 && !planner.Attempted.Contains(prime), "separate repeated roll count");
        Check(Next(max with { Value = 0 }).Step == Step.Back, "no restart after value reset");
        Check(Next(max, quota: 0).Step == Step.Roll, "keep the current capped window after the achievement");
        Check(Next(max, 600, quota: 0).Step == Step.Roll &&
              Next(max with { Integrity = 1 }, 600, quota: 0).Step == Step.Restore &&
              Next(max with { Integrity = 1 }, 600, wise: true, quota: 0).Step == Step.Wise,
            "a missing physical outcome still permits one restore at the last use after the log completes");
        Check(Next(max, 600, free: 0, quota: 0).Step == Step.Back &&
              Next(max with { Value = 999 }, 600, quota: 0).Step == Step.Back,
            "a full bag or lost cap stops post-registration rolls");
        planner.Revisit = true;
        Check(Next(max, 600, wise: true, quota: 0).Step == Step.Back,
            "a fresh node never inherits the previous capped window");
        planner.Revisit = false;
        Send(max with { Value = 0 }, 0, Step.Back, 0);
        Check(Next(slots).Step == Step.Leave, "completed goal never opens a new window");
        needed.Add(result);
        Check(Next(slots).Step == Step.Leave, "never reopen same point");

        // Two uses plus two paid restorations, one at a time even with a high cap.
        // The first roll registers the variant before any GP can be spent.
        // Every receipt is the same variant. The old source log bit is not a receipt at this node.
        foreach (int cap in new[] { 6, 2 })
        {
            planner = new() { Goal = route.Sublime, Opened = prime };
            needed.Add(result);
            var live = max with { Integrity = 2, Max = cap };
            int gp = 600, free = 8, quota = 1, rolls = 0, restores = 0;
            foreach (var expected in new[] { Step.Roll, Step.Restore, Step.Roll, Step.Restore, Step.Roll, Step.Roll })
            {
                var d = Next(live, gp, free, wise: false, quota: quota);
                Check(d.Step == expected, $"cap {cap}, integrity {live.Integrity}, GP {gp}: expected {expected}, got {d}");
                if (d.Step == Step.Restore)
                {
                    Check(gp >= 300 && live.Integrity == 1 && free > 1, "only fund one extra use at the last hit");
                    gp -= 300;
                    restores++;
                    live = live with { Integrity = live.Integrity + 1 };
                }
                else
                {
                    Check(d.Step == Step.Roll && d.Id == prime, $"expected a capped roll, got {d}");
                    rolls++;
                    free--;
                    live = live with { Integrity = live.Integrity - 1 };
                    needed.Remove(result);
                    quota = 0;
                }
                planner.Sent(d);
                if (d.Step == Step.Roll) planner.ConfirmRoll(result);
            }
            Check(live.Integrity == 0 && gp == 0 && restores == 2 && rolls == 4 && planner.RollCount == 4 && free == 4,
                $"two integrity and 600 GP give four rolls at cap {cap}");
            Check(Next(slots, 600, quota: 0).Step == Step.Leave, "quota still applies outside the capped window");
        }

        foreach (uint first in new[] { prime, result })
        {
            planner = new() { Goal = route.Sublime };
            planner.Sent(new(Step.Open, prime));
            needed.Add(result);
            var pairStart = max with { Integrity = 2 };
            var last = max with { Integrity = 1 };
            Send(pairStart, 600, Step.Roll);
            planner.ConfirmRoll(first);
            needed.Clear();
            var restore = Next(last, 600, quota: 0);
            Check(restore.Step == Step.Restore, "restore once after the first drop with one use left");
            planner.Sent(restore);
            var second = Next(pairStart, 300, wise: true, quota: 0);
            Check(second.Step == Step.Roll && second.Id == prime, "one distinct outcome still permits a second roll");
            planner.Sent(second);
            planner.ConfirmRoll(first == prime ? result : prime);
            // The pair ends all restoration even if the log lags or both skills are ready.
            if (first == prime) needed.Add(result);
            var stop = Next(last, 300, wise: true, quota: needed.Count);
            Check(stop.Step == Step.Back && planner.BothRollsReceived && planner.RollCount == 2,
                $"both outcomes end the capped window before a free or paid restore, first={first}");
            foreach (var live in new[] { last, pairStart, max, max with { Integrity = 6 },
                         last with { Value = 999 }, last with { MaxValue = 1100 } })
                Check(Next(live, 600, wise: true).Step == Step.Back &&
                      Next(live, 0, free: 0).Step == Step.Back, "remaining uses, GP and bag space cannot extend the pair");
            planner.Sent(stop);
            Check(Next(slots, 600, wise: true).Step == Step.Leave && planner.Opened == 0 && planner.RollCount == 2,
                "leave after returning to the ordinary window without reopening the source");
            planner.Revisit = true;
            Check(Next(mixed, 600, wise: true).Step == Step.Leave, "a revisit after the pair exits at full integrity");
        }
        needed.Add(result);
        planner = new() { Goal = route.Sublime, Opened = prime };
        Check(Next(max with { Integrity = 6 }, 600, wise: true).Step == Step.Roll,
            "no restore even with Wise at full integrity");
        Check(Next(max with { Integrity = 2 }, 600, wise: true).Step == Step.Roll,
            "spend the restored use before consuming a free restore");
        Check(Next(max, 299).Step == Step.Roll, "insufficient GP does not stall collection");
        foreach (int space in new[] { 1, 2, 3 })
            Check(Next(max, 600, free: space).Step == Step.Roll, "existing uses already cover all free slots");
        Check(Next(max, 600, free: 4).Step == Step.Roll, "do not spend GP early even with extra bag space");
        Check(Next(max, 600, free: 0, wise: true).Step == Step.Back, "no restore or roll with full bags");

        planner = new() { Goal = route.Sublime, RepeatSublime = false, Opened = prime };
        Check(Next(max, 600, wise: true).Step == Step.Roll, "single-roll mode never restores for extra rolls");
        Send(max with { Integrity = 1 }, 700, Step.Roll);
        planner.ConfirmRoll(result);
        Check(Next(max, 700).Step == Step.Back, "one roll option");
        needed.Clear();
        Check(Next(max, 700, quota: 0).Step == Step.Back, "single-roll mode stops even after success");
        needed.Add(result);
        planner = new() { Goal = route.Sublime, Opened = prime };
        Check(Next(normal with { Value = 800 }, 400).Step == Step.Scour, "no unnecessary scrutiny");
        Check(Next(normal with { Value = 725, BrazenMin = 300 }, 400).Step == Step.Brazen, "guaranteed brazen");
        Check(Next(normal with { Value = 725 }, 0).Step == Step.Scour, "never rely on brazen maximum");
        Check(Next(normal with { Integrity = 1, Value = 900 }, 0).Step == Step.Back, "skip submax variant");
        Check(Next(normal with { Integrity = 1, Value = 900 }, 300).Step == Step.Restore, "keep last use to collect");
        Check(Next(max with { Integrity = 1 }, 300).Step == Step.Restore, "fund extra roll");
        Check(Next(max with { Integrity = 1 }, 299).Step == Step.Roll, "use the last hit without waiting for GP");
        Check(Next(max with { Integrity = 1 }, 0, wise: true).Step == Step.Wise, "zero GP can still use a free restore");
        Check(Next(max with { Integrity = 1 }, 600, free: 1, wise: true).Step == Step.Roll,
            "neither free nor paid restoration when only the last hit fits");
        Check(Next(max with { Integrity = 1, Max = 1 }, 600, wise: true).Step == Step.Roll, "cannot restore past cap");
        Check(planner.Decide(max with { Integrity = 1 }, needed, false, false, 600, _ => false, false, false).Step
              == Step.Roll, "unavailable skills never force a wait at the last use");
        Check(Next(max with { Integrity = 1 }, 300, free: 1).Step == Step.Roll, "only one free slot");
        Check(Next(max with { Integrity = 1 }, 300, wise: true).Step == Step.Wise, "free restore first");
        needed.Add(prime);
        Check(Next(normal with {Integrity=1, Value=850, Scour=0, Meticulous=0},300).Step==Step.Restore &&
              Next(normal with {Integrity=1, Value=850, Scour=0, Meticulous=0},0).Step==Step.Collect,
            "a missing appraisal preview cannot stall the final use");
        Check(Next(normal with { Value = 700, Integrity = 1 }).Step == Step.Collect, "base log fallback");
        Check(NodePlanner.ResetAfterLastHit(Step.Roll, 1, normal), "revisit on last roll");
        planner.Revisit = true;
        Check(Next(max, 700).Step == Step.Back && Next(slots, 700).Step == Step.Leave, "revisit trumps roll");
        planner = new() { Opened = prime };
        Send(normal, 800, Step.Refine);
        Send(normal with { Value = 150 }, 800, Step.Collect);
        Check(Next(normal with { Value = 150 }).Step == Step.Back, "normal collectible remains one and done");
        Console.WriteLine($"PASS: {count} sublime strategy checks.");
    }
}
