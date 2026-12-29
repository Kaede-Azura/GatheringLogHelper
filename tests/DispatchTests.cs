using FFXIVClientStructs.FFXIV.Client.Game.Event;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class DispatchTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException($"Dispatch: {label}");
    }

    internal static void Run()
    {
        // GBR can open the addon by object ID between two target samples.
        const ulong a = 0x100000003, b = 0x100000004;
        static EventState Gathering(ulong id) => new()
        {
            EventId = new() { ContentId = EventHandlerContent.GatheringPoint },
            ObjectId = new() { Id = id }
        };
        var first = Gathering(a);
        var second = Gathering(b);
        Check(GatheringWindowAdapter.GatheringObjectId(first, default, 0, null, 0) == a &&
              GatheringWindowAdapter.GatheringObjectId(default, second, 0, null, a) == b &&
              GatheringWindowAdapter.GatheringObjectId(second, second, 0, b, a) == b,
            "current event identifies the clicked point even without a selected target or with a stale prior target");
        Check(GatheringWindowAdapter.GatheringObjectId(first, second, a, a, a) == 0 &&
              GatheringWindowAdapter.GatheringObjectId(default, second, 0, a, a) == 0 &&
              GatheringWindowAdapter.GatheringObjectId(default, default, 0, null, 0) == 0,
            "conflicting events, changed selection and missing IDs cannot authorize a visit");
        var unrelated = first;
        unrelated.EventId = default;
        Check(GatheringWindowAdapter.GatheringObjectId(unrelated, Gathering(0xE0000000), b, null, 0) == b &&
              GatheringWindowAdapter.GatheringObjectId(default, default, 0, null, a) == a &&
              GatheringWindowAdapter.GatheringObjectId(default, default, 0, b, 0) == b,
            "ignore unrelated events, keep scene, recent and current target support");
        Check(RunController.InGatheringRange(new(2, -2.9f, 2)) &&
              !RunController.InGatheringRange(new(3.5f, 0, 0)) && !RunController.InGatheringRange(new(2, 0, 3)) &&
              !RunController.InGatheringRange(new(0, 3, 0)) && !RunController.InGatheringRange(new(float.NaN, 0, 0)),
            "require both a reachable horizontal position and the correct floor");

        int calls = 0;
        foreach (uint status in new[] { 1u, 562u, uint.MaxValue })
        {
            var blocked = DispatchResult.Use(status, () => { calls++; return true; });
            Check(!blocked.Sent && blocked.Status == status && calls == 0, "blocked action never submitted");
        }
        var refused = DispatchResult.Use(0, () => { calls++; return false; });
        Check(!refused.Sent && refused.Status == 0 && calls == 1, "ambiguous submission is not a retryable wait");
        calls = 0;
        var submitted = DispatchResult.Use(0, () => { calls++; return true; });
        Check(submitted == DispatchResult.Submitted && submitted.Sent && submitted.Status == 0 && calls == 1,
            "ready action submitted once");

        var collect = new Decision(Step.Collect, 104);
        var roll = new Decision(Step.Roll, 104);
        var frame = new Frame(2, 4, [], true, false, 104, 275, 1000);
        var full = frame with { Value = 1000 };
        Check(GatheringWindowAdapter.CanCollect(collect, frame) && GatheringWindowAdapter.CanCollect(roll, full),
            "ordinary and full-value collection");
        foreach (var action in new[] { collect, roll })
        {
            foreach (var invalid in new Frame?[]
            {
                null, full with { Masterpiece = 0 }, full with { Masterpiece = 105 }, full with { Quick = true },
                full with { Integrity = 0 }, full with { Value = 0 }, full with { Value = -1 }
            })
                Check(!GatheringWindowAdapter.CanCollect(action, invalid), $"reject stale {action.Step} target");
        }
        Check(!GatheringWindowAdapter.CanCollect(new(Step.Collect), frame with { Masterpiece = 0 }) &&
              !GatheringWindowAdapter.CanCollect(new(Step.Refine, 104), full), "reject missing target and wrong action");
        foreach (var invalid in new[] { full with { Value = 999 }, full with { Value = 1001 },
                     full with { MaxValue = 1100 }, full with { Value = 900, MaxValue = 900 } })
            Check(!GatheringWindowAdapter.CanCollect(roll, invalid), "roll requires exactly 1000/1000");

        var old = new InventoryStack(0, 3, 104, 1, 8) { SpiritbondOrCollectability = 275 };
        var fresh = old with { Slot = 4 };
        var before = new InventorySnapshot(42, [old]);
        var after = new InventorySnapshot(42, [old, fresh]);
        var wait = new WaitingSkill(collect, frame, before, 562);
        Check(wait.Matches(frame with { Slots = [] }, new(42, [old])), "equal values across fresh snapshots");
        foreach (var changed in new[] { frame with { Masterpiece = 0 }, frame with { Masterpiece = 105 },
                     frame with { Value = 276 }, frame with { MaxValue = 999 }, frame with { Integrity = 1 },
                     frame with { Max = 5 }, frame with { Quick = true } })
            Check(!wait.Matches(changed, before), "window changed while waiting");
        foreach (var changed in new[] { after, before with { ContentId = 43 },
                     before with { Stacks = [old with { Slot = 4 }] },
                     before with { Stacks = [old with { SpiritbondOrCollectability = 276 }] } })
            Check(!wait.Matches(frame, changed), "character or bag changed while waiting");

        var node = new GatheringNode(11, 1, GatheringJob.Miner, 0, 90, 22, "T", "Z", NodeKind.Regular, []);
        var item = new GatheringEntry(104, 54, "Collectable", 90, false, true, false, [node]);
        var route = new Route(node, item, [item], 0, 0);
        var opening = new Visit(route, 11, before, 1) { LastDecisionFrame = frame };
        var empty = new Frame(4, 4, [], false, false);
        var loaded = empty with { Slots = [new(104, false, true, false, 100)] };
        Check(opening.WaitForOpening(null, 350) && opening.LastDecisionFrame == null &&
              opening.WaitForOpening(null, 1499) && !opening.WaitForOpening(null, 1500),
            "brief window loss is not settlement, persistent closure must stop");
        Check(opening.WaitForOpening(empty, 1800) && !opening.WaitForOpening(loaded, 1900) &&
              !opening.WaitForOpening(frame, 2000) && opening.Receipts.Count == 0,
            "integrity can arrive before slots, without hiding a valid collectible window");
        opening.Planner.Sent(new(Step.Open, 104));
        Check(!opening.WaitForOpening(null, 400) && !opening.WaitForOpening(empty, 500),
            "opening grace never consumes a dispatched operation");
        Console.WriteLine("PASS: gathering event identity, interaction range and first-action handoff.");
        bool Registered(uint id) => id == item.GatheringItemId;
        var depleted = frame with { Integrity = 1 };
        (Visit Visit, Pending Hit) Sent()
        {
            var hit = new Pending(collect, frame, before, 100, 2);
            var visit = new Visit(route, 11, before, 1) { Pending = hit };
            visit.Planner.Sent(new(Step.Open, 104));
            visit.Planner.Sent(new(Step.Refine, 104));
            visit.Planner.Sent(collect);
            return (visit, hit);
        }

        var waiting = new Visit(route, 11, before, 1) { Waiting = wait };
        waiting.Observe(before, Registered);
        Check(waiting.Pending == null && waiting.Planner.Attempted.Count == 0 && waiting.Done.Count == 0 &&
              waiting.Receipts.Count == 0, "waiting cannot create an attempt or a receipt");
        var refine = new Pending(new(Step.Refine, 104), frame with { Value = 0 }, before, 100, 0);
        Check(!refine.Complete(frame with { Masterpiece = 0 }, waiting, 1200) &&
              !refine.Complete(frame with { Masterpiece = 105 }, waiting, 1200) &&
              refine.Complete(frame, waiting, 1200), "refinement receipt must belong to the same item");

        foreach (bool logFirst in new[] { true, false })
        {
            var (visit, hit) = Sent();
            visit.Observe(logFirst ? before : after, id => logFirst && Registered(id));
            Check(!hit.Complete(depleted, visit, 1200) && !visit.AllVerified(Registered),
                "neither the log nor the bag alone confirms collection");
            visit.Observe(after, Registered);
            visit.Observe(after, Registered);
            Check(hit.Complete(depleted, visit, 1500) && visit.AllVerified(Registered) &&
                  visit.Receipts.Count == 1 && visit.Receipts[104] == 1 && visit.Done.SetEquals([104u]),
                "one idempotent receipt irrespective of packet order");
        }
        var (ambiguous, _) = Sent();
        ambiguous.Observe(new(42, [old, fresh, fresh with { Slot = 5 }]), Registered);
        Check(!ambiguous.AllVerified(Registered) && ambiguous.Receipts.Count == 0,
            "a collect action cannot credit two new collectibles");
        var (missed, failedHit) = Sent();
        missed.Observe(before, _ => false);
        Check(!failedHit.Complete(frame, missed, 4000) && failedHit.Complete(depleted, missed, 4000) &&
              !missed.CanClean && missed.Receipts.Count == 0 && missed.Planner.Attempted.Contains(104) &&
              missed.Planner.Decide(depleted, new HashSet<uint> { 104 }, false, true, 700, _ => true, true, true)
                  .Step == Step.Back,
            "lost hit consumes the attempt without enabling cleanup");
    }
}
