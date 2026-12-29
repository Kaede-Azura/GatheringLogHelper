using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

internal enum Phase { Idle, Planning, Navigating, AtNode, Settling, Cleanup, Repairing }
internal enum ExitStage { Requested, Checked, Cleared, Rechecked, Confirmed }

internal sealed class Visit(Route route, uint pointId, InventorySnapshot start, int quota, bool repeatSublime = true)
{
    internal readonly Route Route = route;
    internal readonly uint PointId = pointId;
    internal ulong ObjectId;
    internal readonly InventorySnapshot Start = start;
    internal readonly NodePlanner Planner = new() { Goal = route.Sublime, RepeatSublime = repeatSublime };
    internal readonly Dictionary<uint, GatheringEntry> Targets = IncludeSource(route);
    internal readonly HashSet<uint> Done = [];
    internal readonly Dictionary<uint, int> Receipts = [];
    internal int ConfirmedRolls;
    internal readonly int Quota = quota;
    internal bool HiddenAbsent { get; private set; }
    internal bool CanClean = true;
    internal ExitStage Exit;
    internal long ExitCheckedAt;
    internal ushort ExitDialogId;
    internal Frame? LastDecisionFrame;
    internal string? Reason;
    internal Pending? Pending;
    internal WaitingSkill? Waiting;
    internal TimedClosure? Closing;
    internal InventorySnapshot Last = start;
    internal long StableSince;
    internal long ClosedAt;
    private bool testHitConfirmed;

    // The addon can disappear briefly during handoff, or expose integrity
    // before the slots. An empty reader is not evidence of a missing item.
    internal bool WaitForOpening(Frame? frame, long elapsed)
    {
        if (Planner.HasActed || frame is { Masterpiece: > 0 } or { Slots.Length: > 0 }) return false;
        LastDecisionFrame = null;
        return frame != null || elapsed < 1500;
    }

    // A rejected action may have been processed after all. Never authorize
    // destructive work for this visit, even if the previous receipts match.
    internal DiscardMode CleanupMode(DiscardMode configured, bool pausing) =>
        (pausing || Closing?.UnconfirmedSkill == true) && configured is DiscardMode.Safe or DiscardMode.Full
            ? DiscardMode.Preview : configured;

    internal HashSet<uint> Needed(Func<uint, bool> registered, Visits visits)
    {
        if (!Route.RegisteredTest)
            return Route.Targets.Where(e => !visits.DeferredDelivery(e.ItemId) && !registered(e.GatheringItemId))
                .Select(e => e.ItemId).ToHashSet();

        var item = Route.Anchor;
        return Planner.Attempted.Count == 0 && !Planner.Revisit && Route.Node.Kind == NodeKind.Regular &&
            Route.Targets is [var only] && only == item && Route.Sublime == null && !Route.HasExtras &&
            item is { Gathered: true, ItemId: > 19, Hidden: false, Collectable: false, Sublime: false } &&
            registered(item.GatheringItemId) ? [item.ItemId] : [];
    }

    private static bool TestSlot(Slot slot) =>
        slot is { Selectable: true, Hidden: false, Collectable: false, Crystal: false, Map: false };

