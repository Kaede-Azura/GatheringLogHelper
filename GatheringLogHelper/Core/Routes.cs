using System.Numerics;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

internal enum ItemScope { All, Ordinary, Hidden, Collectables, Sublime }
internal sealed record Filter(GatheringJob? Job = null, int? Expansion = null, NodeKind? Kind = null,
    ItemScope Scope = ItemScope.All, bool Exclusive = false, int Target = 0)
{
    public IReadOnlySet<uint>? Selected { get; init; }
    public IReadOnlySet<uint>? Ignored { get; init; }
    public bool NearbyFirst { get; init; }
    public bool SharedAlongside { get; init; }

    public bool Accept(GatheringNode n) =>
        (Job == null || Job == n.Job) && (Expansion == null || Expansion == n.Expansion) &&
        (Kind == null || Kind == n.Kind);

    public bool Accept(GatheringEntry e) => (!Exclusive || !e.Shared) && InScope(e);

    // Achievement quotas are exclusive even when the same visit can fill shared log entries.
    public bool AcceptAtNode(GatheringEntry e) => SharedAlongside ? InScope(e) : Accept(e);

    private bool InScope(GatheringEntry e) =>
        Selected?.Contains(e.ItemId) != false && Ignored?.Contains(e.ItemId) != true &&
        e.Nodes.Any(Accept) && Scope switch
        {
            ItemScope.Ordinary => !e.Collectable && !e.Hidden,
            ItemScope.Hidden => e.Hidden,
            ItemScope.Collectables => e.Collectable,
            ItemScope.Sublime => e.Sublime,
            _ => true
        };
}

internal sealed record SublimeGoal(GatheringEntry Source, GatheringEntry Result);
internal sealed record Route(GatheringNode Node, GatheringEntry Anchor, GatheringEntry[] Targets,
    int MinutesLeft, int Score, SublimeGoal? Sublime = null)
{
    internal bool RegisteredTest { get; init; }
    public int OpensIn { get; init; }
    public bool HasExtras { get; init; }
    public bool IsExtra(GatheringEntry entry) => HasExtras && entry.Shared;
    public Trip? Trip { get; init; }
    public bool Deferred => Trip?.TooLate == true;
    internal int? DeferredAt { get; init; }

    // A deferred route can still be on screen for a few seconds after the next window opens.
    private bool StillDeferred(int et) => Deferred &&
        (DeferredAt is not int start || (et - start + 1440) % 1440 < OpensIn);
    public int OpensFrom(int et) => StillDeferred(et) ? Routes.NextOpening(Node, et) : Routes.OpensIn(Node, et);

    internal (bool Opening, int Seconds) Countdown(long unixMilliseconds, bool waiting)
    {
        if (Node.Kind != NodeKind.Timed) return (false, 0);
        long elapsed = unixMilliseconds % EorzeaClock.DayMilliseconds;
        if (elapsed < 0) elapsed += EorzeaClock.DayMilliseconds;
        int et = EorzeaClock.MinuteAt(elapsed);
        var (left, next) = Routes.WindowBounds(Node, et);
        bool opening = waiting && (left == 0 || StillDeferred(et));
        int delta = opening ? next : left;
        if (delta <= 0) return (false, 0);
        double until = ((et + delta) * EorzeaClock.DayMilliseconds / 1440d - elapsed) / 1000d;
        return (opening, (int)Math.Ceiling(until));
    }
}

internal sealed record World(int Minute, uint Territory, GatheringJob? Job, int Miner, int Botanist,
    int Perception, int Gp)
{
    public Vector2? Position { get; init; }
    public bool ChangingEquipment { get; init; }
    public int? OtherJobPerception { get; init; }
    public bool MinerCollect { get; init; } = true;
    public bool BotanistCollect { get; init; } = true;
    public bool CanCollect(GatheringJob job) => job == GatheringJob.Miner ? MinerCollect : BotanistCollect;
    public int Level(GatheringJob job) => job == GatheringJob.Miner ? Miner : Botanist;

    // Each territory has its own coordinate system. Both values are world X/Z, not map display units.
    public float? DistanceTo(GatheringNode node)
    {
        if (node.TerritoryId != Territory || Position is not { } from || node.Center is not { } to) return null;
        var distance = Vector2.Distance(from, to);
        return float.IsFinite(distance) ? distance : null;
    }

    public bool CanPlan(GatheringEntry e, GatheringNode n) =>
        e.DeliveryReady && n.FolkloreUnlocked && n.Kind != NodeKind.Unknown && n.TerritoryId != 0 &&
        (!e.Collectable || CanCollect(n.Job)) && Level(n.Job) >= e.Level &&
        (Job == n.Job ? ChangingEquipment || e.RequiredPerception <= Perception
                      : OtherJobPerception == null || e.RequiredPerception <= OtherJobPerception);
}

