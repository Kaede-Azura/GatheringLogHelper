using System;
using System.Collections.Generic;
using System.Linq;

namespace GatheringLogHelper.Services;

internal enum DiscardMode { Off, Preview, Safe, Full }

/// <summary>Processes verified gains, without background tasks or automatic retries.</summary>
internal sealed partial class DiscardService(IInventoryAccess inventory, Func<long>? clock = null)
{
    private readonly record struct Work(InventoryStack Stack, int Quantity, bool Extended, bool UseMinion = false)
    {
        internal bool Split => Quantity < Stack.Quantity;
    }

    private readonly Queue<Work> queue = new();
    private readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    private readonly List<RunEvent> log = [];
    private HashSet<uint> protectedIds = [];
    private readonly Dictionary<uint, GatheringEntry> catalog = [];
    private InventorySnapshot? expected;
    private Work? submitted;
    private Work? splitResult;
    private ushort openedDialog, checkedDialog;
    private bool confirmedDialog;
    private long nextAction;
    private long deadline;
    private int discarded, learned;

    internal bool Busy => expected != null;
    internal bool HasPending => submitted != null;
    internal bool Failed { get; private set; }
    internal bool BagChangedBeforeSubmit { get; private set; }
    internal bool SkippedBeforeSubmit { get; private set; }
    private bool preflightWaiting;
    internal string Status { get; private set; } = "未启动清理";
    internal IReadOnlyList<string> Preview { get; private set; } = [];
    internal IReadOnlyList<RunEvent> Log => log;
    internal long LogRevision { get; private set; }
    internal int TotalDiscarded { get; private set; }
    internal int TotalProtected { get; private set; }

    // Classify by every known source, never by the current route or item level.
    // Territory ExVersion 0..4 covers 2.x through 6.x, exactly 5 covers 7.x.
    internal static bool IsLegacy(GatheringEntry entry) =>
        entry.ItemId > 19 && entry.Nodes.Count != 0 &&
        entry.Nodes.All(n => n.TerritoryId != 0 && n.Expansion is >= 0 and < 5);

    private static bool IsDawntrailCollectable(GatheringEntry entry) =>
        entry is { ItemId: > 19, Collectable: true, Nodes.Count: > 0 } &&
        entry.Nodes.All(n => n.TerritoryId != 0 && n.Expansion == 5);

    // Reduction materials do not have a delivery tier. The agreed cutoff applies
    // only to the six known 7.x items, never as a default for an unknown item.
    internal static int? SafeCollectableCutoff(GatheringEntry entry)
    {
        if (!IsDawntrailCollectable(entry)) return null;
        if (entry.IsReducible)
            return entry.ItemId is 43931 or 43932 or 43933 or 43934 or 46247 or 46248 ? 600 : null;
        return entry.ThirdTier is > 0 and <= 1000 ? entry.ThirdTier : null;
    }

    private string Name(uint id) => catalog.TryGetValue(id, out var item) ? item.Name : "未知物品";

    private static string SlotDetail(InventoryStack stack, string? detail = null) =>
        $"背包 {stack.Bag + 1}，格 {stack.Slot + 1}" +
        (string.IsNullOrEmpty(detail) ? "" : $" · {detail}");

    internal void StartRun(IEnumerable<uint> protectedItems, IEnumerable<GatheringEntry>? entries = null,
        bool protectMinions = false)
    {
        if (Busy) throw new PluginMessageException("正在核对上次清理结果，请稍后再开始。");
        ClearDeferred();
        // Lock this run to the character's list. No profile edit may remove a guard mid-batch.
        protectedIds = protectedItems.ToHashSet();
        catalog.Clear();
        if (entries != null)
            foreach (var group in entries.GroupBy(e => e.ItemId))
            {
                if (protectMinions && GatheredMinions.CompanionId(group.Key) != 0) protectedIds.Add(group.Key);
                if (group.Count() == 1) catalog.Add(group.Key, group.First());
            }
        TotalDiscarded = TotalProtected = 0;
        log.Clear();
        ++LogRevision;
        Preview = [];
        Failed = BagChangedBeforeSubmit = SkippedBeforeSubmit = preflightWaiting = false;
        Status = "未启动清理";
    }