    // Keep optional slots out of the primary decision entirely, including GP, durability
    // and the missing-slot check before exit. A collectible's own window has no slot list.
    internal (Decision Action, int Quota) Decide(Frame frame, HashSet<uint> needed, SessionGoal goal,
        int gp, Func<Step, bool> available, bool refresh, bool boost, int freeSlots)
    {
        if (Route.RegisteredTest)
        {
            // Test the pinned item once even when both achievement quotas are already satisfied.
            uint id = Route.Anchor.ItemId;
            if (Planner.Attempted.Count != 0 || Planner.Revisit || !needed.Contains(id))
                return (new(Step.Leave, Reason: "单点测试结束"), 0);
            if (frame is not { Masterpiece: 0, Quick: false, Integrity: > 0 } || freeSlots <= 0 ||
                frame.Slots.Count(s => s.Id == id) != 1 || !TestSlot(frame.Slots.First(s => s.Id == id)))
                return (new(Step.Leave, Reason: "未确认测试素材栏位"), 1);
            return (new(Step.Gather, id), 1);
        }
        int remaining = goal.Quota(Route.Node.Job);
        if (Route.HasExtras)
        {
            bool sharedOnly = Done.Count > 0 && needed.Count > 0 && needed.All(id => Targets[id].Shared) &&
                (frame.Masterpiece == 0 || needed.Contains(frame.Masterpiece));
            if (sharedOnly)
            {
                needed.RemoveWhere(id => !CanGatherExtra(id));
                // Shared entries never consume achievement quota, including at the last stop.
                int extraQuota = goal.IsAchievement ? needed.Count : Math.Min(Quota - Done.Count, remaining);
                return (Planner.Decide(frame, needed, false, false, gp, _ => false, false, false,
                    extraQuota, freeSlots), extraQuota);
            }
            needed.RemoveWhere(id => Targets[id].Shared);
        }
        int quota = DecisionQuota(remaining, needed);
        bool hidden = needed.Any(id => Targets[id].Hidden);
        bool onlyHidden = hidden && needed.All(id => Targets[id].Hidden);
        var decision = Planner.Decide(frame, needed, hidden, Route.Node.Kind == NodeKind.Regular, gp, available,
            refresh && onlyHidden, boost, quota, freeSlots);
        // Inspect the remaining primary IDs after Reveal. A different seed or a map
        // occupies the hidden slot too. Keep this observation if a crystal ends the visit.
        if (!Planner.Revisit && !Planner.Refreshed)
            HiddenAbsent = onlyHidden && quota > 0 && frame.Masterpiece == 0 &&
                decision.Step is Step.Refresh or Step.Leave && Planner.Attempted.Count == 0 &&
                Planner.RollCount == 0 &&
                frame.Slots.Any(s => s.Id != 0) && !frame.Slots.Any(s => needed.Contains(s.Id));
        return (decision, quota);

        bool CanGatherExtra(uint id)
        {
            if (frame.Masterpiece != 0) return frame.Masterpiece == id && Planner.Opened == id;
            var entry = Targets[id];
            if (freeSlots <= 0 || frame.Integrity < (entry.Collectable ? 2 : 1)) return false;
            var slot = frame.Slots.FirstOrDefault(s => s.Id == id);
            return slot.Selectable && slot.Collectable == entry.Collectable && frame.Slots.Count(s => s.Id == id) == 1;
        }
    }

    // A milestone may be reached by the first ordinary hit. At a mixed timed node,
    // finish the already selected missing slots before leaving.
    // This does not expand the route's filter or authorize another navigation.
    internal int DecisionQuota(int remaining, ISet<uint> needed)
    {
        int left = Math.Min(Quota - Done.Count, remaining);
        if (Route.Node.Kind != NodeKind.Timed || Quota <= 0 || Planner.Revisit ||
            !Route.Targets.Any(e => !Route.IsExtra(e) && !e.Collectable) ||
            !Route.Targets.Any(e => !Route.IsExtra(e) && e.Collectable && needed.Contains(e.ItemId))) return left;
        return Math.Max(left, Route.Targets.Count(e => needed.Contains(e.ItemId)));
    }

    // Only a genuinely absent, unattempted delivery is deferrable. An inaccessible
    // or ambiguous slot, an unexpected window or a missing non-delivery still stops.
    internal bool CanDeferDelivery(GatheringEntry entry, Frame frame, IReadOnlyList<GatheringEntry> entries) =>
        entry is { Delivery.QuestId: > 0, DeliveryUnlocked: true, Collectable: true, Hidden: false } &&
        Route.Node.Kind == NodeKind.Regular && Pending == null && Waiting == null && CanClean &&
        frame is { Masterpiece: 0, Quick: false } && !Planner.Attempted.Contains(entry.ItemId) &&
        !frame.Slots.Any(s => s.Id == entry.ItemId) &&
        frame.Slots.Any(s => s.Selectable && !s.Crystal && entries.Any(other => other.ItemId == s.Id &&
            other.Nodes.Any(n => n.BaseId == Route.Node.BaseId && n.TerritoryId == Route.Node.TerritoryId && n.Job == Route.Node.Job)));

