using System.Numerics;
using GatheringLogHelper.Core;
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

        // The original dispatch counts. Restarting GBR must not grant a new station budget.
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
