using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class FolkloreTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Folklore: {message}");
    }

    internal static void Run()
    {
        var point = new GatheringNode(33967, 834, GatheringJob.Miner, 0, 90, 958,
            "加雷马", "朱图尔娜七号水上钻井平台", NodeKind.Timed, [new(0, 120), new(720, 120)], 4);
        var unknown = point with { FolkloreItemId = 36598, FolkloreUnlocked = false };
        var missingBook = point with { FolkloreUnlocked = false };
        Check(point.FolkloreStatus == FolkloreState.NotRequired && point.FolkloreUnlocked,
            "regular points require no book check");
        Check(!missingBook.FolkloreUnlocked && missingBook.FolkloreStatus == FolkloreState.Unknown &&
              !unknown.FolkloreUnlocked && unknown.FolkloreStatus == FolkloreState.Unknown &&
              !(point with { FolkloreItemId = 36598 }).FolkloreUnlocked,
            "missing or unchecked metadata cannot enable a legendary node");

        int calls = 0;
        bool? Read() { calls++; return true; }
        foreach (var (action, book, job) in new (uint, uint, uint)[]
                 { (0, 36598, 16), (4107, 0, 16), (4107, 36602, 16), (4107, 36598, 17) })
            Check(GatheringLogService.CheckTome(unknown, action, book, job, Read) == FolkloreState.Unknown,
                "wrong item action, category or job");
        Check(calls == 0, "untrusted metadata must not reach the unlock service");

        GatheringNode Query(Func<bool?> read) => unknown with
        {
            FolkloreStatus = GatheringLogService.CheckTome(unknown, 4107, 36598, 16, read)
        };
        var locked = Query(() => false);
        var open = Query(Read);
        Check(locked.FolkloreStatus == FolkloreState.Locked && !locked.FolkloreUnlocked &&
              locked.FolkloreReason.Length > 0 && locked.FolkloreReason != unknown.FolkloreReason,
            "a negative answer is distinct from missing data");
        Check(calls == 1 && open.FolkloreStatus == FolkloreState.Unlocked && open.FolkloreUnlocked &&
              open.FolkloreReason.Length == 0 && !unknown.FolkloreUnlocked, "only positive confirmation unlocks");
        Check(Query(() => null).FolkloreStatus == FolkloreState.Unknown &&
              Query(() => throw new InvalidOperationException()).FolkloreStatus == FolkloreState.Unknown,
            "an unavailable service must not reuse a prior positive answer");

        var world = new World(30, 958, GatheringJob.Miner, 90, 90, 4000, 800);
        var entry = new GatheringEntry(36215, 658, "极硬水", 90, false, false, false, [locked]);
        var upcoming = new List<Route>();
        foreach (var blocked in new[] { locked, unknown, missingBook })
        {
            var row = entry with { Nodes = [blocked] };
            Check(Routes.Plan([row], new(), world, new Visits(), 0).Count == 0 &&
                  Routes.Plan([row], new(), world with { Minute = 180 }, new Visits(), 0, upcoming).Count == 0 &&
                  upcoming.Count == 0, "no dispatch or future plan for an inaccessible site");
        }
        var alternate = entry with { Nodes = [locked with { BaseId = 835 }, open] };
        Check(Routes.Plan([alternate], new(), world, new Visits(), 0).Single().Node == open,
            "one inaccessible location must not hide an unlocked alternative");
    }
}