    internal GatheringEntry? UnresolvedTarget(Frame frame, HashSet<uint> needed, int quota, int perception)
    {
        if (Planner.Revisit || Planner.Refreshed || Planner.BothRollsReceived || quota <= 0) return null;
        foreach (var entry in Route.Targets)
        {
            if (!needed.Contains(entry.ItemId)) continue;
            var source = entry.Sublime ? Route.Sublime?.Source : entry;
            if (source == null || source.Hidden || source.RequiredPerception > perception ||
                Planner.Attempted.Contains(source.ItemId) ||
                source.ItemId == Route.Sublime?.Source.ItemId && Planner.RollCount > 0) continue;
            var matches = frame.Slots.Where(s => s.Id == source.ItemId).ToArray();
            if (matches.Length != 1 || !matches[0].Selectable || matches[0].Collectable != source.Collectable ||
                Route.RegisteredTest && !TestSlot(matches[0]))
                return source;
        }
        return null;
    }

    private static Dictionary<uint, GatheringEntry> IncludeSource(Route route)
    {
        var entries = route.Targets.ToDictionary(t => t.ItemId);
        if (route.Sublime is { } goal) entries.TryAdd(goal.Source.ItemId, goal.Source);
        return entries;
    }

    internal void MarkDone(uint id)
    {
        // A source used to obtain a variant can already be registered or outside the filter.
        if (!Route.RegisteredTest && Route.Targets.Any(t => t.ItemId == id && !t.Gathered)) Done.Add(id);
    }

    public void Observe(InventorySnapshot current, Func<uint, bool> registered)
    {
        var sent = Pending;
        if (sent?.Action.Step == Step.Roll)
            sent.ObserveRoll(this, current, registered);
        else if (sent is not null && sent.Action.Step is Step.Gather or Step.Collect)
        {
            var id = sent.Action.Id;
            var delta = current.Total(id) - sent.Before.Total(id);
            var landed = registered(Targets[id].GatheringItemId);
            if (Route.RegisteredTest && !ValidTestInventory(sent, current))
                CanClean = false;
            if (landed) MarkDone(id);
            if (delta > 0 && landed && id > 19)
            {
                if (sent.Action.Step == Step.Collect ? delta != 1 : delta > sent.MaxGain)
                    CanClean = false;
                else Receipts[id] = current.Total(id) - Start.Total(id);
            }
            if (!sent.Before.Stacks.Where(x => x.ItemId != id)
                .SequenceEqual(current.Stacks.Where(x => x.ItemId != id))) CanClean = false;
            // The last swing can close the gathering window before an integrity update.
            if (Route.RegisteredTest && sent.Frame.Integrity == 1 && ClosedAt > 0 && ClosedAt >= sent.SentAt)
                ConfirmTestHit(sent);
        }
        else if (!Last.Matches(current)) CanClean = false;
        // The source's registration bit can arrive after the variant's inventory update.
        if (Route.Sublime is { } goal && Receipts.ContainsKey(goal.Result.ItemId) &&
            registered(goal.Source.GatheringItemId))
            MarkDone(goal.Source.ItemId);
        Last = current;
    }

