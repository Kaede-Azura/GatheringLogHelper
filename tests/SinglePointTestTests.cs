using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class SinglePointTestTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Single point: {reason}");
            count++;
        }

        var world = new World(90, 22, GatheringJob.Miner, 50, 45, 500, 700) { Position = new(0, 0) };
        var mine = new GatheringNode(11, 1, GatheringJob.Miner, 0, 5, 22, "Area", "Mine", NodeKind.Regular, [])
            { Center = new(0, 40) };
        var grove = mine with { BaseId = 2, Job = GatheringJob.Botanist, Center = new(0, 2) };
        var far = mine with { BaseId = 3, Center = new(0, 80) };
        var other = mine with { BaseId = 4, TerritoryId = 23, Center = new(0, 1) };
        var timed = mine with { BaseId = 5, Kind = NodeKind.Timed, Windows = [new(0, 120)] };
        GatheringEntry Item(uint id, GatheringNode node) => new(id, id + 100, $"Item {id}", 5, false, false, true, [node]);
        Route Open(uint id, GatheringNode node)
        {
            var item = Item(id, node) with { Gathered = false };
            return new(node, item, [item], Routes.Left(node, world.Minute), 0);
        }
        HashSet<uint> ignored = [], skipped = [];
        uint? blocked = null;
        Route? Choose(Route[] open, params GatheringEntry[] entries) =>
            SinglePointTest.Choose(open, entries, world, ignored, skipped.Contains, blocked);
        Route? Resolve(Route test, Route[] open, params GatheringEntry[] entries) =>
            SinglePointTest.Resolve(test, open, entries, world, ignored, skipped.Contains, blocked);

        var known = Item(100, mine);
        var target = Open(101, mine);
        var expires = Open(102, timed);
        var tree = Open(103, grove);
        var distant = Open(104, other);
        var farther = Open(105, far);
        Route[] routes = [expires, distant, tree, farther, target];
        Check(Choose(routes, known) == target && routes[0] == expires, "prefer nearby regular on current job without reordering");
        Check(Choose([distant, tree]) == tree, "local other job before teleport");
        Check(Choose([expires], known) == expires, "open timed route before completed material");
        Check(Resolve(target, [tree, target]) == target && Resolve(target, [tree], known) == null,
            "replan keeps the displayed route or aborts");
        Check(Resolve(target, [Open(201, mine)]) == null &&
            Resolve(target, [Open(101, mine with { Job = GatheringJob.Botanist })]) == null &&
            Resolve(target, [Open(101, mine with { TerritoryId = 23 })]) == null, "no silent anchor or destination change");
        var added = Open(202, mine).Anchor;
        var extended = target with { Targets = [target.Anchor, added] };
        var extra = added with { Nodes = [mine, grove] };
        Check(Resolve(target, [extended]) == null && Resolve(extended, [target]) == target,
            "replanning can drop a finished target but never add a new one");
        Check(Resolve(target, [target with { HasExtras = true, Targets = [target.Anchor, extra] }]) == null,
            "new shared extras require a new preview");
        var source = added with { Collectable = true };
        var result = Open(203, mine).Anchor with { Collectable = true, Sublime = true };
        var prime = target with { Anchor = source, Targets = [result], Sublime = new(source, result) };
        Check(Resolve(prime, [prime]) == prime &&
            Resolve(prime, [prime with { Sublime = new(source with { ItemId = 204 }, result) }]) == null &&
            Resolve(prime, [prime with { Sublime = new(source, result with { ItemId = 205 }) }]) == null,
            "pin both prime source and sublime result even if only the result is in the target list");
        Check(Resolve(expires, [expires with { Trip = new(20, 10, 30, 0) }]) == null, "no late arrival");
        world = world with { Minute = 120 };
        Check(Resolve(expires, [expires], known) == null, "closed window cannot fall back on dispatch");
        var easier = Item(106, mine) with { Level = 1 };
        var test = Choose([expires], Item(107, other), Item(108, grove), Item(109, far), known, easier)!;
        Check(test is { RegisteredTest: true, Targets: [{ Gathered: true }] } && test.Anchor == easier &&
            test.Targets[0] == easier && test.Node == mine, "completed notebook samples just one eligible ordinary slot");
        Check(Resolve(test, [target], easier) is { RegisteredTest: true, Anchor.ItemId: 106 },
            "a newly opened station cannot replace a pinned registered sample");
        Check(Resolve(test, [], known) == null && Resolve(test, [], easier with { Nodes = [far] }) == null &&
            Resolve(test, [], easier with { GatheringItemId = 999 }) == null &&
            Resolve(test with { Targets = [known] }, [], easier) == null, "pin both item IDs and exact station");
        foreach (var invalid in new[]
        {
            easier with { Gathered = false }, easier with { Collectable = true }, easier with { Hidden = true },
            easier with { Sublime = true }, easier with { Delivery = DeliveryClient.Unknown, DeliveryUnlocked = true },
            easier with { Nodes = [mine, grove] }, easier with { Nodes = [timed] },
            easier with { Nodes = [mine with { FolkloreUnlocked = false }] },
            easier with { RequiredPerception = 501 }, easier with { Level = 51 },
            easier with { ItemId = 4 }, easier with { ItemId = 6199 }, easier with { ItemId = 6209 }
        })
            Check(Choose([], invalid) == null && Resolve(test, [], invalid) == null, "exclude ineligible registered sample");
        ignored.Add(easier.ItemId);
        Check(Choose([], easier) == null && Resolve(test, [], easier) == null, "honor ignored items");
        ignored.Clear();
        skipped.Add(mine.BaseId);
        Check(Choose([target], easier) == null && Resolve(test, [], easier) == null, "honor manual skips");
        skipped.Clear();
        blocked = mine.TerritoryId;
        Check(Choose([target], easier) == null && Resolve(test, [], easier) == null, "honor unavailable transfer");
        Console.WriteLine($"PASS: {count} single-point selection and revalidation checks.");
    }
}