    private void Record(string text, EventKind kind = EventKind.Normal, string? detail = null, uint itemId = 0)
    {
        log.Add(RunEvent.Create(text, kind, detail, itemId));
        if (log.Count > 150) log.RemoveAt(0);
        ++LogRevision;
    }

    // Only verified receipts for this visit, including repeat yields and sublime rolls.
    internal void Begin(InventorySnapshot before, InventorySnapshot after,
        IReadOnlyDictionary<uint, int> receipts, DiscardMode mode, bool defer = false)
    {
        Failed = BagChangedBeforeSubmit = SkippedBeforeSubmit = preflightWaiting = false;
        if (Busy)
        {
            Cancel("上次背包清理尚未完成，已停止。请核对背包后重新开始。");
            return;
        }
        queue.Clear();
        Preview = [];
        if (mode is not (DiscardMode.Safe or DiscardMode.Full or DiscardMode.Preview))
        {
            Status = "清理已关闭";
            return;
        }

        discarded = learned = 0;
        var lines = new List<(string Text, InventoryStack Stack, EventKind Kind)>();
        if (!Plan(before, after, receipts, lines, mode))
        {
            Cancel("角色或背包变化与采集记录不符，已停止清理并保留物品。请核对背包后重试。");
            return;
        }
        Preview = lines.Select(line => line.Text).ToArray();
        TotalProtected += receipts.Values.Sum() - queue.Sum(work => work.Quantity);
        foreach (var (text, stack, kind) in lines)
            Record((mode == DiscardMode.Preview ? "仅预览 · " : "清理计划 · ") + text,
                kind, SlotDetail(stack), stack.ItemId);
        if (mode == DiscardMode.Preview || queue.Count == 0)
        {
            if (defer && mode == DiscardMode.Preview) Remember(before, after);
            else ObserveBags(after);
            Finish(mode == DiscardMode.Preview ? $"仅预览，可清理 {queue.Count} 组" : "没有符合条件的新增物品");
            return;
        }
        StartBatch(after);
    }

    private void StartBatch(InventorySnapshot after)
    {
        expected = after;
        Status = $"待清理 {queue.Count} 组";
        nextAction = now() + 250;
        deadline = now() + 5000;
    }