// One visit is a physical point. Retry limits are per base, not per item or per character inventory.
internal sealed class Visits
{
    private readonly Dictionary<uint, int> misses = [];
    private readonly Dictionary<uint, int> hiddenMisses = [];
    private readonly Dictionary<uint, long> hiddenWaits = [];
    private readonly HashSet<uint> absentDeliveries = [];
    public void DeferDelivery(uint itemId) => absentDeliveries.Add(itemId);
    public bool DeferredDelivery(uint itemId) => absentDeliveries.Contains(itemId);

    public string? DeliveryBlock(IEnumerable<GatheringEntry> entries, Filter scope)
    {
        bool any = false, missingSlot = false;
        foreach (var e in entries)
        {
            if (e.Gathered || !scope.Accept(e)) continue;
            bool deferred = DeferredDelivery(e.ItemId);
            if (e.Delivery == null || e.DeliveryReady && !deferred) return null;
            any = true;
            missingSlot |= deferred;
        }
        if (!any) return null;
        return missingSlot ? "剩余老主顾素材本次暂不可采，请查看采集记录。" :
            "剩余素材的老主顾尚未解锁或未确认，请查看「设置 → 集成与诊断」。";
    }

    private readonly Dictionary<uint, long> blocked = [];
    private readonly Dictionary<uint, long> recentlyUsed = [];
    private readonly Dictionary<uint, string> reasons = [];
    public IReadOnlyDictionary<uint, string> Reasons => reasons;
    public bool Cooling(long now) => blocked.Values.Any(t => t != long.MaxValue && t > now) ||
        hiddenWaits.Values.Any(t => t > now);
    public bool CanVisit(uint id, long now) => blocked.GetValueOrDefault(id) <= now &&
        hiddenWaits.GetValueOrDefault(id) <= now;
    public bool Used(uint point, long now) => recentlyUsed.GetValueOrDefault(point) > now;

    public void ResumeHidden(int gp)
    {
        if (gp >= NodePlanner.RevealCost) hiddenWaits.Clear();
    }

    public void MissedWindow(Route route, long now, string reason)
    {
        var id = route.Node.BaseId;
        reasons[id] = $"{route.Node.Place} · {route.Anchor.Name} · {reason}";
        blocked[id] = Math.Max(now + 4000, route.Trip?.ClosesAt ?? now);
    }

    public (int HiddenMisses, long? RetryAt) Complete(Visit visit, long now, int limit,
        int hiddenLimit = Preferences.MinHiddenRetries, int? gp = null, Func<long, long?>? cooldownEnd = null)
    {
        if (visit.Closing != null && visit.Done.Count == 0)
        {
            MissedWindow(visit.Route, now, "限时窗口已结束");
            return default;
        }

        var route = visit.Route;
        uint id = route.Node.BaseId;
        if (visit.Done.Count == 0 && visit.Planner.Attempted.Count == 0 && visit.Planner.RollCount == 0)
        {
            // Immediately reopening a used point is not a fresh chance to find a seed.
            if (visit.Planner.Revisit && !visit.Planner.Refreshed && route.Targets.All(t => route.IsExtra(t) || t.Hidden))
                return default;
            if (visit.HiddenAbsent || visit.Planner.Refreshed)
            {
                RememberPoint(route, visit.PointId, now);
                if (!visit.HiddenAbsent || route.Node.Kind != NodeKind.Regular) return default;
                int count = hiddenMisses[id] = hiddenMisses.GetValueOrDefault(id) + 1;
                // Only a confirmed live cooldown may defer the station. Recheck on
                // subsequent visits if GP or the cooldown didn't qualify at the limit.
                if (count >= hiddenLimit && gp is >= 0 and < NodePlanner.RevealCost &&
                    cooldownEnd?.Invoke(now) is long until && until > now)
                {
                    hiddenWaits[id] = until;
                    hiddenMisses.Remove(id);
                    return (count, until);
                }
                return (count, null);
            }
        }
        Record(route, now, visit.PointId, visit.Done.Count, visit.Reason ?? "目标未出现", limit);
        return default;
    }

