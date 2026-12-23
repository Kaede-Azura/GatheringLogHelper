using GatheringLogHelper.Services;
using GatheringLogHelper.UI;

namespace GatheringLogHelper.Tests;

internal static class ProgressFieldTests
{
    internal static void Run()
    {
        var site = new GatheringNode(33967, 834, GatheringJob.Miner, 0, 90, 958, "加雷马", "钻井平台",
            NodeKind.Timed, [new(0, 120)]);
        var locked = site with
        {
            FolkloreItemId = 36598, FolkloreBook = "矿物传承录·北洋地域&伊尔萨巴德篇",
            FolkloreStatus = FolkloreState.Locked
        };
        var unknown = site with
        {
            FolkloreItemId = 36600, FolkloreBook = "矿物传承录·星外天域篇",
            FolkloreStatus = FolkloreState.Unknown
        };
        var item = new GatheringEntry(36215, 658, "极硬水", 90, false, false, false, [locked, locked, unknown]);
        var tip = MainWindow.CellTomeTip(item);
        if (!MainWindow.NeedsTomeShade(item) || !tip.Contains("传承录未解锁") || !tip.Contains("传承录未确认") ||
            !tip.Contains(locked.FolkloreBook) || !tip.Contains(unknown.FolkloreBook) ||
            tip.IndexOf(locked.FolkloreBook, StringComparison.Ordinal) != tip.LastIndexOf(locked.FolkloreBook, StringComparison.Ordinal))
            throw new InvalidOperationException("Missing or duplicate book details on a blocked progress cell.");
        foreach (var clear in new[]
                 {
                     item with { Gathered = true }, item with { Nodes = [] }, item with { Nodes = [unknown, site] },
                     item with { Nodes = [locked, unknown with { FolkloreStatus = FolkloreState.Unlocked }] }
                 })
            if (MainWindow.NeedsTomeShade(clear) || MainWindow.CellTomeTip(clear).Length != 0)
                throw new InvalidOperationException("Progress cell shaded despite registration or another available site.");
    }
}