    private bool Plan(InventorySnapshot before, InventorySnapshot after,
        IReadOnlyDictionary<uint, int> receipts,
        List<(string Text, InventoryStack Stack, EventKind Kind)> lines, DiscardMode mode)
    {
        if (before.ContentId == 0 || before.ContentId != after.ContentId ||
            receipts.Any(r => r.Key == 0 || r.Value <= 0 || after.Total(r.Key) - before.Total(r.Key) != r.Value))
            return false;

        // Compare slot identity as well as totals. A sort, trade or transfer invalidates provenance.
        var previous = before.Stacks.ToDictionary(s => (s.Bag, s.Slot));
        foreach (var stack in after.Stacks)
        {
            var existing = previous.Remove((stack.Bag, stack.Slot), out var original);
            if (existing && original == stack)
                continue;
            if (!receipts.ContainsKey(stack.ItemId) || stack.Quantity <= original.Quantity ||
                (existing && (original with { Quantity = stack.Quantity }) != stack))
                return false;

            var item = mode == DiscardMode.Safe ? catalog.GetValueOrDefault(stack.ItemId) : null;
            bool legacy = item != null && IsLegacy(item);
            bool dawntrailCollectable = item != null && IsDawntrailCollectable(item);
            int? cutoff = item != null ? SafeCollectableCutoff(item) : null;
            bool belowCutoff = !existing && stack.IsCollectable && cutoff is int threshold &&
                               stack.SpiritbondOrCollectability > 0 && stack.SpiritbondOrCollectability < threshold;
            bool extended = legacy || belowCutoff || mode is DiscardMode.Full or DiscardMode.Preview;
            var work = new Work(stack, stack.Quantity - original.Quantity, extended);
            var description = $"{Name(stack.ItemId)} × {work.Quantity}";
            string message;
            var kind = EventKind.Normal;
            if (protectedIds.Contains(stack.ItemId))
                message = $"名单保护 · {description}";
            else if (GatheredMinions.CompanionId(stack.ItemId) != 0)
            {
                if (existing || !stack.IsPlain || stack.Quantity != 1 || !inventory.Eligible(stack, extended) ||
                    inventory.MinionUnlocked(after.ContentId, stack.ItemId) is not { } unlocked)
                {
                    message = $"无法确认宠物或收录状态，已保留 {description}";
                    kind = EventKind.Issue;
                }
                else
                {
                    bool use = !unlocked && !queue.Any(w => w.UseMinion && w.Stack.ItemId == stack.ItemId);
                    queue.Enqueue(work with { UseMinion = use });
                    message = use ? $"未收录 · 使用 {description}" :
                        unlocked ? $"已收录 · 舍弃 {description}" : $"收录后舍弃多余的 {description}";
                }
            }
            // Some collectible rows also allow ordinary stacks. Missing flags must
            // never let a 7.x collectible fall through to ordinary safe disposal.
            else if (!extended && (stack.IsCollectable || dawntrailCollectable))
                message = $"谨慎模式保留收藏品 {description} · 收藏价值 {stack.SpiritbondOrCollectability}" +
                    (cutoff != null ? $" · 保留门槛 {cutoff}" : " · 保留门槛未确认");
            else if (!extended && before.Total(stack.ItemId) != 0)
                message = $"谨慎模式保留已有库存 {description} · 原有 {before.Total(stack.ItemId)}";
            else if (!extended && !stack.IsPlain)
                message = $"谨慎模式保留特殊物品 {description}";
            else if (work.Split && (!stack.IsPlain || after.FreeSlots < 1))
            {
                message = $"无法安全拆分，已保留 {description}";
                kind = EventKind.Issue;
            }
            else if (!inventory.Eligible(stack, extended))
                message = $"受保护物品 · {description}";
            else
            {
                queue.Enqueue(work);
                var action = work.Split ? "拆分后舍弃" : stack.IsCollectable ? "舍弃收藏品" : "舍弃";
                var rule = legacy ? "2.x–6.x · " : belowCutoff ? $"7.x · 收藏价值 {stack.SpiritbondOrCollectability} < {cutoff} · " : "";
                message = $"{rule}{action} {description}";
            }
            lines.Add((message, stack, kind));
        }
        return previous.Count == 0;
    }

    internal void Cancel(string reason, EventKind kind = EventKind.Issue, string? detail = null, uint itemId = 0)
    {
        Failed = true;
        Record(reason, kind, detail, itemId);
        Finish(reason);
    }

    private void Finish(string reason)
    {
        queue.Clear();
        expected = null;
        submitted = splitResult = null;
        Status = reason;
    }

