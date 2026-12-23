using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class RollTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException($"Roll: {label}");
    }

    internal static void Run()
    {
        var node = new GatheringNode(11, 1, GatheringJob.Miner, 0, 90, 22, "T", "Z", NodeKind.Regular, []);
        var source = new GatheringEntry(37694, 500, "Prime", 90, false, true, false, [node]) { SublimeVariantId = 501 };
        var result = source with { ItemId = 37695, GatheringItemId = 501, Name = "Sublime", Sublime = true, SublimeVariantId = 0 };
        var route = new Route(node, source, [source, result], 0, 0, new(source, result));
        var already = source with { Gathered = true };
        var variantOnly = route with { Anchor = already, Targets = [result], Sublime = new(already, result) };
        var old = new InventoryStack(0, 5, source.ItemId, 1, 8) { SpiritbondOrCollectability = 1000 };
        var prime = old with { Slot = 1 };
        var another = old with { Slot = 8 };
        var variant = new InventoryStack(1, 0, result.ItemId, 1, 8) { SpiritbondOrCollectability = 1000 };
        static InventorySnapshot Bags(params InventoryStack[] stacks) => new(42, stacks);
        var start = Bags(old);
        var one = Bags(prime, old);
        var two = Bags(prime, old, another);
        var three = Bags(prime, old, another, variant);
        Frame Window(int integrity) => new(integrity, 4, [], true, false, source.ItemId, 1000, 1000);
        bool OnlySource(uint id) => id == source.GatheringItemId;
        bool Both(uint id) => id == source.GatheringItemId || id == result.GatheringItemId;
        Pending Send(Visit visit, int integrity)
        {
            var hit = new Pending(new(Step.Roll, source.ItemId), Window(integrity), visit.Last, 100, 1);
            visit.Planner.Sent(hit.Action);
            visit.Pending = hit;
            return hit;
        }

        var visit = new Visit(variantOnly, 11, start, 1);
        Check(visit.Targets.ContainsKey(source.ItemId) && visit.Planner.Goal == variantOnly.Sublime, "include pre-owned source");
        var first = Send(visit, 3);
        visit.Observe(start, OnlySource);
        Check(!first.Complete(Window(2), visit, 3000) && !visit.AllVerified(OnlySource), "already registered is not a receipt");
        visit.Observe(one, OnlySource);
        Check(!first.Complete(Window(3), visit, 3500) && !visit.AllVerified(OnlySource), "also require durability change");
        Check(first.Complete(Window(2), visit, 4000) && first.ConfirmedRoll == source.ItemId, "first hit");
        visit.Observe(one, OnlySource);
        Check(first.Complete(Window(2), visit, 4100) && visit.Receipts[source.ItemId] == 1 &&
              visit.Done.Count == 0 && visit.AllVerified(OnlySource), "idempotent and no credit for prior registration");

        var second = Send(visit, 2);
        visit.Observe(one, OnlySource);
        Check(!second.Complete(Window(1), visit, 4000) && !visit.AllVerified(OnlySource), "no reuse of previous receipt");
        visit.Observe(two, OnlySource);
        Check(second.Complete(Window(1), visit, 4500) && visit.Receipts[source.ItemId] == 2, "two original receipts");
        var last = Send(visit, 1);
        visit.ClosedAt = 800;
        visit.Observe(two, Both);
        Check(last.ConfirmedRoll == 0 && !visit.AllVerified(Both), "natural close alone is not success");
        visit.Observe(three, OnlySource);
        Check(last.ConfirmedRoll == 0 && !visit.AllVerified(OnlySource), "variant awaits its own registration");
        visit.Observe(three, Both);
        visit.Observe(three, Both);
        Check(last.ConfirmedRoll == result.ItemId && visit.Receipts[result.ItemId] == 1 &&
              visit.Receipts[source.ItemId] == 2 && visit.Done.SetEquals([result.ItemId]) &&
              visit.Planner.BothRollsReceived && visit.AllVerified(Both) && !visit.AllVerified(OnlySource),
              "final mixed ledger and registration recheck");

        // The first sublime can light up both log bits. It is not a physical prime.
        var timed = route with { Node = node with { Kind = NodeKind.Timed, Windows = [new(0,120)] } };
        var reversed = new Visit(timed, 11, start, 1);
        reversed.Planner.Sent(new(Step.Open, source.ItemId));
        var direct = Send(reversed, 4);
        reversed.Observe(Bags(old, variant), Both);
        Check(direct.Complete(Window(3), reversed, 1000) && reversed.Done.Count == 2 &&
              !reversed.Planner.BothRollsReceived && reversed.Receipts.Count == 1, "direct sublime is just one drop");
        HashSet<uint> remaining = [];
        Decision Next(Frame frame) => reversed.Planner.Decide(frame, remaining, false, false, 600, _ => true,
            false, false, reversed.DecisionQuota(0, remaining), reversed.Last.FreeSlots);
        Check(Next(Window(3)) == new Decision(Step.Roll, source.ItemId), "continue for prime despite completed log and quota");
        var followUp = Send(reversed, 3);
        reversed.Observe(Bags(prime, old, variant), Both);
        Check(!followUp.Complete(Window(3), reversed, 1200) && !reversed.Planner.BothRollsReceived,
            "wait for the second integrity update");
        Check(followUp.Complete(Window(2), reversed, 1500) && reversed.Planner.BothRollsReceived &&
              reversed.Receipts[source.ItemId] == 1 && reversed.Receipts[result.ItemId] == 1 &&
              reversed.AllVerified(Both), "two drops with two uses left");
        var back = Next(Window(2));
        Check(back.Step == Step.Back, "both results end collection even in a capped window with two uses left");
        reversed.Pending = new(back, Window(2), reversed.Last, 1600, 0);
        reversed.Planner.Sent(back);
        reversed.Observe(reversed.Last, Both);
        var ordinary = new Frame(2, 4, [new(source.ItemId, false, true, false, 100)], true, false);
        Check(!reversed.Pending.Complete(Window(2), reversed, 2300) &&
              reversed.Pending.Complete(ordinary, reversed, 2400), "wait for the ordinary window before leaving");
        var leave = Next(ordinary);
        Check(leave.Step == Step.Leave, "exit immediately without another roll");
        reversed.Pending = new(leave, ordinary, reversed.Last, 2500, 0);
        reversed.Planner.Sent(leave);
        reversed.ClosedAt = 3100;
        reversed.Observe(reversed.Last, Both);
        Check(reversed.AllVerified(Both) && !reversed.AllVerified(OnlySource) &&
              reversed.Done.Count == 2 && reversed.ConfirmedRolls == 2 && reversed.Planner.RollCount == 2 &&
              reversed.Receipts[source.ItemId] == 1 && reversed.Receipts[result.ItemId] == 1 &&
              reversed.Last.Stacks.Contains(old), "cleanup retains just the two fresh receipts after early exit");

        var simultaneous = new Visit(route, 11, start, 2, false);
        var hit = Send(simultaneous, 1);
        simultaneous.Observe(Bags(old, variant), Both);
        simultaneous.Planner.Revisit = true;
        Check(!simultaneous.Planner.RepeatSublime && hit.Complete(Window(4), simultaneous, 1000) &&
              simultaneous.Done.SetEquals([source.ItemId, result.ItemId]) && simultaneous.Receipts.Count == 1 &&
              simultaneous.AllVerified(Both), "revisit and two new bits from one variant");

        var filtered = new Visit(route with { Targets = [result] }, 11, start, 1);
        var filteredHit = Send(filtered, 2);
        filtered.Observe(one, OnlySource);
        Check(filteredHit.Complete(Window(1), filtered, 1000) && filtered.Done.Count == 0 &&
              filtered.AllVerified(OnlySource), "new but out-of-scope source is not progress");

        foreach (var invalid in new[]
        {
            Bags(prime with { SpiritbondOrCollectability = 999 }, old),
            Bags(prime with { Quantity = 2 }, old),
            Bags(prime with { Flags = 0 }, old),
            Bags(prime, old with { Slot = 6 }),
            Bags(prime, old, variant),
            Bags(old, new InventoryStack(2, 0, 1234, 1, 8) { SpiritbondOrCollectability = 1000 }),
            one with { ContentId = 43 },
        })
        {
            var bad = new Visit(route, 11, start, 2);
            var action = Send(bad, 2);
            bad.Observe(invalid, Both);
            bad.Observe(one, Both);
            Check(!action.Complete(Window(1), bad, 5000) && !bad.AllVerified(Both) &&
                  !bad.CanClean && bad.Receipts.Count == 0, "ambiguous gain stays invalid");
        }

        var early = new Visit(route, 11, start, 2);
        var earlyHit = Send(early, 2);
        early.ClosedAt = 1000;
        early.Observe(one, Both);
        Check(earlyHit.ConfirmedRoll == 0 && !early.AllVerified(Both), "manual close with remaining integrity");
        early.Pending = null;
        Check(!early.AllVerified(Both), "clearing pending cannot erase a missing confirmation");

        var initial = Window(3) with { Value = 200 };
        var boosted = initial with { Scrutiny = true };
        var focus = new Pending(new(Step.Scrutiny, source.ItemId), initial, start, 0, 0);
        Check(!focus.Complete(initial, early, 3000) && focus.Complete(boosted, early, 3000), "scrutiny activation");
        foreach (var step in new[] { Step.Refine, Step.Brazen, Step.Scour })
        {
            var appraisal = new Pending(new(step, source.ItemId), boosted, start, 0, 0);
            Check(!appraisal.Complete(initial, early, 3000) &&
                  !appraisal.Complete(boosted with { Value = 600 }, early, 3000) &&
                  appraisal.Complete(initial with { Value = 600 }, early, 3000), "appraisal requires value and consumed scrutiny");
        }
    }
}
