namespace GatheringLogHelper.Services;

internal sealed record CleanupReview(IReadOnlyList<string> Lines, int Quantity, string? Notice = null);

internal sealed partial class DiscardService
{
    // Keep verified quantities, never reconstruct an action from log text or total inventory.
    private readonly Dictionary<(int Bag, int Slot), Work> deferred = [];
    private InventorySnapshot? lastBags;
    private (CleanupReview View, InventorySnapshot Bags, Work[] Items)? reviewed;

    private void ClearDeferred()
    {
        deferred.Clear();
        lastBags = null;
        reviewed = null;
    }

    internal void ObserveBags(InventorySnapshot bags)
    {
        if (lastBags is not { } previous) return;
        if (previous.ContentId != bags.ContentId)
        {
            ClearDeferred();
            return;
        }
        if (previous.Matches(bags)) return;
        reviewed = null;
        lastBags = bags;
        // A cordial may have been consumed between nodes. Only retain items whose
        // entire set of stacks still matches, including locations and collectability.
        var differences = previous.Stacks.ToHashSet();
        differences.SymmetricExceptWith(bags.Stacks);
        var changed = differences.Select(s => s.ItemId).ToHashSet();
        foreach (var key in deferred.Where(p => changed.Contains(p.Value.Stack.ItemId)).Select(p => p.Key).ToArray())
            deferred.Remove(key);
    }

    private void Remember(InventorySnapshot before, InventorySnapshot after)
    {
        reviewed = null;
        ObserveBags(before);
        foreach (var work in queue)
        {
            var stack = work.Stack;
            if (stack.ItemId <= 19 || !catalog.ContainsKey(stack.ItemId)) continue;
            var key = (stack.Bag, stack.Slot);
            var previous = deferred.GetValueOrDefault(key);
            // A skipped yield in this slot breaks continuity, even if the ID matches.
            int prior = previous.Stack == (stack with { Quantity = stack.Quantity - work.Quantity })
                ? previous.Quantity : 0;
            deferred[key] = work with { Quantity = prior + work.Quantity };
        }
        lastBags = after;
    }

    internal CleanupReview Review(IReadOnlySet<uint> protectedItems)
    {
        reviewed = null;
        if (Busy || inventory.Capture() is not { } bags)
            return new([], 0, "暂时无法核对背包，请稍后重新预览。");
        ObserveBags(bags);
        var items = new List<Work>();
        var lines = new List<string>();
        var learning = new HashSet<uint>();
        // A verified whole stack can free the slot needed for later splits.
        foreach (var work in deferred.Values.OrderBy(w => w.Split))
        {
            var stack = work.Stack;
            if (protectedItems.Contains(stack.ItemId) || !bags.Stacks.Contains(stack) ||
                !inventory.Eligible(stack, work.Extended)) continue;
            if (work.Split && bags.FreeSlots == 0 && items.Count == 0)
                return new([], 0, "需要拆分新增数量，请先腾出一个背包空格。");

            bool use = false;
            if (GatheredMinions.CompanionId(stack.ItemId) != 0)
            {
                if (inventory.MinionUnlocked(bags.ContentId, stack.ItemId) is not { } unlocked) continue;
                use = !unlocked && learning.Add(stack.ItemId);
            }
            items.Add(work with { UseMinion = use });
            var action = use ? "使用宠物" : work.Split ? "拆分后舍弃" : "舍弃";
            var value = stack.IsCollectable ? $" · 收藏价值 {stack.SpiritbondOrCollectability}" : "";
            lines.Add($"{action}  {Name(stack.ItemId)} × {work.Quantity}{value}  ·  {SlotDetail(stack)}");
        }
        var view = new CleanupReview(lines.AsReadOnly(), items.Sum(w => w.Quantity));
        reviewed = (view, bags, items.ToArray());
        return view;
    }

    internal bool BeginReviewed(CleanupReview view, IReadOnlySet<uint> protectedItems)
    {
        if (Busy || reviewed is not { } plan || !ReferenceEquals(view, plan.View)) return false;
        reviewed = null;
        if (plan.Items.Length == 0 || inventory.Capture() is not { } current) return false;
        ObserveBags(current);
        if (!plan.Bags.Matches(current) ||
            plan.Items.Any(w => protectedItems.Contains(w.Stack.ItemId) || !inventory.Eligible(w.Stack, w.Extended)))
            return false;

        ClearDeferred();
        Failed = BagChangedBeforeSubmit = SkippedBeforeSubmit = preflightWaiting = false;
        discarded = learned = 0;
        queue.Clear();
        foreach (var work in plan.Items) queue.Enqueue(work);
        Record($"已确认一键清理 · {queue.Count} 组，共 {view.Quantity} 件");
        StartBatch(current);
        return true;
    }
}