    public void Stuck(Route route, long now, int limit, string reason = "导航脱困失败")
    {
        Record(route, now, 0, 0, reason, limit);
        uint id = route.Node.BaseId;
        if (blocked[id] != long.MaxValue)
            blocked[id] = route.Trip is { } trip ? Math.Max(now + 4000, trip.ClosesAt) : now + 180_000;
    }

    public void Record(Route route, long now, uint point, int progress, string reason, int limit = 5)
    {
        uint id = route.Node.BaseId;
        if (point != 0) hiddenMisses.Remove(id);
        if (progress > 0)
        {
            misses.Remove(id);
            reasons.Remove(id);
        }
        else
        {
            var count = misses[id] = misses.GetValueOrDefault(id) + 1;
            reasons[id] = $"{route.Node.Place} · {route.Anchor.Name} · {reason}（{count} 次）";
            // Don't let an unreachable target monopolize the queue, even after a cooldown.
            if (count >= limit)
                blocked[id] = count >= limit * 2 ? long.MaxValue : now + 180_000;
            else if (point == 0)
                blocked[id] = now + 30_000;
        }
        RememberPoint(route, point, now);
    }

    private void RememberPoint(Route route, uint point, long now)
    {
        if (point == 0) return;
        recentlyUsed[point] = now + 12_000;
        uint id = route.Node.BaseId;
        if (route.Node.Kind == NodeKind.Timed && route.MinutesLeft > 0)
            blocked[id] = Math.Max(blocked.GetValueOrDefault(id), route.Trip?.ClosesAt ?? now + route.MinutesLeft * 2917L);
    }
}

internal static class Routes
{
    private static GatheringEntry? SourceFor(GatheringEntry result, IEnumerable<GatheringEntry> log) =>
        result is { Sublime: true, Collectable: true, GatheringItemId: > 0 }
            ? log.FirstOrDefault(e => !e.Sublime && e.Collectable && e.SublimeVariantId == result.GatheringItemId)
            : null;

    // GBR can navigate to the source slot even when only the variant remains unregistered.
    public static uint NavigationId(GatheringEntry e, IEnumerable<GatheringEntry> log) =>
        e.Sublime ? SourceFor(e, log)?.ItemId ?? 0 : e.ItemId;

    // Whole ET minutes to the latest active close and the next strictly future start.
    // The mini window also reads these each frame, so don't allocate LINQ iterators.
    internal static (int Left, int Next) WindowBounds(GatheringNode node, int et)
    {
        if (et < 0 && node.Kind == NodeKind.Timed) return (0, -1);
        int left = node.Kind == NodeKind.Regular ? int.MaxValue : 0, next = -1;
        for (int i = 0; i < node.Windows.Count; ++i)
        {
            var window = node.Windows[i];
            if (window.DurationMinutes <= 0) continue;
            int elapsed = (et - window.StartMinute + 1440) % 1440;
            left = Math.Max(left, window.DurationMinutes - elapsed);
            if (next < 0 || 1440 - elapsed < next) next = 1440 - elapsed;
        }
        return (left, next);
    }

    public static int Left(GatheringNode node, int et) => WindowBounds(node, et).Left;

    public static int OpensIn(GatheringNode node, int et)
    {
        var (left, next) = WindowBounds(node, et);
        return left > 0 ? 0 : next;
    }

    public static int NextOpening(GatheringNode node, int et) => WindowBounds(node, et).Next;