    internal void Tick(bool sessionVerified, bool dialog = false, bool pauseRequested = false,
        IReadOnlySet<uint>? currentProtection = null)
    {
        if (expected == null)
            return;
        if (currentProtection != null) protectedIds.UnionWith(currentProtection);
        var time = now();
        if (!sessionVerified || time >= deadline && (!preflightWaiting || submitted != null))
        {
            Cancel(!sessionVerified ? "无法确认本站的采集结果，已停止清理背包。请核对背包后重试。" :
                submitted is { UseMinion: true } pet
                    ? $"未能确认 {Name(pet.Stack.ItemId)} 是否已收录，已停止。请核对宠物列表和背包后重试。"
                    : "背包清理超时，已停止。请核对背包后重新开始。",
                detail: submitted is { } active ? SlotDetail(active.Stack, Status) : Status,
                itemId: submitted?.Stack.ItemId ?? 0);
            return;
        }
        if (inventory.Capture() is not { } current || current.ContentId != expected.ContentId)
        {
            Cancel("无法读取当前角色或背包，已停止清理。请核对背包后重试。");
            return;
        }

        if (dialog)
        {
            // The inventory update can arrive before the closing animation ends.
            // Do not send anything while that dialog is still on screen.
            if (submitted != null && confirmedDialog) return;
            if (pauseRequested || submitted is not { Extended: true, Split: false, Quantity: 1, Stack.IsCollectable: true } request ||
                protectedIds.Contains(request.Stack.ItemId) || !expected.Matches(current))
            {
                Cancel(pauseRequested
                    ? "暂停时仍有确认框，已停止且未操作弹窗。请手动处理。"
                    : "出现其他确认框或背包发生变化，已停止且未操作弹窗。请手动处理。");
                return;
            }
            var reply = inventory.ConfirmCollectable(expected, request.Stack, openedDialog, checkedDialog);
            switch (reply.Action)
            {
                case PromptAction.Reject:
                    Cancel($"未确认 {Name(request.Stack.ItemId)} 是否已舍弃，已停止。请手动核对背包。",
                        detail: SlotDetail(request.Stack, reply.Detail), itemId: request.Stack.ItemId);
                    break;
                case PromptAction.Check:
                    checkedDialog = reply.Id;
                    break;
                case PromptAction.Confirm:
                    confirmedDialog = true;
                    Status = $"已点击舍弃确认 · {Name(request.Stack.ItemId)}，等待背包更新";
                    Record(Status, detail: SlotDetail(request.Stack), itemId: request.Stack.ItemId);
                    break;
                case PromptAction.Wait:
                    Status = $"正在等待舍弃确认按钮可用 · {Name(request.Stack.ItemId)}";
                    break;
            }
            return;
        }
        if (submitted is { } pending)
        {
            if (expected.Matches(current))
                return;
            if (pending.UseMinion && RemovedOnly(expected, current, pending.Stack))
            {
                // The companion list and the bag may update on different frames.
                // Keep the same request pending and never discard while either is unconfirmed.
                if (inventory.MinionUnlocked(current.ContentId, pending.Stack.ItemId) != true) return;
                ++learned;
                Record($"已收录宠物 · {Name(pending.Stack.ItemId)}", EventKind.Added,
                    SlotDetail(pending.Stack), pending.Stack.ItemId);
            }
            else if (pending.UseMinion || !VerifyChange(expected, current, pending))
            {
                Cancel("背包变化与预期不符，已停止。请核对背包后重新开始。",
                    detail: SlotDetail(pending.Stack), itemId: pending.Stack.ItemId);
                return;
            }
            expected = current;
            submitted = null;
            if (queue.Count == 0 && splitResult == null)
            {
                Finish(learned == 0 ? $"已确认舍弃 {discarded} 组新增物品" :
                    $"已收录 {learned} 种宠物" + (discarded == 0 ? "" : $" · 已舍弃 {discarded} 组新增物品"));
                return;
            }
            nextAction = time + 500;
            deadline = time + 5000;
            Status = $"已确认 {discarded + learned} 组，等待背包稳定";
            return;
        }
        if (!expected.Matches(current))
        {
            // No split, discard or confirmation is outstanding. Abandon the
            // old queue, but the route may resume on a new stable snapshot.
            BagChangedBeforeSubmit = true;
            Cancel("清理前背包发生变化，已取消本站剩余清理。");
            return;
        }
        // A busy preflight never sent a request. Only an unchanged, verified
        // inventory with no dialog and no outstanding work may skip this node.
        if (time >= deadline)
        {
            SkippedBeforeSubmit = true;
            var lastWait = log[^1];
            Finish("清理前核对超时，已跳过本站剩余清理。");
            Record(Status, EventKind.Issue, $"{lastWait.Message} · {lastWait.Detail}", lastWait.ItemId);
            return;
        }
        if (time < nextAction)
            return;
        if (pauseRequested) return;

        var work = splitResult ?? queue.Peek();
        if (protectedIds.Contains(work.Stack.ItemId))
        {
            Cancel($"{Name(work.Stack.ItemId)} 在保护名单中，已停止清理。请核对保护名单后重试。",
                detail: SlotDetail(work.Stack), itemId: work.Stack.ItemId);
            return;
        }
        if (GatheredMinions.CompanionId(work.Stack.ItemId) != 0 &&
            !GatheredMinions.CanProcess(inventory.MinionUnlocked(current.ContentId, work.Stack.ItemId), work.UseMinion))
        {
            Cancel($"无法确认 {Name(work.Stack.ItemId)} 的收录状态与计划一致，已停止。请核对宠物列表后重试。",
                detail: SlotDetail(work.Stack), itemId: work.Stack.ItemId);
            return;
        }
        // Only remove work on submission. A temporary preflight failure does not reset the deadline.
        submitted = work;
        var result = inventory.TrySubmit(expected, work.Stack, work.Quantity, work.Extended, work.UseMinion);
        preflightWaiting = !result.Submitted && result.Wait;
        if (!result.Submitted)
        {
            submitted = null;
            if (!result.Wait)
            {
                Cancel($"{Name(work.Stack.ItemId)} · {result.Message}，已停止清理。请核对背包后重试。",
                    detail: SlotDetail(work.Stack, result.Detail), itemId: work.Stack.ItemId);
                return;
            }
            var wait = $"等待清理 {Name(work.Stack.ItemId)} · {result.Message}";
            var detail = SlotDetail(work.Stack, result.Detail);
            if (Status != wait || log[^1].Detail != detail)
                Record(wait, detail: detail, itemId: work.Stack.ItemId);
            Status = wait;
            nextAction = time + 200;
            return;
        }
        if (splitResult == null) queue.Dequeue();
        splitResult = null;
        openedDialog = result.OpenedDialogId;
        checkedDialog = 0;
        confirmedDialog = false;
        deadline = time + 5000;
        Status = work.UseMinion ? $"正在核对宠物收录结果 · {Name(work.Stack.ItemId)}" :
            $"正在核对{(work.Split ? "拆分" : "舍弃")}结果 · {Name(work.Stack.ItemId)} × {work.Quantity}";
        Record(Status, detail: SlotDetail(work.Stack, result.Detail), itemId: work.Stack.ItemId);
    }