    private bool ValidTestInventory(Pending sent, InventorySnapshot current)
    {
        if (Start.ContentId == 0 || current.ContentId != Start.ContentId || !sent.Before.Matches(Start))
            return false;
        if (Last.Matches(current)) return true;
        // One inventory change only. An existing stack may grow but cannot move,
        // shrink or change flags, even when the net total would look correct.
        if (!Last.Matches(Start)) return false;
        var id = Route.Anchor.ItemId;
        foreach (var old in Start.Stacks.Where(s => s.ItemId == id))
        {
            var next = current.Stacks.FirstOrDefault(s => s.Bag == old.Bag && s.Slot == old.Slot);
            if (next.Quantity < old.Quantity || next with { Quantity = old.Quantity } != old) return false;
        }
        return current.Stacks.All(s => s.ItemId != id || s.IsPlain);
    }

    // An existing notebook flag cannot prove a hit. Require a fresh inventory gain
    // together with the spent integrity (or the last-use closure) and never credit Done.
    internal bool ConfirmTestHit(Pending sent)
    {
        if (!Route.RegisteredTest || !CanClean || !ReferenceEquals(sent, Pending) ||
            sent.Action.Step != Step.Gather || sent.Action.Id != Route.Anchor.ItemId ||
            !Planner.Attempted.Contains(sent.Action.Id) || Receipts.GetValueOrDefault(sent.Action.Id) <= 0)
            return false;
        testHitConfirmed = true;
        return true;
    }

    public bool AllVerified(Func<uint, bool> registered) => CanClean &&
        (!Route.RegisteredTest || testHitConfirmed && Planner.Attempted.Count == 1 && Receipts.Count == 1) &&
        ConfirmedRolls == Planner.RollCount && Pending is not { Action.Step: Step.Roll, ConfirmedRoll: 0 } &&
        Receipts.All(r => r.Value > 0 && Last.Total(r.Key) - Start.Total(r.Key) == r.Value &&
            registered(Targets[r.Key].GatheringItemId)) &&
        Done.All(id => registered(Targets[id].GatheringItemId)) &&
        Planner.Attempted.All(id => (Route.RegisteredTest ? id == Route.Anchor.ItemId : Done.Contains(id)) &&
            registered(Targets[id].GatheringItemId)
            && (id <= 19 || Receipts.ContainsKey(id)));
}

// Keep values only, never a game object, action manager or slot pointer across frames.
internal sealed record WaitingSkill(Decision Action, Frame Window, InventorySnapshot Bags, uint Status)
{
    public bool Matches(Frame current, InventorySnapshot inventory) =>
        Window.Masterpiece == current.Masterpiece && Window.Value == current.Value &&
        Window.MaxValue == current.MaxValue && Window.Integrity == current.Integrity &&
        Window.Max == current.Max && !current.Quick && Bags.Matches(inventory);
}

internal sealed record Pending(Decision Action, Frame Frame, InventorySnapshot Before, long SentAt, int MaxGain)
{
    internal uint ConfirmedRoll { get; private set; }
    private InventoryStack? candidate;
    private bool invalidRoll, registeredRoll, registeredSource;

    // The game may update the log, the bags and the gathering window on different frames.
    // Neither an already-set registration bit nor a prior hit's receipt confirms this action.
    internal void ObserveRoll(Visit visit, InventorySnapshot current, Func<uint, bool> registered)
    {
        if (invalidRoll) return;
        var goal = visit.Route.Sublime;
        if (goal == null || goal.Source.ItemId != Action.Id || Frame.Masterpiece != Action.Id ||
            Frame.Value != 1000 || Frame.MaxValue != 1000 || Frame.Integrity < 1 || current.ContentId != Before.ContentId ||
            current.ContentId != visit.Start.ContentId || current.ContentId == 0 ||
            (candidate == null ? !visit.Last.Matches(Before) : !visit.Last.Matches(current)))
        {
            Invalidate(visit);
            return;
        }
        if (candidate == null)
        {
            if (current.Matches(Before)) return;
            // Exactly one new slot; all old slots, including identical collectables, must survive.
            var added = current.Stacks.Where(s => !Before.Stacks.Any(o => o.Bag == s.Bag && o.Slot == s.Slot)).ToArray();
            if (added.Length != 1 || !added[0].IsCollectable || added[0].SpiritbondOrCollectability != 1000 ||
                (added[0].ItemId != goal.Source.ItemId && added[0].ItemId != goal.Result.ItemId) ||
                !current.Stacks.Where(s => s != added[0]).SequenceEqual(Before.Stacks))
            {
                Invalidate(visit);
                return;
            }
            candidate = added[0];
        }
        registeredSource = registered(goal.Source.GatheringItemId);
        registeredRoll = candidate.Value.ItemId == goal.Source.ItemId
            ? registeredSource : registered(goal.Result.GatheringItemId);
        // At zero integrity the window may close before it ever publishes a final frame.
        if (Frame.Integrity == 1 && visit.ClosedAt > 0 && visit.ClosedAt >= SentAt)
            ConfirmRoll(visit);
    }

