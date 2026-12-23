using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

internal static class SinglePointTest
{
    internal static Route? Choose(IReadOnlyList<Route> open, IReadOnlyList<GatheringEntry> entries, World world,
        IReadOnlySet<uint> ignored, Func<uint, bool> skipped, uint? blockedDestination)
    {
        Route? first = null, regular = null;
        foreach (var route in open)
        {
            if (!Available(route, world, ignored, skipped, blockedDestination)) continue;
            first ??= route;
            if (route.Node.Kind != NodeKind.Regular || !Ordinary(route.Anchor)) continue;
            if (regular == null || Rank(route.Node, world).CompareTo(Rank(regular.Node, world)) < 0)
                regular = route;
        }
        return regular ?? first ?? Registered(entries, world, ignored, skipped, blockedDestination, null);
    }

    // A click pins the displayed destination and materials. A replan may drop a
    // completed target, but never add a new slot or swap the prime source.
    internal static Route? Resolve(Route requested, IReadOnlyList<Route> open, IReadOnlyList<GatheringEntry> entries,
        World world, IReadOnlySet<uint> ignored, Func<uint, bool> skipped, uint? blockedDestination)
    {
        if (requested.RegisteredTest)
            return requested.Targets is [var only] && SameItem(only, requested.Anchor) &&
                requested.Sublime == null && !requested.HasExtras
                ? Registered(entries, world, ignored, skipped, blockedDestination, requested) : null;
        foreach (var route in open)
            if (SameNode(requested.Node, route.Node) && SameItem(requested.Anchor, route.Anchor) &&
                SameSublime(requested.Sublime, route.Sublime) &&
                route.Targets.All(target => requested.Targets.Any(prior => SameItem(prior, target))) &&
                Available(route, world, ignored, skipped, blockedDestination))
                return route;
        return null;
    }

    private static bool SameNode(GatheringNode a, GatheringNode b) =>
        a.BaseId == b.BaseId && a.Job == b.Job && a.TerritoryId == b.TerritoryId && a.Kind == b.Kind;

    private static bool SameItem(GatheringEntry a, GatheringEntry b) =>
        a.ItemId == b.ItemId && a.GatheringItemId == b.GatheringItemId;

    private static bool SameSublime(SublimeGoal? a, SublimeGoal? b) =>
        a == null || b == null ? a == b : SameItem(a.Source, b.Source) && SameItem(a.Result, b.Result);

    private static bool Available(Route route, World world, IReadOnlySet<uint> ignored, Func<uint, bool> skipped,
        uint? blockedDestination)
    {
        var node = route.Node;
        if (route.RegisteredTest || node.BaseId == 0 || node.TerritoryId == blockedDestination ||
            skipped(node.BaseId) || route.Deferred || route.OpensFrom(world.Minute) != 0 ||
            ignored.Contains(route.Anchor.ItemId) || !world.CanPlan(route.Anchor, node)) return false;
        foreach (var target in route.Targets)
            if (ignored.Contains(target.ItemId) || !world.CanPlan(target, node)) return false;
        return route.Targets.Length != 0;
    }

    private static bool Ordinary(GatheringEntry item) =>
        item is { ItemId: > 19, GatheringItemId: > 0, Hidden: false, Collectable: false, Sublime: false, Delivery: null } &&
        GatheredMinions.CompanionId(item.ItemId) == 0;

    private static (bool OtherArea, bool OtherJob, float Distance) Rank(GatheringNode node, World world) =>
        (node.TerritoryId != world.Territory, node.Job != world.Job, world.DistanceTo(node) ?? float.PositiveInfinity);

    // A completed notebook can still exercise navigation and one ordinary hit. Keep this
    // route separate from the goal and queue, and never manufacture a missing log flag.
    private static Route? Registered(IReadOnlyList<GatheringEntry> entries, World world, IReadOnlySet<uint> ignored,
        Func<uint, bool> skipped, uint? blockedDestination, Route? requested)
    {
        GatheringEntry? best = null;
        GatheringNode? destination = null;
        foreach (var entry in entries)
        {
            if (requested != null && !SameItem(requested.Anchor, entry)) continue;
            if (!entry.Gathered || !Ordinary(entry) || ignored.Contains(entry.ItemId) ||
                entry.Nodes.Count > 1 && entry.Shared) continue;
            foreach (var node in entry.Nodes)
            {
                if (requested != null && !SameNode(requested.Node, node)) continue;
                if (node.Kind != NodeKind.Regular || node.BaseId == 0 || node.TerritoryId == blockedDestination ||
                    skipped(node.BaseId) || !world.CanPlan(entry, node)) continue;
                if (destination != null && best != null &&
                    (Rank(node, world), entry.Level).CompareTo((Rank(destination, world), best.Level)) >= 0) continue;
                (destination, best) = (node, entry);
            }
        }
        return destination == null || best == null ? null :
            new Route(destination, best, [best], int.MaxValue, 0) { RegisteredTest = true };
    }
}