    public static List<Route> Plan(IEnumerable<GatheringEntry> log, Filter filter, World world, Visits visits,
        long now, List<Route>? upcoming = null, List<GatheringNode>? awaitingClock = null)
    {
        var entries = log as IReadOnlyList<GatheringEntry> ?? log.ToArray();
        upcoming?.Clear();
        awaitingClock?.Clear();
        visits.ResumeHidden(world.Gp);
        // Resolve sources against the entire log, outside the completion and scope filters.
        var candidates =
            from entry in entries
            where !entry.Gathered && filter.AcceptAtNode(entry) && !visits.DeferredDelivery(entry.ItemId)
            let extra = filter.SharedAlongside && entry.Shared
            let source = SourceFor(entry, entries)
            from node in entry.Nodes
            where filter.Accept(node) && world.CanPlan(entry, node) && visits.CanVisit(node.BaseId, now)
            let opens = OpensIn(node, world.Minute)
            where opens == 0 || opens > 0 && upcoming != null ||
                opens < 0 && awaitingClock != null && world.Minute < 0 && node.Kind == NodeKind.Timed &&
                node.Windows.Any(w => w.DurationMinutes > 0)
            where !entry.Sublime || source != null && filter.Ignored?.Contains(source.ItemId) != true && source.Nodes.Any(n =>
                n.BaseId == node.BaseId && n.Job == node.Job && n.TerritoryId == node.TerritoryId &&
                filter.Accept(n) && world.CanPlan(source, n) && (opens < 0
                    ? node.Windows.Any(w => w.DurationMinutes > 0 && Left(n, w.StartMinute) > 0)
                    : Left(n, (world.Minute + opens) % 1440) > 0))
            select (Node: node, Entry: entry, Source: source, Opens: opens, Extra: extra);
        var groups = candidates.GroupBy(x => (x.Node.BaseId, x.Node.Job, x.Node.TerritoryId, x.Opens));
        List<Route> plans = [];
        foreach (var group in groups)
        {
            // Only primary targets can open a route, reserve a time window or influence its rank.
            var primary = group.Where(x => !x.Extra);
            var node = primary.FirstOrDefault().Node;
            if (node == null) continue;
            // Only a real target that passed the usual eligibility checks can
            // justify waiting for the clock. Never dispatch an undated station.
            if (group.Key.Opens < 0)
            {
                awaitingClock!.Add(node);
                continue;
            }
            var left = Left(node, world.Minute);
            var targets = primary.Select(x => x.Entry).DistinctBy(e => e.GatheringItemId)
                .OrderBy(e => e.Hidden).ThenBy(e => e.Collectable).ThenBy(e => e.Level).ToArray();
            var sublime = primary.Where(x => x.Source != null)
                .Select(x => new SublimeGoal(x.Source!, x.Entry)).FirstOrDefault();
            // A source and its result are two log flags but share one physical slot.
            var slots = primary.Select(x => x.Source ?? x.Entry).DistinctBy(e => e.GatheringItemId).ToArray();
            var ordinary = slots.Count(e => !e.Hidden);
            var hidden = slots.Length != ordinary;
            // Hidden alternatives compete for the same reveal. Credit at most one in the coverage estimate.
            var score = ordinary * 100 + (hidden ? 55 : 0) +
                        (node.TerritoryId == world.Territory ? 135 : 0) + (node.Job == world.Job ? 25 : 0);
            if (node.Kind == NodeKind.Timed)
            {
                score += 10000 + Math.Max(0, 360 - left) * 2;
                if (left <= 45) score += 1000;
                if (node.BaseId == 340 && targets.Any(e => e.ItemId == 10335)) score += 420;
            }
            else if (ordinary == 0) score -= 1200; // finish mixed nodes before farming seeds
            if (ordinary == 0 && world.Gp < 200) score -= 100;
            var route = new Route(node, sublime?.Source ?? targets[0], targets, left, score, sublime);
            if (group.Any(x => x.Extra))
            {
                var extras = group.Where(x => x.Extra).Select(x => x.Entry).DistinctBy(e => e.GatheringItemId)
                    .OrderBy(e => e.Collectable).ThenBy(e => e.Level);
                route = route with { Targets = [..targets, ..extras], HasExtras = true };
            }
            int opens = group.Key.Opens;
            if (opens == 0 && node.Kind == NodeKind.Timed)
            {
                route = route with { Trip = Trip.Estimate(route, world, now) };
                if (route.Deferred) opens = NextOpening(node, world.Minute);
            }
            if (opens == 0) plans.Add(route);
            else if (opens > 0) upcoming?.Add(route with { OpensIn = opens, DeferredAt = route.Deferred ? world.Minute : null });
        }
        upcoming?.Sort((a, b) => a.OpensIn != b.OpensIn ? a.OpensIn.CompareTo(b.OpensIn)
            : a.Node.BaseId.CompareTo(b.Node.BaseId));
        // Regular routes always use proximity. Only the timed-first mode gives
        // timed routes their own group where urgency still takes precedence.
        bool TimedPriority(Route r) => !filter.NearbyFirst && r.Node.Kind == NodeKind.Timed;
        return plans.OrderByDescending(TimedPriority)
            .ThenByDescending(r => !TimedPriority(r) && r.Node.TerritoryId == world.Territory)
            .ThenBy(r => TimedPriority(r) ? 0 : world.DistanceTo(r.Node) ?? float.PositiveInfinity)
            .ThenByDescending(r => r.Node.Kind == NodeKind.Timed)
            .ThenByDescending(r => r.Score).ThenBy(r => r.Node.BaseId).ToList();
    }
}