    private static bool RemovedOnly(InventorySnapshot from, InventorySnapshot to, InventoryStack source) =>
        from.Stacks.Count == to.Stacks.Count + 1 && from.Stacks.Where(s => s != source).SequenceEqual(to.Stacks);

    private bool VerifyChange(InventorySnapshot from, InventorySnapshot to, Work pending)
    {
        var source = pending.Stack;
        if (!pending.Split)
        {
            if (!RemovedOnly(from, to, source))
                return false;
            discarded++;
            TotalDiscarded += pending.Quantity;
            Record($"已确认舍弃 {Name(source.ItemId)} × {pending.Quantity}",
                detail: SlotDetail(source), itemId: source.ItemId);
            return true;
        }

        // The game chooses the split destination. Require precisely one new slot and the
        // exact original remainder. Never send a discard against the merged source slot.
        if (to.Stacks.Count != from.Stacks.Count + 1)
            return false;
        var added = to.Stacks.Where(s => !from.Stacks.Any(o => o.Bag == s.Bag && o.Slot == s.Slot)).ToArray();
        if (added.Length != 1 ||
            added[0] != (source with { Bag = added[0].Bag, Slot = added[0].Slot, Quantity = pending.Quantity }))
            return false;
        var remainder = source with { Quantity = source.Quantity - pending.Quantity };
        if (!from.Stacks.Select(s => s == source ? remainder : s).SequenceEqual(to.Stacks.Where(s => s != added[0])))
            return false;
        splitResult = pending with { Stack = added[0] };
        return true;
    }
}