    private void Invalidate(Visit visit)
    {
        invalidRoll = true;
        visit.CanClean = false;
    }

    private bool ConfirmRoll(Visit visit)
    {
        if (invalidRoll || candidate is not { } item || !registeredRoll) return false;
        if (ConfirmedRoll != 0) return true;
        if (visit.ConfirmedRolls + 1 != visit.Planner.RollCount)
        {
            Invalidate(visit);
            return false;
        }
        ConfirmedRoll = item.ItemId;
        visit.ConfirmedRolls++;
        visit.Planner.ConfirmRoll(ConfirmedRoll);
        visit.Receipts[ConfirmedRoll] = visit.Receipts.GetValueOrDefault(ConfirmedRoll) + 1;
        visit.MarkDone(ConfirmedRoll);
        if (registeredSource) visit.MarkDone(Action.Id);
        return true;
    }

    public bool Complete(Frame f, Visit visit, long now)
    {
        var elapsed = now - SentAt;
        if (elapsed < 550) return false;
        switch (Action.Step)
        {
            case Step.Open: return f.Masterpiece == Action.Id;
            case Step.Back: return f.Masterpiece == 0;
            case Step.Scrutiny: return SameMasterpiece(f) && !Frame.Scrutiny && f.Scrutiny;
            case Step.Scour:
            case Step.Brazen:
            case Step.Refine:
                return SameMasterpiece(f) && f.Value > Frame.Value && (!Frame.Scrutiny || !f.Scrutiny);
            case Step.Roll:
                return (f.Integrity == Frame.Integrity - 1 || (Frame.Integrity == 1 && visit.Planner.Revisit))
                    && ConfirmRoll(visit);
            case Step.Collect:
            case Step.Gather:
                bool spent = f.Integrity == Frame.Integrity - 1 || Frame.Integrity == 1 && visit.Planner.Revisit;
                if (visit.Route.RegisteredTest)
                {
                    if (spent && visit.ConfirmTestHit(this)) return true;
                }
                else if (visit.Done.Contains(Action.Id) && (Action.Id <= 19 || visit.Receipts.ContainsKey(Action.Id)))
                    return spent;
                // A failed attempt still consumes a use. Wait for packet ordering, never click the same item twice.
                if (elapsed > 2600 && f.Integrity < Frame.Integrity)
                {
                    visit.CanClean = false;
                    visit.Reason = visit.Route.RegisteredTest ? "未确认测试素材入包" : "采集未登记，换点重试";
                    return true;
                }
                return false;
            case Step.Refresh: return f.Integrity < Frame.Integrity;
            case Step.Reveal: return f.Slots.Any(s => s.Hidden || s.Map) || elapsed >= 2200;
            case Step.Restore:
            case Step.Wise: return f.Integrity > Frame.Integrity;
            case Step.Leave: return false;
            default: return elapsed >= 1200;
        }
    }

    private bool SameMasterpiece(Frame f) => f.Masterpiece != 0 && f.Masterpiece == Frame.Masterpiece &&
        (Action.Id == 0 || f.Masterpiece == Action.Id);
}
