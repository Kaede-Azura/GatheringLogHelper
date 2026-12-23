using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class HiddenRetryTests
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string text)
        {
            if (!ok) throw new InvalidOperationException($"Hidden retry: {text}");
            ++checks;
        }

        var node = new GatheringNode(11, 1, GatheringJob.Botanist, 2, 50, 22, "T", "Z", NodeKind.Regular, []);
        var seed = new GatheringEntry(101, 51, "种子", 50, true, false, false, [node]);
        var leaf = new GatheringEntry(102, 52, "叶", 50, false, false, false, [node]);
        var world = new World(0, 22, node.Job, 100, 100, 4000, 199);
        var goal = new SessionGoal(new() { Goal = GoalMode.All }, [seed, leaf], []);
        var route = Routes.Plan([seed], goal.Filter, world, new(), 0).Single();
        var shard = new Slot(2, false, false, true, 100);
        var shown = new Slot(seed.ItemId, true, false, false, 100);
        var empty = new Frame(4, 4, [shard], false, false);
        var wrong = empty with { Slots = [shard, shown with { Id = 999 }] };
        var bags = new InventorySnapshot(77, []);
        Visit Start(Route? r = null) => new(r ?? route, node.PointId, bags, 2);
        Decision Next(Visit v, Frame f, int gp = 199, bool refresh = true) =>
            v.Decide(f, v.Route.Targets.Select(t => t.ItemId).Except(v.Done).ToHashSet(),
                goal, gp, s => s == Step.Reveal, refresh, false, 10).Action;
        Visit Rotate()
        {
            var v = Start();
            var hit = Next(v, wrong);
            Check(hit == new Decision(Step.Refresh, shard.Id), "another seed permits a shard hit");
            v.Planner.Sent(hit);
            Check(Next(v, wrong with { Integrity = 3, Touched = true }).Step == Step.Leave &&
                v.HiddenAbsent && v.Planner.Attempted.Count == 0, "one shard only, no real attempt");
            return v;
        }

        // Probe the live cooldown only after the count and GP gates both pass.
        static long? Unexpected(long _) => throw new InvalidOperationException("Early cooldown lookup");
        foreach (bool recoverGp in new[] { false, true })
        {
            var visits = new Visits();
            for (int i = 1; i <= 9; ++i)
            {
                var miss = visits.Complete(Rotate(), i * 15000, 1, 10, 199, Unexpected);
                Check(miss.HiddenMisses == i && miss.RetryAt == null && visits.CanVisit(1, i * 15000) &&
                    visits.Reasons.Count == 0, "refreshes do not consume the ordinary limit");
            }
            long now = 150000;
            if (recoverGp)
            {
                Check(visits.Complete(Rotate(), now, 1, 10, 200, Unexpected).HiddenMisses == 10 &&
                    visits.CanVisit(1, now), "200 GP permits Reveal");
                now += 15000;
                Check(visits.Complete(Rotate(), now, 1, 10, 199, _ => null).HiddenMisses == 11 &&
                    visits.CanVisit(1, now), "no positive cooldown, keep trying");
                now += 15000;
            }
            var wait = visits.Complete(Rotate(), now, 1, 10, 199, t => t + 60000);
            Check(wait.HiddenMisses == (recoverGp ? 12 : 10) && wait.RetryAt == now + 60000 &&
                visits.Cooling(now) && !visits.CanVisit(1, now) && visits.CanVisit(2, now), "only this station waits");
            long resume = now + (recoverGp ? 15000 : 60000);
            Check(Routes.Plan([seed], goal.Filter, world, visits, resume - 1).Count == 0 &&
                Routes.Plan([seed], goal.Filter, world with { Gp = recoverGp ? 200 : 199 }, visits, resume).Count == 1 &&
                !visits.Cooling(resume), "resume on GP recovery or exact cooldown end");
            Check(visits.Complete(Rotate(), resume, 1).HiddenMisses == 1, "new streak after a temporary switch");
        }

        var history = new Visits();
        var absent = Start();
        Check(Next(absent, empty, refresh: false).Step == Step.Leave &&
            history.Complete(absent, 0, 1).HiddenMisses == 1 && history.Used(11, 1000), "no shard needed");
        var revisit = Start();
        revisit.Planner.Revisit = true;
        Check(Next(revisit, empty).Step == Step.Leave && history.Complete(revisit, 1000, 1).HiddenMisses == 0 &&
            !history.Used(11, 12000) && history.CanVisit(1, 1000), "reopening neither counts nor extends point lock");
        var reset = Rotate();
        reset.Planner.Revisit = true;
        Check(history.Complete(reset, 15000, 1).HiddenMisses == 2, "rediscovery after shard retains first observation");

        var found = Start();
        var reveal = Next(found, empty, 200);
        found.Planner.Sent(reveal);
        var visible = empty with { Slots = [shard, shown] };
        var gather = Next(found, visible, 0);
        Check(reveal.Step == Step.Reveal && gather == new Decision(Step.Gather, seed.ItemId) &&
            !found.HiddenAbsent, "Reveal actually exposed the requested seed");
        found.Planner.Sent(gather);
        var pending = new Pending(gather, visible, bags, 30000, 1);
        Check(pending.Complete(visible with { Integrity = 3 }, found, 33000) &&
            history.Complete(found, 33000, 1).HiddenMisses == 0 && !history.CanVisit(1, 33000) &&
            history.CanVisit(1, 213000), "failed real swing uses the ordinary allowance");
        Check(history.Complete(Rotate(), 213000, 1).HiddenMisses == 1, "appearance clears prior absence streak");

        var mixed = Start(route with { Targets = [seed, leaf] });
        Check(Next(mixed, empty).Step == Step.Leave && !mixed.HiddenAbsent &&
            mixed.UnresolvedTarget(empty, [seed.ItemId, leaf.ItemId], 2, 4000) == leaf,
            "a missing ordinary slot must be checked before any shard hit");
        var harvest = Next(mixed, empty with { Slots = [shard, new(leaf.ItemId, false, false, false, 100)] });
        mixed.Planner.Sent(harvest);
        mixed.MarkDone(leaf.ItemId);
        Check(harvest == new Decision(Step.Gather, leaf.ItemId) && Next(mixed, empty).Step == Step.Leave &&
            history.Complete(mixed, 228000, 1).HiddenMisses == 0 && history.Reasons.Count == 0 &&
            history.Complete(Rotate(), 243000, 1).HiddenMisses == 1, "ordinary progress clears both counters");

        var timed = Start(route with { Node = node with { Kind = NodeKind.Timed, Windows = [new(0, 120)] },
            MinutesLeft = 1 });
        Check(Next(timed, empty).Step == Step.Leave && timed.HiddenAbsent, "no timed shard refresh");
        timed.Closing = new(0);
        var expired = new Visits();
        Check(expired.Complete(timed, 0, 1).HiddenMisses == 0 && !expired.CanVisit(1, 1000) &&
            expired.CanVisit(1, 4000), "natural expiry keeps its own short window guard");
        Console.WriteLine($"PASS: {checks} hidden retry and ordinary failure checks.");
    }
}
