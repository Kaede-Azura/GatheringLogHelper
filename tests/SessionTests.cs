using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using Newtonsoft.Json;

namespace GatheringLogHelper.Tests;

internal static class SessionTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Session: {reason}");
            count++;
        }

        const GatheringJob m = GatheringJob.Miner, b = GatheringJob.Botanist;
        var mine = new GatheringNode(11, 1, m, 0, 5, 22, "Mine", "A", NodeKind.Regular, []);
        var grove = mine with { Job = b, BaseId = 2, PointId = 12 };
        var timed = mine with { BaseId = 3, PointId = 13, Kind = NodeKind.Timed,
            Windows = [new(1380, 120), new(660, 120)] };
        var later = timed with { BaseId = 4, PointId = 14, Windows = [new(10, 30)] };
        var world = new World(1390, 22, m, 100, 100, 5000, 800);
        GatheringEntry Item(uint id, params GatheringNode[] nodes) =>
            new(id, id + 100, $"Item {id}", 1, false, false, false, nodes);
        GatheringEntry[] log = [Item(1, mine), Item(2, timed), Item(3, grove), Item(4, grove),
            Item(5, mine, grove) with { Gathered = true }, Item(6, later)];
        GatheringAchievement[] tiers =
        [
            new(10, m, "M1", 1, null), new(11, m, "M2", 2, null),
            new(12, b, "B1", 1, null), new(13, b, "B2", 2, null)
        ];
        var both = new SessionGoal(new() { ContinueNext = false }, log, tiers);
        var advance = new SessionGoal(new(), log, tiers);
        Check(both is { MinerTarget: 1, BotanistTarget: 1, Remaining: 2 } &&
            both.Quota(m) == 1 && both.Quota(b) == 1 && !both.Filter.Accept(log[4]), "shared excluded, separate quotas");
        log[0] = log[0] with { Gathered = true };
        both.Refresh(log, tiers);
        Check(both is { MinerTarget: 1, Remaining: 1 } && both.Quota(m) == 0 && !both.Filter.Accept(log[1]) &&
            both.Filter.Accept(log[2]), "one job must not proceed past its selected tier");
        log[2] = log[2] with { Gathered = true };
        both.Refresh(log, tiers);
        advance.Refresh(log, tiers);
        Check(both.Remaining == 0 && !both.Advance(log, tiers), "stop after both tiers when continuation is disabled");
        Check(advance.Advance(log, tiers) && advance is { MinerTarget: 2, BotanistTarget: 2, Remaining: 2 } &&
            !advance.Advance(log, tiers), "continue by default once both targets have been reached");
        var done = log.Select(e => e with { Gathered = true }).ToArray();
        advance.Refresh(done, tiers);
        Check(!advance.Advance(done, tiers) && advance.Remaining == 0, "end of tiers cannot loop");
        var one = new SessionGoal(new() { Goal = GoalMode.Milestone, GoalJob = m, ContinueNext = true }, log, tiers);
        Check(one is { MinerTarget: 2, BotanistTarget: 0, Remaining: 1 } && one.Quota(b) == 0, "single job next tier");
        var exact = new SessionGoal(new() { Goal = GoalMode.Milestone, GoalJob = b, GoalTarget = 1 }, log, tiers);
        Check(exact is { Remaining: 0, BotanistTarget: 1 }, "completed explicit tier cannot spill into another");
        var loaded = tiers.Select(t => t.Id == 11 ? t with { Complete = true } : t).ToArray();
        var server = new SessionGoal(new(), log, loaded);
        Check(server is { MinerTarget: 0, BotanistTarget: 2, Remaining: 1 } && !server.Filter.Accept(log[1]),
            "completed tiers are not restarted when log counts lag");
        var p = new Preferences { Job = 2, Goal = GoalMode.All, Target = 1 };
        Check(new SessionGoal(p, log, tiers).Remaining == 3, "all ignores unrelated browsing filter");
        p.Goal = GoalMode.Filtered;
        p.Exclusive = true;
        p.Target = 2;
        var filtered = new SessionGoal(p, log, tiers);
        Check(filtered.Remaining == 1 && filtered.Filter.Accept(log[3]) && !filtered.Filter.Accept(log[1]),
            "filtered goal uses cumulative registration count");
        p.Goal = GoalMode.Custom;
        p.Custom = [1, 2, 4, 106];
        p.Ignored = [4];
        var custom = new SessionGoal(p, log, tiers);
        p.Custom.Clear();
        p.Ignored.Clear();
        Check(custom.Remaining == 1 && Routes.Plan(log, custom.Filter, world, new(), 0).Single().Anchor.ItemId == 2,
            "custom uses frozen item IDs, ignores gathered, blocked and GatheringItem IDs");
        Check(new SessionGoal(p, log, tiers).Remaining == 0, "empty custom list never broadens to all");
        var legacy = JsonConvert.DeserializeObject<Preferences>("{\"Job\":1,\"Target\":25,\"Custom\":null}")!;
        Check(legacy.Goal == GoalMode.Filtered && legacy.Filter is { Job: m, Target: 25 } && legacy.Custom.Count == 0,
            "old configurations retain scope");
        p.Custom = [2, 4];
        var roundtrip = JsonConvert.DeserializeObject<Preferences>(JsonConvert.SerializeObject(p))!;
        Check(roundtrip.Goal == GoalMode.Custom && roundtrip.Custom.SetEquals([2u, 4u]), "persist goal and custom set");

        List<Route> upcoming = [];
        var open = Routes.Plan(log, new(), world, new(), 0, upcoming);
        Check(open is [{ Node.BaseId: 3 }, { Node.BaseId: 2 }] && upcoming is [{ Node.BaseId: 4, OpensIn: 60 }],
            "separate upcoming ET across midnight and open timed first");
        CheckNearbyRoutes();
        CheckSharedMaterials();
        Check(Routes.OpensIn(timed, 60) == 600 && Routes.OpensIn(timed, 1380) == 0,
            "open inclusive, close exclusive, use nearest future window");
        var prime = Item(30, later) with { Collectable = true, SublimeVariantId = 131 };
        var variant = Item(31, later) with { Collectable = true, Sublime = true };
        var ignored = new Filter { Ignored = new HashSet<uint> { 30 } };
        List<Route> blocked = [];
        Check(Routes.Plan([prime, variant], ignored, world, new(), 0, blocked).Count == 0 && blocked.Count == 0,
            "never navigate to an ignored source");
        var queue = new RouteQueue();
        queue.Update([.. open], [.. upcoming]);
        var beingDrawn = queue.Open;
        Check(queue.Select(2)?.Node == grove && queue.Select(99) == null && queue.Select(4) == null,
            "single-node test never falls back to another or a closed point");
        Check(queue.TryPrioritize(2) && queue.Select(0)?.Node == grove && !queue.TryPrioritize(4),
            "pin an eligible route only");
        Check(beingDrawn.SequenceEqual(open), "pinning during a UI pass leaves its enumerator intact");
        queue.Update([.. open], [.. upcoming]);
        Check(queue.Select(0)?.Node == grove, "manual priority survives rescans");
        queue.Skip(2);
        queue.Update([.. open], [.. upcoming]);
        Check(queue.Prioritized == 0 && queue.Select(2) == null && queue.Skipped.Single().Node == grove,
            "skip removes pin and hides candidate from dispatch");
        queue.Restore(2);
        queue.Update([open[0]], [.. upcoming]);
        Check(queue.Select(2) == null, "restore cannot dispatch a stale route");
        queue.Update([.. open], [.. upcoming]);
        Check(queue.Select(2)?.Node == grove, "restored from fresh plan");
        var dispatched = queue.Select(2)!;
        queue.Update([open[0]], [.. upcoming]);
        queue.SkipDispatched(dispatched);
        queue.Update([.. open], [.. upcoming]);
        Check(queue.Select(2) == null && queue.Skipped.Single().Node == grove && queue.Select(0) == open[0],
            "skip a dispatched station even if it disappeared on the latest rescan");
        queue.Restore(2);
        queue.Skip(4);
        queue.Update([.. open], [.. upcoming]);
        Check(queue.Upcoming.Count == 0 && queue.Skipped.Single().Node == later && queue.Select(2) != null,
            "skipping the station awaiting its opening only affects that station");
        queue.Restore(4);
        queue.Update([.. open], [.. upcoming]);
        Check(queue.Skipped.Count == 0 && queue.Upcoming.Single().Node == later, "restore a waiting station");

        var hinterlands = mine with { BaseId = 5, PointId = 15, TerritoryId = 399 };
        var hinterlandsLater = later with { BaseId = 6, PointId = 16, TerritoryId = 399 };
        List<Route> transferLater = [];
        var transfer = Routes.Plan([Item(40, hinterlands), Item(41, hinterlandsLater)],
            new(), world, new(), 0, transferLater).Single();
        var closed = transferLater.Single();
        var missing = new StartupStatus(null, DependencyState.Ready, Lifestream: DependencyState.Missing);
        var restored = missing with { Lifestream = DependencyState.Ready };
        var transfers = new RouteQueue();
        void Replan(StartupStatus status, uint here) =>
            transfers.Update([transfer, .. open], [closed, .. upcoming], status.BlockedDestination(here));

        foreach (var state in new[] { DependencyState.Missing, DependencyState.Disabled, DependencyState.InterfaceUnavailable })
        {
            var unavailable = missing with { Lifestream = state };
            Replan(unavailable, world.Territory);
            Check(unavailable.Ready && unavailable.BlockedDestination(world.Territory) == 399 &&
                  transfers.Open.SequenceEqual(open) && transfers.Upcoming.SequenceEqual(upcoming) &&
                  transfers.Select(0) == open[0], $"{state} skips only cross-zone Hinterlands routes");
            Check(transfers.NeedsTransfer.Count == 2 && transfers.NeedsTransfer.Contains(transfer) &&
                  transfers.NeedsTransfer.Contains(closed) && transfers.Skipped.Count == 0 &&
                  transfers.Select(5) == null && transfers.Select(6) == null && !transfers.TryPrioritize(5),
                "neither a single-node test nor a pin bypasses the missing transfer");
        }
        transfers.Update([], [closed], missing.BlockedDestination(world.Territory));
        Check(transfers.Select(0) == null && transfers.Upcoming.Count == 0 && transfers.NeedsTransfer.Single() == closed,
            "a blocked timed point alone must not keep the queue waiting");
        Replan(missing, 399);
        Check(missing.BlockedDestination(399) == null && transfers.NeedsTransfer.Count == 0 && transfers.Select(5) == transfer &&
              transfers.Upcoming.Contains(closed) && transfers.Select(6) == null,
            "entering the zone restores eligibility but cannot open a closed time window");
        Check(transfers.TryPrioritize(5), "an in-zone Hinterlands route can be prioritized");
        Replan(missing, world.Territory);
        Check(transfers.Prioritized == 0 && transfers.Select(0) == open[0],
            "leaving the zone cannot dispatch a stale pinned route");
        Replan(restored, world.Territory);
        Check(restored.BlockedDestination(world.Territory) == null && transfers.NeedsTransfer.Count == 0 &&
              transfers.Select(0) == transfer && transfers.Upcoming.Contains(closed),
            "Lifestream recovery restores open and timed routes on a fresh plan");
        transfers.Skip(5);
        Replan(missing, world.Territory);
        Check(transfers.Skipped.Single() == transfer && transfers.NeedsTransfer.Single() == closed,
            "manual skips are not also counted as temporarily unreachable");
        Replan(restored, world.Territory);
        Check(transfers.Skipped.Single() == transfer && transfers.Select(5) == null && transfers.Select(0) == open[0],
            "repairing the transfer does not undo a manual skip");

        var visit = new Visit(open[0], 13, new(123, []), 2);
        Check(visit.Planner.RepeatSublime, "full-value attempts enabled by default");

        var stability = new BagStability(123);
        var before = new InventorySnapshot(123, [new(0, 2, 12345, 1, 0)]);
        var after = new InventorySnapshot(123, []);
        Check(!stability.Ready(0, true, before) && !stability.TimedOut(60000) &&
              !stability.Ready(60000, false, before) && !stability.Ready(60600, false, after) &&
              !stability.Ready(61000, false, after) && stability.Ready(61350, false, after),
            "wait for manual confirmation and then stable inventory, including late debit");
        Check(!stability.Ready(62000, true, null) && !stability.Ready(63000, false, after) &&
              !stability.Ready(63500, false, null) && !stability.Ready(64000, false, after) &&
              !stability.Ready(65000, false, after with { ContentId=124 }) &&
              !stability.Ready(66000, false, after) && !stability.Ready(71000, false, after) &&
              stability.TimedOut(71000), "an interruption invalidates the baseline and cannot extend the deadline");

        var clock = new SessionClock();
        clock.Start(100);
        clock.Request(200);
        clock.Request(900);
        Check(!clock.Paused && clock.PauseRequested && clock.TimedOut(30_200), "second click cannot reset timeout");
        clock.Hold(1200);
        Check(clock.Paused && !clock.PauseRequested && !clock.TimedOut(80_000) &&
            clock.Elapsed(80_000).TotalMilliseconds == 1100, "pause starts at safe point, excludes paused time");
        Check(clock.Resume(81_200) == 80_000 && clock.Resume(85_000) == 0, "resume shifts deadlines only once");
        clock.Stop(86_200);
        Check(clock.Elapsed(96_200).TotalMilliseconds == 6100, "elapsed freezes after stop");
        clock.Start(100);
        clock.Request(110);
        clock.Hold(120);
        clock.Stop(150);
        Check(!clock.Paused && !clock.PauseRequested && clock.Elapsed(200).TotalMilliseconds == 20,
            "stop during pause is final");
        clock.Start(0);
        clock.Request(1_000);
        Check(!clock.TimedOut(6_000, true) && !clock.TimedOut(45_000, true) &&
              !clock.TimedOut(46_000) && !clock.TimedOut(50_000, true) && !clock.TimedOut(85_000),
              "two zone loads never time out a pending pause, even when ticks stop during loading");
        clock.Request(86_000);
        Check(!clock.TimedOut(105_999) && clock.TimedOut(106_000) &&
              clock.Elapsed(106_000).TotalMilliseconds == 106_000,
              "only the 75 seconds loading are excluded, not cast time or the active run timer");
        clock.Start(0);
        Check(!clock.TimedOut(1_000, true), "loading without a pause request consumes no budget");
        clock.Request(10_000);
        Check(!clock.TimedOut(10_000, true) && !clock.TimedOut(70_000) &&
              !clock.TimedOut(99_999) && clock.TimedOut(100_000), "request mid-load excludes only the overlap");
        clock.Start(0);
        clock.Request(1_000);
        clock.TimedOut(2_000, true);
        clock.Stop(3_000);
        clock.Start(4_000);
        clock.Request(5_000);
        Check(clock.TimedOut(35_000), "stopping during a load cannot extend the next run's pause deadline");
        var frame = new Frame(3, 4, [new(20, false, false, false, 100)], true, false);
        Check(SessionClock.Unchanged(frame, frame with { Slots = [.. frame.Slots] }) &&
            !SessionClock.Unchanged(frame, frame with { Integrity = 2 }) &&
            !SessionClock.Unchanged(frame, frame with { Quick = true }) &&
            !SessionClock.Unchanged(frame, frame with { Slots = [] }) &&
            !SessionClock.Unchanged(frame, frame with { Masterpiece = 30 }), "validate paused action context by value");
        Console.WriteLine($"PASS: {count} session goal, queue and pause checks.");

        void CheckSharedMaterials()
        {
            var primary = Item(40, mine) with { Collectable = true };
            var ordinary = Item(41, mine, grove);
            var extra = Item(42, mine, grove) with { Collectable = true };
            GatheringEntry[] mixed = [ordinary, extra, primary];
            var tier = new SessionGoal(new() { Goal = GoalMode.Milestone, GoalJob = m }, mixed, tiers);
            var all = new SessionGoal(new() { Goal = GoalMode.All }, mixed, tiers);
            var filtered = new SessionGoal(new() { Goal = GoalMode.Filtered, Target = 1 }, mixed, tiers);
            Route Planned(SessionGoal goal) => Routes.Plan(mixed, goal.Filter, world, new(), 0).Single();
            var route = Planned(tier);
            Check(route.Node == mine && route.Anchor == primary && route.Targets.SequenceEqual([primary, ordinary, extra])
                && Planned(all).Anchor == primary && Planned(filtered).Anchor == primary, "shared never determines destination");
            Check(Planned(new(new() { Goal = GoalMode.Filtered, Exclusive = true }, mixed, tiers))
                    .Targets.SequenceEqual([primary]) &&
                Planned(new(new() { Goal = GoalMode.All, Ignored = [41] }, mixed, tiers))
                    .Targets.SequenceEqual([primary, extra]), "respect exclusive-only and ignored entries");
            var optional = Item(10335, timed, grove) with { Hidden = true };
            var main = Item(43, timed);
            var baseline = Routes.Plan([main], all.Filter, world, new(), 0).Single();
            var together = Routes.Plan([optional, main], all.Filter, world, new(), 0).Single();
            Check(together.Score == baseline.Score && together.Trip == baseline.Trip &&
                together.Anchor == main, "optional hidden items cannot increase score or reserve more time");
            var live = new Frame(3, 4, [new(41, false, false, false, 100), new(42, false, true, false, 100),
                new(40, false, true, false, 100)], true, false);
            var v = new Visit(route, 11, new(77, []), 1);
            Decision Next(Frame f, int slots = 5)
            {
                var needed = route.Targets.Select(e => e.ItemId).Except(v.Done).ToHashSet();
                return v.Decide(f, needed, tier, 900, _ => true, true, true, slots).Action;
            }
            Check(Next(live) == new Decision(Step.Open, 40) && v.Planner.Required == 2,
                "an exclusive collectible beats a shared ordinary, with no extra restoration");
            v.MarkDone(40);
            tier.Refresh([ordinary, extra, primary with { Gathered = true }], tiers);
            Check(tier.Remaining == 0 && Next(live) == new Decision(Step.Gather, 41),
                "the last achievement slot still allows on-site extras");
            v.MarkDone(41);
            Check(Next(live with { Integrity = 1 }).Step == Step.Leave && Next(live, 0).Step == Step.Leave &&
                Next(live with { Slots = [] }).Step == Step.Leave &&
                Next(live with { Slots = [live.Slots[1] with { Blocked = true }] }).Step == Step.Leave &&
                Next(live with { Slots = [live.Slots[1], live.Slots[1]] }).Step == Step.Leave,
                "do not force an optional slot when absent, disabled, ambiguous, out of space or short on integrity");
            var openExtra = Next(live);
            v.Planner.Sent(openExtra);
            var rating = live with { Masterpiece = 42, Slots = [], Integrity = 2 };
            var refine = Next(rating);
            v.Planner.Sent(refine);
            Check(openExtra == new Decision(Step.Open, 42) && refine == new Decision(Step.Refine, 42) &&
                Next(rating with { Value = 150, Integrity = 1 }) == new Decision(Step.Collect, 42),
                "keep the optional collectible through its separate slotless window");
            var capped = new Visit(Planned(filtered), 11, new(77, []), 1);
            capped.MarkDone(40);
            Check(capped.Decide(live, [41, 42], filtered, 900, _ => true, true, true, 5).Action.Step == Step.Leave,
                "optional targets never overrun an explicit cumulative target");
            var regular = new Visit(Planned(all), 11, new(77, []), 3);
            regular.MarkDone(40);
            var missing = new HashSet<uint> { 41, 42 };
            var empty = live with { Slots = [] };
            var exit = regular.Decide(empty, missing, all, 900, _ => true, true, true, 5);
            Check(exit.Action.Step == Step.Leave && regular.UnresolvedTarget(empty, missing, exit.Quota, 5000) == null,
                "absent shared slots never hold the node open");
            regular.Planner.Revisit = true;
            Check(regular.Decide(live, [41, 42], all, 900, _ => true, true, true, 5).Action.Step == Step.Leave,
                "revisit still takes precedence over extras");
        }

        void CheckNearbyRoutes()
        {
            var here = world with { Position = new(100, 300) };
            var near = timed with { Center = new(103, 304) };
            var regular = mine with { Center = new(106, 300) };
            var far = timed with { BaseId = 7, Center = new(100, 330) };
            var remote = timed with { BaseId = 8, TerritoryId = 23, Center = here.Position };
            var remoteFar = remote with { BaseId = 6, TerritoryId = 24, Center = new(750, 900) };
            var unknown = mine with { BaseId = 9 };
            var invalid = mine with { BaseId = 10, Center = new(float.NaN, 1) };
            var expiring = timed with { BaseId = 11, Center = here.Position, Windows = [new(1380, 12)] };
            var locked = regular with { BaseId = 12, Center = here.Position, FolkloreUnlocked = false };
            GatheringEntry[] entries =
            [
                Item(1, regular), Item(2, near), Item(3, far), Item(4, remote), Item(5, remoteFar),
                Item(6, invalid), Item(7, unknown), Item(8, expiring), Item(9, locked), Item(10, later)
            ];
            var preferences = new Preferences { Goal = GoalMode.All, NearbyFirst = true };
            var goal = new SessionGoal(preferences, entries, tiers);
            preferences.NearbyFirst = false;
            goal.Refresh(entries, tiers);
            Check(goal.Filter.NearbyFirst && !new SessionGoal(preferences, entries, tiers).Filter.NearbyFirst,
                "each run freezes its own route priority");
            List<Route> future = [];
            var routes = Routes.Plan(entries, goal.Filter, here, new(), 0, future);
            Check(routes.Select(r => r.Node.BaseId).SequenceEqual([3u, 1u, 7u, 9u, 10u, 6u, 8u]),
                "nearest timed, then closer regular, farther timed, unknown locals, remote by score and ID");
            Check(here.DistanceTo(near) == 5 && here.DistanceTo(remote) == null &&
                  here.DistanceTo(unknown) == null && here.DistanceTo(invalid) == null,
                "only finite planar distances on the same map are comparable");
            Check(future is [{ Node.BaseId: 4 }, { Node.BaseId: 11, Deferred: true }] &&
                  routes.All(r => r.Node != locked), "a close point cannot bypass timing or folklore requirements");
            var timedFirst = new Filter { NearbyFirst = false };
            Check(Routes.Plan(entries, timedFirst, here, new(), 0).Take(4).All(r => r.Node.Kind == NodeKind.Timed),
                "explicit timed priority includes transfers before nearer regular routes");
            Check(Routes.Plan(entries.Reverse(), goal.Filter, world, new(), 0)
                .Select(r => r.Node.BaseId).SequenceEqual([3u, 7u, 1u, 9u, 10u, 6u, 8u]),
                "missing player position keeps local routes first with stable default tie breaks");
            var fartherGrove = grove with { Center = new(100, 330) };
            var remoteMine = mine with { BaseId = 15, TerritoryId = 23, Center = here.Position };
            GatheringEntry[] regulars = [Item(20, regular), Item(21, fartherGrove), Item(22, fartherGrove),
                Item(23, remoteMine), Item(24, remoteMine), Item(25, remoteMine), Item(26, unknown)];
            foreach (var priority in new[] { timedFirst, goal.Filter })
            {
                var regularPlan = Routes.Plan(regulars, priority, here, new(), 0);
                Check(regularPlan.Select(r => r.Node.BaseId).SequenceEqual([1u, 2u, 9u, 15u]) &&
                    Routes.Plan(regulars, priority, here with { Position = fartherGrove.Center }, new(), 0).First().Node == fartherGrove,
                    "regular routes in either mode prioritize local distance over coverage and update after moving");
            }
            var withTimed = regulars.Append(Item(27, far)).ToArray();
            Check(Routes.Plan(withTimed, timedFirst, here, new(), 0).Select(r => r.Node.BaseId)
                    .SequenceEqual([7u, 1u, 2u, 9u, 15u]) &&
                Routes.Plan(withTimed, goal.Filter, here, new(), 0).First().Node == regular &&
                Routes.Plan(withTimed, new(), here, new(), 0).First().Node == far,
                "default timed priority preserves regular distance order, nearby compares both kinds together");
            var tie = regular with { Center = new(105, 300) };
            Check(Routes.Plan([Item(1, tie), Item(2, near)], goal.Filter, here, new(), 0).First().Node == near,
                "equal distances retain timed priority");
            var moved = here with { Position = regular.Center };
            var next = Routes.Plan(entries, goal.Filter, moved, new(), 0);
            Check(next.First().Node == regular, "moving recalculates the closest station");
            var pinned = new RouteQueue();
            pinned.Update(routes, future);
            Check(!pinned.TryPrioritize(expiring.BaseId) && pinned.TryPrioritize(remote.BaseId),
                "manual priority may choose an eligible transfer but never a deferred point");
            pinned.Update(next, future);
            Check(pinned.Select(0)?.Node == remote, "manual priority beats distance after replanning");
        }
    }
}
