using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class SnapshotTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Snapshots: " + message);
    }

    internal static void Run()
    {
        var node = new GatheringNode(1, 2, GatheringJob.Miner, 0, 90, 3, "", "",
            NodeKind.Timed, [new(0, 120)]) { FolkloreItemId = 36598 };
        var plain = node with { FolkloreItemId = 0 };
        var row = new GatheringEntry(101, 11, "A", 90, false, false, false, [node, plain]);
        GatheringEntry[] catalog = [row, row with { ItemId = 102, GatheringItemId = 12 },
            row with { ItemId = 103, GatheringItemId = 13, Nodes = [plain] }];
        int reads = 0;
        var book = FolkloreState.Unlocked;
        var gathered = new HashSet<uint> { 11 };
        IReadOnlyList<GatheringEntry> Scan(IReadOnlyList<GatheringEntry> previous) =>
            GatheringLogService.RefreshSnapshot(previous, gathered.Contains, _ => { ++reads; return book; });

        var first = Scan(catalog);
        Check(first[0].Gathered && !catalog[0].Gathered && first[1].Nodes[0].FolkloreUnlocked &&
              !node.FolkloreUnlocked && ReferenceEquals(first[2], catalog[2]), "immutable initial scan");
        Check(ReferenceEquals(first, Scan(first)) && reads == 2, "unchanged lists reused, shared book checked once per scan");
        gathered.Add(12);
        var second = Scan(first);
        Check(!ReferenceEquals(first, second) && !first[1].Gathered && second[1].Gathered &&
              ReferenceEquals(first[0], second[0]) && ReferenceEquals(first[1].Nodes, second[1].Nodes),
              "only replace the changed row");
        book = FolkloreState.Unknown;
        var third = Scan(second);
        Check(!third[0].Nodes[0].FolkloreUnlocked && !third[1].Nodes[0].FolkloreUnlocked &&
              third[0].Gathered && second[0].Nodes[0].FolkloreUnlocked, "unknown book invalidates prior unlocks");
        book = FolkloreState.Locked;
        gathered.Clear();
        var fourth = Scan(third);
        Check(fourth[1].Nodes[0].FolkloreStatus == FolkloreState.Locked && fourth.All(e => !e.Gathered) &&
              ReferenceEquals(fourth, Scan(fourth)), "clear stale registrations and distinguish locked from unknown");

        GatheringAchievement[] initial = [new(1, GatheringJob.Miner, "A", 10, null),
            new(2, GatheringJob.Botanist, "B", 15, null)];
        var loaded = AchievementService.RefreshSnapshot(initial, i => i == 0);
        Check(initial[0].Complete == null && loaded[0].Complete == true && loaded[1].Complete == false &&
              ReferenceEquals(loaded, AchievementService.RefreshSnapshot(loaded, i => i == 0)),
              "late achievement load updates separately and a stable scan reuses the list");
        var complete = AchievementService.RefreshSnapshot(loaded, _ => true);
        Check(ReferenceEquals(loaded[0], complete[0]) && complete[1].Complete == true &&
              AchievementService.RefreshSnapshot(complete, _ => null).All(t => t.Complete == null),
              "a changed tier and unavailable achievement data both invalidate cached goals");
        Check(RunController.ScanDue(0, 1, false) && !RunController.ScanDue(1, 3000, false) &&
              !RunController.ScanDue(1, 2000, true) && RunController.ScanDue(1, 3000, true),
              "explicit refresh in mini mode, periodic refresh only in main view");
        using var icon = typeof(RunController).Assembly.GetManifestResourceStream("GLH.TitleIcon")
            ?? throw new InvalidOperationException("Missing title texture");
        Span<byte> header = stackalloc byte[24];
        icon.ReadExactly(header);
        Check(header[16..].SequenceEqual(new byte[] { 0,0,0,64,0,0,0,64 }), "64x64 embedded title texture");
        Console.WriteLine("PASS: snapshot reuse, tome changes, late achievements, scan scheduling and title texture.");
    }
}
