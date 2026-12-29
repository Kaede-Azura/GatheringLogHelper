using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class IdyllshireTransferWatchTests
{
    internal static void Run()
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"Idyllshire transfer: {label}");
        }

        Check(IdyllshireTransferWatch.Applies(478, 399) && !IdyllshireTransferWatch.Applies(399, 399) &&
            !IdyllshireTransferWatch.Applies(478, 398) && !IdyllshireTransferWatch.Applies(0, 399) &&
            !IdyllshireTransferWatch.Applies(398, 399), "only Idyllshire to the Hinterlands");

        ConditionFlag[] mounted = [ConditionFlag.Mounted, ConditionFlag.UsingFashionAccessory];
        Check(mounted.All(RunController.TransferConditionAllowed) && !mounted.All(TravelCordial.Allowed),
            "an active accessory permits the mounted transfer without changing cordial checks");
        foreach (var flag in new[] { ConditionFlag.MountOrOrnamentTransition, ConditionFlag.Mounting,
            ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.Casting, ConditionFlag.InCombat })
            Check(!mounted.Append(flag).All(RunController.TransferConditionAllowed), $"block transfer during {flag}");

        var watch = new IdyllshireTransferWatch();
        var origin = new Vector3(5, 2, -4);
        var idle = new TransferStatus(false, false, false, false);
        void Sample(long now, TransferStep expected = TransferStep.None, float distance = 10,
            TransferStatus? status = null, float moved = 0)
        {
            var step = watch.Observe(now, origin + Vector3.UnitX * moved, distance, status ?? idle);
            Check(step == expected, $"at {now} ms, expected {expected}, got {step}");
        }
        void Wait(long start, float moved = 0)
        {
            for (int ms = 0; ms < 15_000; ms += 500) Sample(start + ms, moved: moved);
            Sample(start + 14_999, moved: moved);
        }

        // A path can fail just outside the handoff radius, or leave the player
        // on its inner edge after GBR already stopped navigation.
        var stopped = idle with { CanApproach = true };
        var stalled = stopped with { MovementPending = true };
        foreach (float d in new[] { 8.01f, 9f, 10f, 10.01f, 15f, 15.01f, 20f })
        {
            watch = new();
            for (int ms = 0; ms < 3000; ms += 500) Sample(ms, distance: d, status: stalled);
            Sample(3000, TransferStep.Approach, d, stalled);
            watch.Interrupt();
            for (int ms = 3500; ms < 4500; ms += 200) Sample(ms, distance: d, status: stopped);
            Sample(4499, distance: d, status: stopped);
            Sample(4500, TransferStep.Approach, d, stopped);
            for (int ms = 4700; ms < 19_700; ms += 500) Sample(ms, distance: d, status: stopped);
            Sample(19_700, TransferStep.Retry, d, stopped);
            Check(watch.Approaches == 2 && watch.Failures == 1, "bounded steps before normal retry");
        }
        foreach (var blocked in new[] { stalled with { GbrBusy = true }, stalled with { LifestreamBusy = true },
            stopped with { LifestreamBusy = null }, stopped with { MovementPending = null },
            stopped with { MenuOpen = true }, stalled with { CanApproach = false } })
        {
            watch = new();
            for (int ms = 0; ms < 5000; ms += 500) Sample(ms, distance: 11, status: blocked);
            Sample(5000, distance: 11, status: stopped);
            Check(watch.Approaches == 0, "two safe samples required before walking");
        }
        // Repeated path generation is not player movement. It blocks steering
        // and breaks the pair of safe observations, but keeps the stall timer.
        var planning = stopped with { CanApproach = false, MovementPending = true };
        foreach (float d in new[] { 10.01f, 19.48f, 20f })
        {
            watch = new();
            for (int ms = 0; ms < 1000; ms += 200)
                Sample(ms, distance: d, status: ms is 400 or 800 ? planning : stopped);
            Sample(1000, distance: d, status: stopped);
            Sample(1200, TransferStep.Approach, d, stopped);
            Check(watch.Approaches == 1 && watch.Failures == 0, "resume after two clear samples without restarting the stall");
        }
        // The observed 12.9 m stop should be handled in one second. Neither
        // a missed update nor a slow walk should be mistaken for that stop.
        watch = new();
        Sample(0, distance: 12.9f, status: stopped);
        for (int ms = 1200; ms < 2200; ms += 200) Sample(ms, distance: 12.9f, status: stopped);
        Sample(2200, TransferStep.Approach, 12.9f, stopped);
        watch = new();
        for (int ms = 0; ms <= 4000; ms += 200)
            Sample(ms, distance: 12.9f, status: stopped, moved: ms / 1200f);
        Check(watch.Approaches == 0, "slow movement still makes progress");
        watch = new();
        for (int ms = 0; ms < 5000; ms += 500) Sample(ms, distance: 20.01f, status: stalled);
        for (int ms = 5000; ms < 10_000; ms += 500) Sample(ms, distance: 8, status: stopped);
        for (int ms = 10_000; ms < 15_000; ms += 500) Sample(ms, distance: 12, status: stalled, moved: ms / 1000f);
        Check(watch.Approaches == 0, "no steps far away, near the crystal or while progressing");

        // Starting inside Idyllshire at 38.4 m, GBR spends the first few
        // seconds planning to the centre, then goes idle for a five-second retry.
        watch = new();
        const float far = 38.4f;
        for (int ms = 0; ms < 2800; ms += 200) Sample(ms, distance: far, status: planning);
        Sample(2800, distance: far, status: stopped);
        Sample(3000, TransferStep.RouteToCrystal, far, stopped);
        for (int ms = 3200; ms < 4200; ms += 200) Sample(ms, distance: far, status: stopped);
        Sample(4200, TransferStep.RouteToCrystal, far, stopped);
        Check(watch.GroundRoutes == 2 && watch.Approaches == 0, "ground routes have a separate budget");
        // A fresh native failure in each cycle cannot keep the watch idle forever.
        for (int i = 0; i < 3; i++)
        {
            int cycleStart = 4400 + i * 5000;
            for (int ms = 0; ms < 5000; ms += 200)
                Sample(cycleStart + ms, distance: far, status: ms == 4600 ? planning : stopped);
            Sample(cycleStart + 5000, i < 2 ? TransferStep.Retry : TransferStep.Skip, far, stopped);
        }
        Check(watch.Failures == 3 && watch.GroundRoutes == 2, "bounded retries outside the plaza");
        foreach (var busy in new[] { stalled, planning, stopped with { MenuOpen = true },
            stopped with { GbrBusy = true }, stopped with { LifestreamBusy = true },
            stopped with { LifestreamBusy = null }, stopped with { MovementPending = null } })
        {
            watch = new();
            for (int ms = 0; ms < 4000; ms += 200) Sample(ms, distance: far, status: busy);
            Sample(4000, distance: far, status: stopped);
            Sample(4200, TransferStep.RouteToCrystal, far, stopped);
            for (int ms = 4400; ms < 9000; ms += 200)
                Sample(ms, distance: far, status: stopped, moved: ms / 1000f);
            Check(watch.GroundRoutes == 1, "do not reroute while making progress");
            for (int ms = 9000; ms < 10000; ms += 200) Sample(ms, distance: 14.2f, status: stopped, moved: 24);
            Sample(10000, TransferStep.Approach, 14.2f, stopped, 24);
            Check(watch.Approaches == 1, "ground routing leaves the near approach available");
        }

        static bool Floor(Vector3 _, Vector3 direction, float length) => direction.Y < 0;
        var crystal = origin + new Vector3(0, 1, -11);
        Check(RecoveryMovement.FindApproach(origin, crystal, Floor) == origin - Vector3.UnitZ * 3,
            "walk a short distance toward the crystal on the ground");
        Check(RecoveryMovement.FindApproach(origin, origin + Vector3.UnitX * 20, Floor) == origin + Vector3.UnitX * 3 &&
            RecoveryMovement.FindApproach(origin, origin + Vector3.UnitX * 20.01f, Floor) == null &&
            RecoveryMovement.FindApproach(origin, origin + Vector3.UnitX * 8, Floor) == null,
            "approach only beyond eight and up to twenty yalms, in three-yalm steps");
        Check(RecoveryMovement.FindApproach(origin, crystal, (_, _, _) => true) == null &&
            RecoveryMovement.FindApproach(origin, crystal, (_, _, _) => false) == null &&
            RecoveryMovement.FindApproach(origin, crystal + Vector3.UnitY * 4, Floor) == null &&
            RecoveryMovement.FindApproach(origin, origin, Floor) == null,
            "no random turns, blocked steps, cliffs or different levels");
        Check(RecoveryMovement.FindApproach(origin, crystal with { Y = origin.Y + 4.5f }, Floor) ==
            origin - Vector3.UnitZ * 3, "allow a raised crystal up to 4.5 yalms above the player");

        // GBR logged the same elevated crystal from opposite sides of the plaza.
        var centre = new Vector3(71.94617f, 211.26111f, -18.905945f);
        foreach (var player in new[] { new Vector3(58.80744f, 207.28995f, -32.726974f),
            new Vector3(80.578354f, 207.57938f, -10.082409f), new Vector3(82.88735f, 207.28992f, -9.787409f) })
        {
            Vector3? Ground(Vector3 p) => p with { Y = player.Y };
            var outward = Vector3.Normalize((player - centre) with { Y = 0 });
            var expected = (centre with { Y = player.Y }) + 5.5f * outward;
            var first = RecoveryMovement.FindCrystalGround(player, centre, 1, Ground);
            var second = RecoveryMovement.FindCrystalGround(player, centre, 2, Ground);
            Check(first is { } a && Vector3.Distance(a, expected) < .05f && Vector3.Distance(a, centre) <= 7.5f,
                "approach reachable ground on the player's side instead of the elevated centre");
            Check(second is { } b && Vector3.Distance(b, centre) <= 7.5f &&
                Vector3.Dot(Vector3.Normalize((b - centre) with { Y = 0 }), outward) < .999f,
                "retry at another angle within interaction range");
            Check(RecoveryMovement.FindApproach(player, centre, Floor) is { } step &&
                Vector3.Distance(step, player - 3 * outward) < .01f, "short walk fallback on both observed approaches");
        }
        var start = centre + new Vector3(14, -4, 0);
        var farStart = new Vector3(56.746204f, 205.98018f, 15.9777155f);
        Vector3? Plaza(Vector3 p) => p with { Y = 209.25134f };
        var primary = RecoveryMovement.FindCrystalGround(farStart, centre, 1, Plaza);
        var alternate = RecoveryMovement.FindCrystalGround(farStart, centre, 2, Plaza);
        Check(primary is { } firstFloor && alternate is { } otherFloor &&
            Vector3.Distance(firstFloor, new(69.749146f, 209.25134f, -13.863813f)) < .05f &&
            Vector3.Distance(otherFloor, firstFloor) > 2 && Vector3.Distance(otherFloor, centre) < 7.5f &&
            RecoveryMovement.FindApproach(farStart, centre, Floor) == null,
            "route from the lower plaza to different walkable endpoints without a blind step");
        Check(RecoveryMovement.FindCrystalGround(farStart, centre, 1, _ => null) == null &&
            RecoveryMovement.FindCrystalGround(start, centre, 1, _ => null) == null &&
            RecoveryMovement.FindCrystalGround(start with { X = float.NaN }, centre, 1, p => p) == null &&
            RecoveryMovement.FindCrystalGround(start, centre, 1, p => p with { Z = float.PositiveInfinity }) == null,
            "reject missing and non-finite approach data");
        Check(RecoveryMovement.FindCrystalGround(start, centre, 1, _ => centre + new Vector3(2, -4, 0)) == null &&
            RecoveryMovement.FindCrystalGround(start, centre, 1, p => p with { Y = start.Y + 4.75f }) == null &&
            RecoveryMovement.FindCrystalGround(start, centre, 1, _ => centre + new Vector3(6.4f, -4, 0)) == null,
            "reject excessive snapping, other floors and landings beyond 7.5 yalms in 3D");

        // The original dispatch counts. Restarting GBR must not grant a new station budget.
        watch = new();
        Wait(0);
        Sample(15_000, TransferStep.Retry);
        Wait(15_000);
        Sample(30_000, TransferStep.Retry);
        watch.Interrupt(); // A loading screen that returns to the same territory.
        Check(!watch.Watching && watch.Failures == 2, "loading stops timing but keeps prior failures");
        Wait(31_000);
        Sample(46_000, TransferStep.Skip);
        Check(watch.Failures == 3, "third idle timeout skips this station");

        foreach (var pending in new[] { idle with { GbrBusy = true }, idle with { LifestreamBusy = true },
            idle with { GbrBusy = true, LifestreamBusy = true }, idle with { LifestreamBusy = null },
            idle with { MenuOpen = true }, idle with { MovementPending = null } })
        {
            watch = new();
            Wait(0);
            Sample(15_000, TransferStep.Pending, status: pending);
            for (int ms = 15_500; ms <= 35_000; ms += 500)
                Sample(ms, status: pending); // No repeated warnings or dispatch.
            Sample(35_500);
            Sample(36_000, status: pending); // One clear sample between tasks is insufficient.
            Sample(36_500);
            Check(watch.Failures == 0, "busy or unreadable queues do not spend retries");
            Sample(37_000, TransferStep.Retry);
            Check(watch.Failures == 1, "resume once after both queues clear");
        }

        foreach (float d in new[] { 10.01f, -1, float.NaN, float.PositiveInfinity })
        {
            watch = new();
            Wait(0);
            Sample(15_000, distance: d);
            Wait(15_500);
            Sample(30_500, TransferStep.Retry);
        }
        watch = new();
        Wait(0);
        Sample(15_000, status: idle with { MovementPending = true });
        Wait(15_500);
        Sample(30_500, moved: float.NaN);
        Wait(31_000);
        Wait(49_000); // A gap in framework updates must not look like a stall.
        Wait(64_000, moved: 1.5f);
        Sample(79_000, TransferStep.Retry, moved: 1.6f);
        Check(watch.Failures == 1, "readiness, valid positions and sustained stillness are required");

        var node = new GatheringNode(11, 22, GatheringJob.Miner, 0, 60, 399, "龙堡内陆低地", "地点", NodeKind.Regular, []);
        var item = new GatheringEntry(500, 501, "矿石", 60, false, false, false, [node]);
        var route = new Route(node, item, [item], 0, 0);
        var visits = new Visits();
        visits.Stuck(route, 45_000, 5, "田园郡中转失败");
        Check(!visits.CanVisit(22, 224_999) && visits.CanVisit(22, 225_000) && visits.CanVisit(23, 45_000) &&
            visits.Reasons[22].Contains("田园郡中转失败"), "only the failed station cools down, with a transfer reason");
        var timed = route with { Node = node with { BaseId = 23, Kind = NodeKind.Timed }, Trip = new(55, 11, 90, 90_000) };
        visits.Stuck(timed, 45_000, 5, "田园郡中转失败");
        Check(!visits.CanVisit(23, 89_999) && visits.CanVisit(23, 90_000), "timed cooldown ends with the window");
        Console.WriteLine("PASS: Idyllshire transfer timing, busy queues, interruptions and cooldowns.");
    }
}
