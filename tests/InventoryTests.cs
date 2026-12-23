using Dalamud.Game.ClientState.Conditions;
using GatheringLogHelper.Core;
using GatheringLogHelper.Services;
using TradeState = FFXIVClientStructs.FFXIV.Client.Game.TradeState;
using InventoryItem = FFXIVClientStructs.FFXIV.Client.Game.InventoryItem;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GatheringLogHelper.Tests;

internal static class InventoryTests
{
    private sealed class FakeInventory : IInventoryAccess
    {
        internal InventorySnapshot? State;
        internal readonly List<(InventoryStack Stack, int Quantity)> Requests = [];
        internal readonly List<InventoryStack> Uses = [];
        internal readonly Dictionary<uint, bool?> Minions = [];
        public InventorySnapshot? Capture() => State;
        public bool? MinionUnlocked(ulong contentId, uint itemId) =>
            State?.ContentId == contentId ? Minions.GetValueOrDefault(itemId) : null;
        public bool Eligible(InventoryStack s, bool full) =>
            s.ItemId != 99 && (s.IsPlain || (full && s.IsCollectable));
        internal InventorySubmission Outcome = InventorySubmission.Sent(0);
        internal DiscardPromptResult Answer = new(PromptAction.Confirm, 33);
        internal readonly List<(InventoryStack Target, ushort Opened, ushort Checked)> Prompts = [];
        public DiscardPromptResult ConfirmCollectable(InventorySnapshot expected, InventoryStack target,
            ushort openedDialogId, ushort checkedDialogId)
        {
            Check(State != null && expected.Matches(State) && expected.Stacks.Contains(target), "stale dialog");
            Prompts.Add((target, openedDialogId, checkedDialogId));
            return Answer;
        }
        public InventorySubmission TrySubmit(InventorySnapshot expected, InventoryStack stack, int quantity, bool full,
            bool useMinion = false)
        {
            Check(State != null && expected.Matches(State), "stale request");
            Check(expected.Stacks.Contains(stack) && Eligible(stack, full), "invalid target");
            if (useMinion)
            {
                Check(stack.ItemId is 6199 or 6209 && stack.IsPlain && stack.Quantity == 1 && quantity == 1,
                    "only a single plain minion may be used");
                if (Outcome.Submitted) Uses.Add(stack);
            }
            else if (Outcome.Submitted) Requests.Add((stack, quantity));
            return Outcome;
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Inventory: {message}");
    }

    internal static void Run()
    {
        static InventorySnapshot Bags(params InventoryStack[] stacks) => new(1, stacks);
        var a = new InventoryStack(0, 0, 11, 2, 0);
        var b = new InventoryStack(0, 1, 12, 1, 8) { SpiritbondOrCollectability = 800 };
        var c = new InventoryStack(0, 2, 13, 1, 1);
        var d = new InventoryStack(0, 3, 99, 1, 0);
        var receipt = new Dictionary<uint, int> { [11] = 2 };
        var all = new Dictionary<uint, int> { [11] = 2, [12] = 1, [13] = 1, [99] = 1 };
        var stock = a with { Quantity = 47 };
        var merged = a with { Quantity = 49 };
        var fresh = a with { Bag = 1, Slot = 4 };
        Check(Bags(stock, fresh).Total(11) == 49 && Bags(stock, fresh).FreeSlots == 138, "totals");

        long time = 0;
        var inv = new FakeInventory();
        var service = new DiscardService(inv, () => time);
        void Step(InventorySnapshot? state, int elapsed = 600, bool verified = true)
        {
            inv.State = state;
            time += elapsed;
            service.Tick(verified);
        }
        void Skip(InventorySnapshot before, InventorySnapshot after, DiscardMode mode, string scenario)
        {
            service.Begin(before, after, receipt, mode);
            Step(after);
            Check(!service.Busy && inv.Requests.Count == 0, scenario);
        }

        Skip(Bags(), Bags(a), DiscardMode.Off, "disabled");
        Skip(Bags(stock), Bags(merged), DiscardMode.Preview, "preview");
        Check(!service.Failed && service.Preview.Count == 1, "preview generated");
        Skip(Bags(stock), Bags(merged), DiscardMode.Safe, "safe merged stock");
        Skip(Bags(stock), Bags(stock, fresh), DiscardMode.Safe, "safe pre-existing item");
        Skip(Bags(), Bags(a with { Quantity = 3 }), DiscardMode.Full, "wrong receipt quantity");
        Check(service.Failed, "invalid quantity marks failure");
        Skip(Bags(), Bags(a) with { ContentId = 2 }, DiscardMode.Full, "character swap");
        Skip(Bags(), Bags(a, b), DiscardMode.Full, "unlisted increase");
        Skip(Bags(b), Bags(a), DiscardMode.Full, "unrelated removal");
        Skip(Bags(stock), Bags(merged with { Slot = 1 }), DiscardMode.Full, "sort before planning");
        var filler = Enumerable.Range(1, 139)
            .Select(i => new InventoryStack(i / 35, i % 35, (uint)(500 + i), 1, 0)).ToArray();
        Skip(Bags([stock, .. filler]), Bags([merged, .. filler]), DiscardMode.Full, "no room to split");
        Check(!service.Failed, "safe skip resets failure");

        foreach (var changed in new InventorySnapshot?[]
                 { null, Bags(fresh), Bags(a with { Flags = 1 }), Bags(a) with { ContentId = 5 } })
        {
            service.Begin(Bags(), Bags(a), receipt, DiscardMode.Full);
            Step(changed);
            Check(service.Failed && !service.Busy && inv.Requests.Count == 0, "invalidated snapshot");
        }
        service.Begin(Bags(), Bags(a), receipt, DiscardMode.Safe);
        Step(Bags(a), verified: false);
        Check(service.Failed && !service.Busy && inv.Requests.Count == 0, "lost session");

        var mixed = Bags(a, b, c, d);
        service.Begin(Bags(), mixed, all, DiscardMode.Safe);
        Step(mixed);
        Step(Bags(b, c, d));
        Check(!service.Failed && !service.Busy && inv.Requests.SequenceEqual([(a, 2)]), "safe only plain eligible items");
        inv.Requests.Clear();
        service.Begin(Bags(), mixed, all, DiscardMode.Full);
        Step(mixed);
        Step(mixed);
        Check(inv.Requests.Count == 1, "no retry while awaiting confirmation");
        Step(Bags(b, c, d));
        Step(Bags(b, c, d));
        Step(Bags(c, d));
        Check(!service.Busy && inv.Requests.SequenceEqual([(a, 2), (b, 1)]), "full includes collectable");

        inv.Requests.Clear();
        service.Begin(Bags(stock), Bags(merged), receipt, DiscardMode.Full);
        Step(Bags(merged));
        Step(Bags(stock, fresh));
        Step(Bags(stock, fresh), 100);
        Check(inv.Requests.SequenceEqual([(merged, 2)]), "split first, then wait");
        Step(Bags(stock, fresh));
        Step(Bags(stock));
        Check(!service.Busy && inv.Requests.SequenceEqual([(merged, 2), (fresh, 2)]), "split destination only");

        inv.Requests.Clear();
        service.Begin(Bags(stock), Bags(merged), receipt, DiscardMode.Full);
        Step(Bags(merged));
        Step(Bags(stock with { Quantity = 46 }, fresh with { Quantity = 3 }));
        Step(Bags(stock, fresh));
        Check(service.Failed && !service.Busy && inv.Requests.SequenceEqual([(merged, 2)]), "unexpected split stops");
        inv.Requests.Clear();
        service.Begin(Bags(), Bags(a), receipt, DiscardMode.Safe);
        Step(Bags(a));
        Step(Bags(a), 5100);
        Check(service.Failed && !service.Busy && inv.Requests.Count == 1, "timeout without retry");
        service.Begin(Bags(), Bags(a), receipt, DiscardMode.Off);
        Check(!service.Failed && !service.Busy, "off resets failure");

        // Two new originals and one sublime variant. The old original is identical to the
        // first receipt except for its slot, so item ID and collectability alone cannot select it.
        inv.Requests.Clear();
        var old = new InventoryStack(0, 5, 37694, 1, 8) { SpiritbondOrCollectability = 1000 };
        var first = old with { Slot = 1 };
        var second = old with { Bag = 1, Slot = 9, SpiritbondOrCollectability = 850 };
        var sublime = new InventoryStack(2, 4, 37695, 1, 8) { SpiritbondOrCollectability = 1000 };
        var before = Bags(old);
        var after = Bags(first, old, second, sublime);
        var gains = new Dictionary<uint, int> { [37694] = 2, [37695] = 1 };
        service.Begin(before, after, gains, DiscardMode.Safe);
        Step(after);
        Check(!service.Busy && !service.Failed && inv.Requests.Count == 0, "safe keeps collectables without a catalog");
        service.Begin(before, after, gains, DiscardMode.Preview);
        Step(after);
        var preview = service.Preview;
        Check(!service.Busy && !service.Failed && inv.Requests.Count == 0 &&
              preview.Count == 3 && preview.All(line => !line.Contains('#') && !line.Contains("背包")) &&
              service.Log.TakeLast(3).Count(line => line.ItemId == 37694 && line.Raw.Contains("#37694")) == 2 &&
              service.Log.TakeLast(3).Count(line => line.ItemId == 37695 && line.Raw.Contains("#37695")) == 1,
              "preview lists only three new collectables, with inventory IDs only in diagnostics");
        service.Begin(before, after, gains, DiscardMode.Full);
        Check(service.Preview.SequenceEqual(preview), "full matches collectable preview");
        Step(after);
        Step(Bags(old, second, sublime));
        Step(Bags(old, second, sublime));
        Step(Bags(old, sublime));
        Step(Bags(old, sublime));
        Step(before);
        Check(!service.Busy && !service.Failed && inv.Requests.SequenceEqual([(first, 1), (second, 1), (sublime, 1)]),
            "only new collectable slots discarded and old duplicate preserved");

        inv.Requests.Clear();
        service.Begin(before, after, new Dictionary<uint, int> { [37694] = 2 }, DiscardMode.Full);
        Step(after);
        Check(service.Failed && !service.Busy && inv.Requests.Count == 0, "unproven sublime cancels entire batch");
        var unrelated = Bags(first, old, second, sublime, a with { Bag = 3 });
        service.Begin(before, unrelated, gains, DiscardMode.Full);
        Step(unrelated);
        Check(service.Failed && !service.Busy && inv.Requests.Count == 0, "unrelated inventory gain cancels batch");
        service.Begin(before, after, gains, DiscardMode.Full);
        Step(after);
        Step(Bags(first, second, sublime));
        Check(service.Failed && !service.Busy && inv.Requests.SequenceEqual([(first, 1)]),
            "wrong duplicate disappeared, stop before next request");

        inv.Requests.Clear();
        var protectedIds = new HashSet<uint> { 37694, 37695, 11 };
        service.StartRun(protectedIds);
        protectedIds.Clear();
        service.Begin(before, after, gains, DiscardMode.Full);
        Step(after);
        Check(!service.Busy && !service.Failed && service.TotalProtected == 3 && service.TotalDiscarded == 0 &&
              inv.Requests.Count == 0 && service.Log.Count == 3 &&
              service.Log.All(line => line.Kind == EventKind.Normal && line.ItemId > 0 && line.Detail?.Contains("背包") == true),
              "protected IDs frozen for the whole run");
        service.Begin(Bags(stock), Bags(merged), receipt, DiscardMode.Full);
        Step(Bags(merged));
        Check(!service.Busy && service.TotalProtected == 5 && inv.Requests.Count == 0, "protected stacks are never split");
        service.StartRun([37694]);
        Check(service.TotalProtected == 0 && service.Log.Count == 0 && service.Preview.Count == 0, "reset character data");
        service.Begin(before, after, gains, DiscardMode.Full);
        Step(after);
        Check(service.HasPending && service.TotalDiscarded == 0 && inv.Requests.SequenceEqual([(sublime, 1)]),
            "partial protection with no premature credit");
        Step(Bags(first, old, second));
        Check(!service.Busy && !service.Failed && !service.HasPending && service.TotalDiscarded == 1 &&
              service.TotalProtected == 2, "count only the confirmed unprotected variant");
        service.StartRun([]);
        Check(service.TotalDiscarded == 0 && service.TotalProtected == 0, "clear both counters");
        inv.Requests.Clear();
        var tea = new InventoryStack(0, 1, 19916, 1, 0);
        var sand = new InventoryStack(0, 2, 5218, 1, 8) { SpiritbondOrCollectability = 250 };
        var stone = sand with { Slot = 3, ItemId = 12967, RawItemId = 12967 };
        var teaAndStones = Bags(tea, sand, stone);
        var harvest = new Dictionary<uint, int> { [19916] = 1, [5218] = 1, [12967] = 1 };
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Check(service.TotalProtected == 2 && service.Log.Count(x => x.Message.Contains("谨慎模式保留收藏品")) == 2,
            "safe explains actual collectibles");
        inv.Outcome = InventorySubmission.Busy("背包仍有待处理操作");
        Step(teaAndStones);
        Step(teaAndStones);
        Check(service.Busy && !service.HasPending && inv.Requests.Count == 0, "busy before submission");
        inv.Outcome = InventorySubmission.Sent(0);
        Step(teaAndStones);
        Step(teaAndStones);
        Check(service.HasPending && inv.Requests.SequenceEqual([(tea,1)]), "only one native invocation");
        Step(Bags(sand,stone));
        Check(!service.Busy && service.TotalDiscarded == 1 && !service.Failed, "only normal tea removed");
        inv.Requests.Clear();
        inv.Outcome = InventorySubmission.Busy("角色暂时无法操作背包", "角色状态 Occupied");
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        Step(teaAndStones, 4500);
        Check(!service.Failed && service.SkippedBeforeSubmit && !service.Status.Contains("Occupied") &&
              service.Log[^1].Kind == EventKind.Issue && service.Log[^1].Detail?.Contains("Occupied") == true &&
              !service.Busy && inv.Requests.Count == 0, "only skip unsent work on a bounded preflight timeout");
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        Step(teaAndStones, 4500, verified:false);
        Check(!service.SkippedBeforeSubmit && service.Failed && inv.Requests.Count == 0, "lost session is never a soft timeout");
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        time += 4500;
        service.Tick(true,dialog:true);
        Check(!service.SkippedBeforeSubmit && service.Failed && inv.Requests.Count == 0 && inv.Prompts.Count == 0,
            "a new dialog blocks preflight timeout recovery");
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        inv.Outcome = InventorySubmission.Sent(0);
        Step(Bags(tea));
        Check(service.Failed && service.BagChangedBeforeSubmit && !service.Busy && inv.Requests.Count == 0,
            "pre-submit inventory change abandons the queue without a pending action");
        inv.Outcome = InventorySubmission.Reject("交易状态不允许清理", "交易状态 0/0");
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        Check(service.Failed && !service.BagChangedBeforeSubmit && service.Status.Contains("交易状态") &&
            !service.Status.Contains("0/0") && service.Log[^1].Detail?.Contains("0/0") == true &&
            service.Log[^1].Kind == EventKind.Issue && service.Log[^1].ItemId == tea.ItemId &&
            inv.Requests.Count == 0, "trade is a hard stop");
        inv.Outcome = InventorySubmission.Busy("正在核对交易状态");
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        inv.Outcome = InventorySubmission.Sent(0);
        Step(teaAndStones);
        Step(teaAndStones,5100);
        Check(service.Failed && !service.SkippedBeforeSubmit && inv.Requests.Count == 1 &&
            service.Log[^1].Kind == EventKind.Issue && service.Status == "背包清理超时，已停止。请核对背包后重新开始。",
            "preflight wait cannot downgrade a subsequent unconfirmed request");
        inv.Requests.Clear();
        inv.Outcome = InventorySubmission.Sent(0);
        service.Begin(Bags(), teaAndStones, harvest, DiscardMode.Safe);
        Step(teaAndStones);
        Step(Bags(tea, sand));
        Check(service.Failed && !service.BagChangedBeforeSubmit && inv.Requests.Count == 1,
            "unrelated removal after submission is a hard stop");

        var oldSite = new GatheringNode(410, 42, GatheringJob.Miner, 0, 60, 398, "阿巴拉提亚云海", "测试点",
            NodeKind.Timed, [], 1);
        var newSite = oldSite with { Expansion = 5 };
        var sandEntry = new GatheringEntry(5218, 1, "雷砂砾", 60, false, true, false, [oldSite]);
        var stoneEntry = sandEntry with { ItemId = 12967, Name = "强雷性岩" };
        var teaEntry = sandEntry with { ItemId = 19916, Name = "风茶叶", Collectable = false };
        var priorSand = sand with { Slot = 0 };
        var prior = Bags(priorSand);
        var minerals = Bags(priorSand, sand, stone);
        var added = new Dictionary<uint,int> { [5218] = 1, [12967] = 1 };
        inv.Outcome = InventorySubmission.Sent(0) with { OpenedDialogId = 33 };
        void StartMinerals()
        {
            inv.Requests.Clear();
            inv.Prompts.Clear();
            service.StartRun([], [sandEntry,stoneEntry]);
            service.Begin(prior, minerals, added, DiscardMode.Safe);
            Step(minerals);
        }
        StartMinerals();
        Check(service.TotalProtected == 0 && inv.Requests.SequenceEqual([(sand, 1)]) &&
            service.Log.Any(l => l.Message.Contains("雷砂砾") && l.Message.Contains("2.x–6.x") && l.ItemId == 5218),
            "only newly gathered old-era sand targeted");
        inv.Answer = new(PromptAction.Check, 33);
        service.Tick(true, dialog:true);
        inv.Answer = new(PromptAction.Confirm, 33);
        service.Tick(true, dialog:true);
        service.Tick(true, dialog:true);
        inv.State = Bags(priorSand,stone);
        service.Tick(true, dialog:true);
        Check(service.TotalDiscarded==0 && inv.Prompts.Count==2 && inv.Prompts[0]==(sand,33,0) &&
            inv.Prompts[1]==(sand,33,33), "a delayed popup cannot receive a second yes or grant credit");
        Step(Bags(priorSand,stone));
        Step(Bags(priorSand,stone));
        service.Tick(true, dialog:true);
        Step(prior);
        Check(!service.Failed && !service.Busy && service.TotalDiscarded==2 && inv.Prompts.Last()==(stone,33,0) &&
            inv.Requests.SequenceEqual([(sand,1),(stone,1)]), "next collectible has independent confirmation, old duplicate remains");
        StartMinerals();
        service.Tick(true,dialog:true,pauseRequested:true);
        Check(service.Failed && inv.Prompts.Count==0, "pause must never click yes");
        StartMinerals();
        inv.State = Bags(priorSand, sand with {Slot=4}, stone);
        service.Tick(true,dialog:true);
        Check(service.Failed && inv.Prompts.Count==0,"no confirmation after bag changed");
        StartMinerals();
        service.Tick(false,dialog:true);
        Check(service.Failed && inv.Prompts.Count==0, "lost session cannot confirm");
        StartMinerals();
        inv.Answer = DiscardPromptResult.Reject("无关弹窗");
        service.Tick(true,dialog:true);
        Step(minerals);
        Check(service.Failed && !service.Status.Contains("无关弹窗") && inv.Requests.Count==1 &&
            service.Log[^1].Kind == EventKind.Issue && service.Log[^1].Detail?.Contains("无关弹窗") == true &&
            service.TotalDiscarded==0, "unrecognized prompt aborts, no next operation");
        inv.Prompts.Clear();
        inv.Requests.Clear();
        service.StartRun([5218], [sandEntry, stoneEntry with { Nodes=[newSite] }]);
        var perfect = Bags(priorSand, sand, stone with { SpiritbondOrCollectability = 1000 });
        service.Begin(prior, perfect, added, DiscardMode.Safe);
        Step(perfect);
        Check(!service.Busy && service.TotalProtected==2 && inv.Requests.Count==0, "manual protection and perfect current collectibles");
        service.StartRun([], [sandEntry with { Nodes=[oldSite,newSite] }, stoneEntry with { Nodes=[] }]);
        service.Begin(prior, minerals, added, DiscardMode.Safe);
        Step(minerals);
        Check(!service.Busy && service.TotalProtected==2 && inv.Requests.Count==0,"ambiguous and missing sources");
        service.StartRun([], [sandEntry,stoneEntry]);
        service.Begin(prior, minerals, added, DiscardMode.Preview);
        Step(minerals);
        Check(!service.Busy && inv.Requests.Count==0, "legacy preview stays dry");

        var teaStock = tea with { Quantity=23 };
        var teaMore = tea with { Quantity=24 };
        var teaNew = tea with { Slot=5 };
        var oneTea = new Dictionary<uint,int> { [tea.ItemId]=1 };
        service.StartRun([], [teaEntry with { Nodes=[newSite] }]);
        service.Begin(Bags(teaStock),Bags(teaMore),oneTea,DiscardMode.Safe);
        Step(Bags(teaMore));
        Check(!service.Busy && inv.Requests.Count==0,"current merged stock remains protected");
        service.StartRun([], [teaEntry]);
        service.Begin(Bags(teaStock),Bags(teaMore),oneTea,DiscardMode.Safe);
        Step(Bags(teaMore));
        Step(Bags(teaStock,teaNew));
        Step(Bags(teaStock,teaNew));
        Step(Bags(teaStock));
        Check(!service.Busy && !service.Failed && inv.Requests.SequenceEqual([(teaMore,1),(teaNew,1)]),
            "legacy merged material split then discard only fresh increment");
        service.Begin(Bags(),Bags(tea),oneTea,DiscardMode.Safe);
        Step(Bags(tea));
        service.Tick(true,dialog:true);
        Check(service.Failed && inv.Prompts.Count==0, "do not confirm ordinary or split dialogs");
        TestDawntrailCollectables();
        TestSinglePointCleanup();
        TestDeferredCleanup();
        TestMinions(6199, 59, "矿爬虫虫");
        TestMinions(6209, 195, "小小蔓德拉");
        Console.WriteLine("PASS: both gathering minions, unlock checks, exact new slots, extra copies and no retries.");
        TestPrompt(sand);
        TestTradeCheck();
        TestTradePanel();
        TestRainAccessory();
    }

    private static void TestSinglePointCleanup()
    {
        var node = new GatheringNode(1, 1, GatheringJob.Botanist, 0, 5, 398, "区", "站", NodeKind.Regular, []);
        var item = new GatheringEntry(101, 51, "测试素材", 5, false, false, true, [node]);
        var route = new Route(node, item, [item], int.MaxValue, 0) { RegisteredTest = true };
        var original = new InventoryStack(0, 2, 101, 6, 0);
        var merged = original with { Quantity = 8 };
        var added = original with { Slot = 3, Quantity = 2 };
        var before = new InventorySnapshot(7, [original]);
        var after = before with { Stacks = [merged] };
        var split = before with { Stacks = [original, added] };
        var visit = new Visit(route, node.PointId, before, 1);
        var frame = new Frame(4, 4, [new Slot(101, false, false, false, 100)], false, false);
        var hit = new Pending(new(Step.Gather, item.ItemId), frame, before, 100, 2);
        visit.Pending = hit;
        visit.Planner.Sent(hit.Action);
        visit.Observe(after, _ => true);
        Check(hit.Complete(frame with { Integrity = 3 }, visit, 800) && visit.AllVerified(_ => true),
            "registered test verified through inventory and durability");
        visit.Pending = null;
        var inv = new FakeInventory();
        long now = 0;
        var cleanup = new DiscardService(inv, () => now);
        void Tick(InventorySnapshot bags)
        {
            inv.State = bags;
            now += 600;
            cleanup.Tick(visit.AllVerified(_ => true));
        }
        cleanup.StartRun([item.ItemId], [item], protectMinions: true);
        cleanup.Begin(before, after, visit.Receipts, DiscardMode.Full);
        Check(!cleanup.Busy && cleanup.TotalProtected == 2, "protection applies to one-off cleanup");
        cleanup.StartRun([], [item], protectMinions: true);
        cleanup.Begin(before, after, visit.Receipts, visit.CleanupMode(DiscardMode.Full, false));
        Tick(after);
        Tick(split);
        Tick(split);
        Tick(before);
        Check(!cleanup.Failed && !cleanup.Busy && cleanup.TotalDiscarded == 2 && visit.Done.Count == 0 &&
            inv.Requests.SequenceEqual([(merged, 2), (added, 2)]) && before.Matches(inv.State!),
            "test splits only the gain, preserving all six original units");
        Console.WriteLine("PASS: single-point cleanup protects listed items, splits verified gains and preserves stock.");
    }

    private static void TestDeferredCleanup()
    {
        var site = new GatheringNode(1, 1, GatheringJob.Miner, 0, 5, 398, "区", "站", NodeKind.Regular, []);
        var ore = new GatheringEntry(101, 51, "铜矿", 5, false, false, true, [site]);
        var sand = ore with { ItemId = 102, Name = "河沙" };
        var stock = new InventoryStack(0, 0, ore.ItemId, 8, 0);
        var first = stock with { Quantity = 10 };
        var last = stock with { Quantity = 13 };
        var extra = new InventoryStack(0, 1, sand.ItemId, 1, 0);
        var split = stock with { Slot = 2, Quantity = 5 };
        var before = new InventorySnapshot(7, [stock]);
        var one = before with { Stacks = [first, extra] };
        var both = before with { Stacks = [last, extra] };
        var receipts = new Dictionary<uint, int> { [ore.ItemId] = 2, [sand.ItemId] = 1 };
        var none = new HashSet<uint>();
        var protectOre = new HashSet<uint> { ore.ItemId };
        var inv = new FakeInventory();
        long now = 0;
        var service = new DiscardService(inv, () => now);
        void Tick(InventorySnapshot state)
        {
            inv.State = state;
            now += 600;
            service.Tick(true);
        }
        void Collect(bool defer = true)
        {
            service.StartRun([sand.ItemId], [ore, sand]);
            service.Begin(before, one, receipts, DiscardMode.Preview, defer: defer);
            service.Begin(one, both, new Dictionary<uint, int> { [ore.ItemId] = 3 }, DiscardMode.Preview, defer: defer);
            Tick(both);
        }

        Collect(defer: false);
        Check(service.Review(none).Lines.Count == 0, "ordinary and test previews cannot be executed");
        Collect();
        Check(service.Review(protectOre).Lines.Count == 0, "review applies new protections as well as original ones");
        Collect();
        var review = service.Review(none);
        Check(review.Quantity == 5 && review.Lines.Count == 1 && review.Lines[0].Contains(ore.Name),
            "review combines two gains in one slot and omits protected items");
        Check(!service.BeginReviewed(review, protectOre) && !service.Busy, "protection added after review cancels cleanup");
        foreach (var changed in new[] { both with { ContentId = 8 }, both with { Stacks = [last] } })
        {
            Collect();
            review = service.Review(none);
            inv.State = changed;
            Check(!service.BeginReviewed(review, none) && !service.Busy, "confirmation requires the reviewed character and bags");
        }
        Collect();
        review = service.Review(none);
        inv.State = both with { Stacks = [extra] };
        Check(!service.BeginReviewed(review, none), "missing target invalidates confirmation");
        inv.State = both;
        Check(service.Review(none).Quantity == 0, "an identical replacement must not inherit a missing target's gains");
        Collect();
        review = service.Review(none);
        Check(service.BeginReviewed(review, none), "accept reviewed items before a later protection change");
        now += 600;
        service.Tick(true, currentProtection: protectOre);
        Check(!service.Busy && service.Failed && inv.Requests.Count == 0, "recheck protection before dispatch");
        Collect();
        inv.State = both with { Stacks = [last] };
        Check(service.Review(none).Quantity == 5, "unrelated bag changes before preview preserve verified gains");
        inv.State = both with { Stacks = [extra, last with { Slot = 3 }] };
        Check(service.Review(none).Lines.Count == 0, "reopening never follows a moved stack");
        Collect();
        review = service.Review(none);
        Collect();
        Check(!service.BeginReviewed(review, none), "an identical new run cannot inherit a confirmation");
        review = service.Review(none);
        service.Review(none);
        Check(!service.BeginReviewed(review, none), "reopening replaces the previous confirmation");
        review = service.Review(none);
        Tick(both);
        Check(!service.Busy && inv.Requests.Count == 0, "preview and all rejected confirmations remain read only");
        Check(service.BeginReviewed(review, none) && service.Busy, "confirmation starts the reviewed batch");
        Tick(both);
        Tick(before with { Stacks = [stock, extra, split] });
        Tick(before with { Stacks = [stock, extra, split] });
        Tick(before with { Stacks = [stock, extra] });
        Check(!service.Busy && !service.Failed && service.TotalDiscarded == 5 &&
            inv.Requests.SequenceEqual([(last, 5), (split, 5)]), "split and remove only both verified gains");
        inv.State = both;
        Check(!service.BeginReviewed(review, none) && service.Review(none).Lines.Count == 0,
            "a completed plan cannot be replayed even when the stack looks identical");

        inv.Requests.Clear();
        service.StartRun([], [ore, sand]);
        var partial = before with { Stacks = [first] };
        service.Begin(before, partial, new Dictionary<uint, int> { [ore.ItemId] = 2 }, DiscardMode.Preview, defer: true);
        var filler = Enumerable.Range(2, 138).Select(i =>
            new InventoryStack(i / 35, i % 35, (uint)(500 + i), 1, 0)).ToArray();
        var almostFull = before with { Stacks = [first, .. filler] };
        var full = before with { Stacks = [first, extra, .. filler] };
        service.Begin(almostFull, full, new Dictionary<uint, int> { [sand.ItemId] = 1 }, DiscardMode.Preview, defer: true);
        inv.State = full;
        var blocked = service.Review(new HashSet<uint> { sand.ItemId });
        Check(blocked.Quantity == 0 && blocked.Notice != null, "warn when a split has no free slot");
        review = service.Review(none);
        Check(review.Quantity == 3 && review.Lines[0].Contains(sand.Name) && service.BeginReviewed(review, none),
            "full bags require a whole verified stack before splitting");
        Tick(full);
        Tick(almostFull);
        Tick(almostFull);
        Check(inv.Requests.SequenceEqual([(extra, 1), (first, 2)]), "free a slot first and split only the verified increment");
        service.Cancel("停止清理");
        Tick(one);
        Check(!service.Busy && inv.Requests.Count == 2, "stopping does not dispatch another request");
        Console.WriteLine("PASS: deferred cleanup, reviewed quantities, current protections and one-time confirmation.");
    }

    private static void TestMinions(uint itemId, uint logId, string name)
    {
        var site = new GatheringNode(1, 1, itemId == 6199 ? GatheringJob.Miner : GatheringJob.Botanist,
            0, 50, 1, "测试区域", "测试点", NodeKind.Regular, [], 0);
        var entry = new GatheringEntry(itemId, logId, name, 50, false, false, false, [site]);
        var old = new InventoryStack(0, 0, itemId, 1, 0);
        var first = old with { Bag = 2, Slot = 17 };
        var second = old with { Bag = 3, Slot = 34 };
        var before = new InventorySnapshot(27, [old]);
        var one = new InventorySnapshot(27, [old, first]);
        var both = new InventorySnapshot(27, [old, first, second]);
        var remaining = new InventorySnapshot(27, [old, second]);
        var inv = new FakeInventory();
        long now = 0;
        var service = new DiscardService(inv, () => now);

        void Begin(bool? unlocked, DiscardMode mode = DiscardMode.Safe, bool protect = false, bool two = false)
        {
            inv = new FakeInventory { State = two ? both : one };
            inv.Minions[itemId] = unlocked;
            service = new DiscardService(inv, () => now);
            service.StartRun(protect ? [itemId] : [], [entry]);
            service.Begin(before, inv.State, new Dictionary<uint, int> { [itemId] = two ? 2 : 1 }, mode);
        }
        void Tick(InventorySnapshot state, int elapsed = 600)
        {
            inv.State = state;
            now += elapsed;
            service.Tick(true);
        }
        bool NoActions() => inv.Uses.Count == 0 && inv.Requests.Count == 0 && inv.Prompts.Count == 0;

        foreach (var unlocked in new[] { false, true })
        {
            inv = new FakeInventory { State = one };
            inv.Minions[itemId] = unlocked;
            service = new DiscardService(inv, () => now);
            service.StartRun([], [entry], protectMinions: true);
            service.Begin(before, one, new Dictionary<uint, int> { [itemId] = 1 }, DiscardMode.Full);
            Tick(one);
            Check(!service.Busy && service.TotalProtected == 1 && NoActions(), "test never learns or discards a pet");
            foreach (var mode in new[] { DiscardMode.Off, DiscardMode.Preview })
            {
                Begin(unlocked, mode);
                Tick(one);
                Check(!service.Busy && !service.Failed && NoActions(), "disabled and preview never use or discard pets");
            }
            foreach (var mode in new[] { DiscardMode.Safe, DiscardMode.Full })
            {
                Begin(unlocked, mode, protect: true);
                Tick(one);
                Check(!service.Busy && service.TotalProtected == 1 && NoActions(), "protection overrides pet processing");
            }
            foreach (bool? changed in new bool?[] { !unlocked, null })
            {
                Begin(unlocked);
                inv.Minions[itemId] = changed;
                Tick(one);
                Tick(one);
                Check(NoActions(), "an altered or unknown unlock state must block a planned use or discard");
            }
        }

        foreach (var mode in new[] { DiscardMode.Safe, DiscardMode.Full })
        {
            Begin(null, mode);
            Tick(one);
            Check(!service.Busy && service.TotalProtected == 1 && NoActions(), "unknown pet status is protected");

            Begin(true, mode);
            Tick(one);
            Tick(one);
            Check(service.HasPending && inv.Uses.Count == 0 && inv.Requests.SequenceEqual([(first, 1)]) &&
                service.TotalDiscarded == 0, "only the new copy of an unlocked pet is targeted, exactly once");
            Tick(before);
            Check(!service.Busy && !service.Failed && service.TotalDiscarded == 1, "confirmed pet discard counted once");

            Begin(false, mode);
            Tick(one);
            inv.Minions[itemId] = true;
            Tick(one);
            Check(service.HasPending && inv.Uses.SequenceEqual([first]) && inv.Requests.Count == 0,
                "unlock before the bag changes does not confirm use");
            Tick(before);
            Check(!service.Busy && !service.Failed && service.TotalDiscarded == 0,
                "a learned minion is not a discarded item");
            Check(service.Log[^1].Kind == EventKind.Added && service.Log[^1].ItemId == itemId &&
                !service.Log[^1].Message.Contains('#'), "confirmed unlock is a gain with a separate item ID");

            Begin(false, mode, two: true);
            Tick(both);
            Tick(both);
            Tick(remaining);
            Tick(remaining);
            Check(service.HasPending && inv.Uses.SequenceEqual([first]) && inv.Requests.Count == 0,
                "loss of the targeted slot alone cannot authorize the next discard");
            inv.Minions[itemId] = true;
            Tick(remaining);
            Tick(remaining);
            Tick(remaining);
            Check(inv.Uses.SequenceEqual([first]) && inv.Requests.SequenceEqual([(second, 1)]) &&
                service.TotalDiscarded == 0, "use one pet, then discard only the extra new copy");
            Tick(before);
            Check(!service.Busy && !service.Failed && service.TotalDiscarded == 1, "old pet stays untouched");
        }

        Begin(false, two: true);
        // Even a false native return is a dispatched request, never a retryable preflight wait.
        inv.Outcome = new InventorySubmission(true, false, "", $"UseAction({itemId}) = False");
        Tick(both);
        Tick(both);
        Tick(remaining);
        Tick(remaining, 15000);
        Check(service.Failed && !service.Busy && inv.Uses.SequenceEqual([first]) &&
            inv.Requests.Count == 0 && service.TotalDiscarded == 0, "missing unlock times out without retry or fallback");

        Begin(false);
        Tick(one);
        inv.Minions[itemId] = true;
        Tick(new InventorySnapshot(27, [first]));
        Check(service.Failed && service.TotalDiscarded == 0 && inv.Requests.Count == 0,
            "losing the old duplicate instead of the targeted slot invalidates pet use");

        Begin(false);
        Tick(one);
        service.Tick(true, dialog: true);
        Check(service.Failed && inv.Prompts.Count == 0, "pet use cannot confirm a discard dialog");

        Begin(false);
        now += 600;
        service.Tick(true, pauseRequested: true);
        Check(NoActions(), "pausing before submission never uses a pet");

        Begin(false, two: true);
        Tick(both);
        inv.Minions[itemId] = true;
        Tick(remaining);
        inv.Minions[itemId] = null;
        Tick(remaining);
        Check(inv.Uses.SequenceEqual([first]) && inv.Requests.Count == 0,
            "do not discard an extra copy if the previously confirmed unlock can no longer be read");

        Begin(false, DiscardMode.Off);
        var receipt = new Dictionary<uint, int> { [itemId] = 1 };
        var none = new HashSet<uint>();
        service.Begin(before, one, receipt, DiscardMode.Preview, defer: true);
        inv.State = both;
        service.Begin(one, both, receipt, DiscardMode.Preview, defer: true);
        var review = service.Review(none);
        Check(NoActions() && review.Lines.Count == 2 && service.BeginReviewed(review, none),
            "minions from two visits need explicit confirmation");
        Tick(both);
        Tick(remaining);
        Check(inv.Uses.SequenceEqual([first]) && inv.Requests.Count == 0, "wait for the learned minion before discarding");
        inv.Minions[itemId] = true;
        Tick(remaining);
        Tick(remaining);
        Tick(before);
        Check(!service.Busy && !service.Failed && inv.Uses.SequenceEqual([first]) && inv.Requests.SequenceEqual([(second, 1)]),
            "deferred cleanup uses one minion across visits and discards only the new duplicate");
    }

    private static void TestDawntrailCollectables()
    {
        // CN 7.x: this catalog item is collectible but also allows normal stacks.
        var site = new GatheringNode(34749, 974, GatheringJob.Miner, 0, 95, 1187, "奥阔帕恰山", "恰巴梅奇平原",
            NodeKind.Regular, [], 5);
        var entry = new GatheringEntry(44850, 797, "新列车用润滑油", 91, false, true, false, [site])
            { ThirdTier = 600 };
        var old = new InventoryStack(0, 0, entry.ItemId, 1, (byte)InventoryItem.ItemFlags.Collectable)
            { SpiritbondOrCollectability = 599 };
        var first = old with { Slot = 1, SpiritbondOrCollectability = 1 };
        var second = old with { Slot = 2 };
        var threshold = old with { Slot = 3, SpiritbondOrCollectability = 600 };
        var high = old with { Slot = 4, SpiritbondOrCollectability = 999 };
        var perfect = old with { Slot = 5, SpiritbondOrCollectability = 1000 };
        var before = new InventorySnapshot(1, [old]);
        var after = new InventorySnapshot(1, [old, first, second, threshold, high, perfect]);
        var gains = new Dictionary<uint, int> { [entry.ItemId] = 5 };
        var inv = new FakeInventory { Outcome = InventorySubmission.Sent(0) with { OpenedDialogId = 33 } };
        long now = 0;
        var service = new DiscardService(inv, () => now);
        void Tick(InventorySnapshot state)
        {
            inv.State = state;
            now += 600;
            service.Tick(true);
        }

        service.StartRun([], [entry]);
        service.Begin(before, after, gains, DiscardMode.Safe);
        Tick(after);
        service.Tick(true, dialog: true);
        var remaining = new InventorySnapshot(1, [old, second, threshold, high, perfect]);
        Tick(remaining);
        Tick(remaining);
        service.Tick(true, dialog: true);
        Tick(new(1, [old, threshold, high, perfect]));
        Check(!service.Busy && !service.Failed && service.TotalDiscarded == 2 && service.TotalProtected == 3 &&
              inv.Requests.SequenceEqual([(first, 1), (second, 1)]) &&
              inv.Prompts.Select(p => p.Target).SequenceEqual([first, second]),
            "7.x discards only new 1 and 599, keeping old 599 and new 600, 999 and 1000");

        inv.Requests.Clear();
        inv.Prompts.Clear();
        service.Begin(before, after, new Dictionary<uint, int> { [entry.ItemId] = 4 }, DiscardMode.Safe);
        Tick(after);
        Check(service.Failed && !service.Busy && inv.Requests.Count == 0, "7.x rejects incomplete receipts");

        // Even a different score still below the cutoff invalidates this exact slot.
        foreach (ushort score in new ushort[] { 2, 600, 1000 })
        {
            var changed = new InventorySnapshot(1,
                [old, first with { SpiritbondOrCollectability = score }, second, threshold, high, perfect]);
            service.StartRun([], [entry]);
            service.Begin(before, after, gains, DiscardMode.Safe);
            Tick(changed);
            Check(service.Failed && service.BagChangedBeforeSubmit && !service.Busy && inv.Requests.Count == 0,
                $"7.x refuses a changed score before submission: {score}");
            service.StartRun([], [entry]);
            service.Begin(before, after, gains, DiscardMode.Safe);
            Tick(after);
            inv.State = changed;
            service.Tick(true, dialog: true);
            Check(service.Failed && !service.Busy && service.TotalDiscarded == 0 &&
                  inv.Requests.SequenceEqual([(first, 1)]) && inv.Prompts.Count == 0,
                $"7.x cannot confirm a changed score after submission: {score}");
            inv.Requests.Clear();
        }

        void CheckSlot(InventoryStack stack, GatheringEntry[] catalog, bool discard = false, bool protect = false)
        {
            var state = new InventorySnapshot(1, [stack]);
            service.StartRun(protect ? [stack.ItemId] : [], catalog);
            service.Begin(new(1, []), state, new Dictionary<uint, int> { [stack.ItemId] = stack.Quantity }, DiscardMode.Safe);
            Tick(state);
            if (discard)
            {
                service.Tick(true, dialog: true);
                Tick(new(1, []));
                Check(!service.Failed && !service.Busy && service.TotalDiscarded == 1 && service.TotalProtected == 0 &&
                      inv.Requests.SequenceEqual([(stack, 1)]) && inv.Prompts.Single().Target == stack,
                    $"7.x eligible new collectible was not discarded: {stack}");
            }
            else
                Check(!service.Failed && !service.Busy && service.TotalProtected == stack.Quantity &&
                      service.TotalDiscarded == 0 && inv.Requests.Count == 0 && inv.Prompts.Count == 0,
                    $"7.x guard failed for {stack}, entries={catalog.Length}, protect={protect}");
            inv.Requests.Clear();
            inv.Prompts.Clear();
        }
        CheckSlot(first, [entry], protect: true);
        CheckSlot(first, []);
        CheckSlot(first, [entry, entry]);
        CheckSlot(first, [entry with { Collectable = false }]);
        CheckSlot(first, [entry with { Nodes = [] }]);
        CheckSlot(first, [entry with { Nodes = [site with { TerritoryId = 0 }] }]);
        foreach (int version in new[] { -1, 4, 6 })
            CheckSlot(first, [entry with { Nodes = [site, site with { Expansion = version }] }]);
        CheckSlot(first, [entry with { Nodes = [site with { Expansion = 6 }] }]);
        CheckSlot(first with { Quantity = 2 }, [entry]);
        CheckSlot(first with { Flags = 0 }, [entry]);
        CheckSlot(first with { Flags = 0, SpiritbondOrCollectability = 0 }, [entry]);
        CheckSlot(first with { Flags = 9 }, [entry]);
        foreach (ushort value in new ushort[] { 0, 600, 999, 1000, 1001, ushort.MaxValue })
            CheckSlot(first with { SpiritbondOrCollectability = value }, [entry]);

        // Delivery cutoffs come from the verified third tier, including future non-600 tiers.
        foreach (int? tier in new int?[] { null, -1, 0, 1001 })
            CheckSlot(first, [entry with { ThirdTier = tier }]);
        foreach (ushort tier in new ushort[] { 450, 725, 1000 })
        {
            var delivery = entry with { ThirdTier = tier };
            CheckSlot(first with { SpiritbondOrCollectability = (ushort)(tier - 1) }, [delivery], discard: true);
            CheckSlot(first with { SpiritbondOrCollectability = tier }, [delivery]);
        }

        foreach (uint id in new uint[] { 43931, 43932, 43933, 43934, 46247, 46248 })
        {
            var material = entry with { ItemId = id, IsReducible = true, ThirdTier = null };
            var low = second with { ItemId = id, RawItemId = id };
            CheckSlot(low, [material], discard: true);
            CheckSlot(low, [material], protect: true);
            CheckSlot(low, [material with { IsReducible = false }]);
            foreach (ushort value in new ushort[] { 0, 600, 999, 1000 })
                CheckSlot(low with { SpiritbondOrCollectability = value }, [material]);
        }
        CheckSlot(first, [entry with { IsReducible = true, ThirdTier = null }]);
        CheckSlot(first, [entry with { IsReducible = true }]);

        var single = new InventorySnapshot(1, [perfect]);
        var one = new Dictionary<uint, int> { [entry.ItemId] = 1 };
        service.StartRun([], [entry]);
        service.Begin(new(1, []), single, one, DiscardMode.Preview);
        Tick(single);
        Check(!service.Busy && inv.Requests.Count == 0 && service.TotalProtected == 0,
            "preview still reflects full mode without sending requests");
        service.Begin(new(1, []), single, one, DiscardMode.Full);
        Tick(single);
        Tick(new(1, []));
        Check(!service.Failed && service.TotalDiscarded == 1 && inv.Requests.SequenceEqual([(perfect, 1)]),
            "the perfect score exception is scoped to safe mode");
    }

    private static void TestRainAccessory()
    {
        const ConditionFlag umbrella = ConditionFlag.UsingFashionAccessory;
        static string? Block(params ConditionFlag[] flags) =>
            InventoryService.InventoryConditionBlock(flags.ToHashSet(), out _);
        Check(Block(umbrella) == null && Block(ConditionFlag.NormalConditions, umbrella, ConditionFlag.Stealthed) == null,
            "a steady rain umbrella alone must not block cleanup or manual recovery");
        foreach (var busy in new[] { ConditionFlag.MountOrOrnamentTransition, ConditionFlag.Mounting,
                     ConditionFlag.TradeOpen, ConditionFlag.Occupied, ConditionFlag.InCombat,
                     ConditionFlag.Gathering, ConditionFlag.ExecutingGatheringAction, ConditionFlag.Casting,
                     ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.LoggingOut, (ConditionFlag)255 })
        {
            var message = InventoryService.InventoryConditionBlock(
                new HashSet<ConditionFlag> { ConditionFlag.NormalConditions, umbrella, busy }, out var detail);
            Check(message != null && !message.Contains(busy.ToString()) && detail == $"角色状态 {busy}",
                $"an umbrella must not mask {busy}");
        }

        var log = new InventoryStack(2, 5, 9518, 2, 0);
        var bags = new InventorySnapshot(7, [log]);
        var inv = new FakeInventory { State = bags };
        long now = 0;
        var service = new DiscardService(inv, () => now);
        service.StartRun([]);
        service.Begin(new(7, []), bags, new Dictionary<uint, int> { [log.ItemId] = log.Quantity }, DiscardMode.Safe);
        void Tick(params ConditionFlag[] flags)
        {
            now += 300;
            inv.Outcome = Block(flags) is { } reason ? InventorySubmission.Busy(reason) : InventorySubmission.Sent(0);
            service.Tick(true);
        }
        Tick(umbrella, ConditionFlag.MountOrOrnamentTransition);
        Check(service.Busy && inv.Requests.Count == 0, "wait for the opening animation");
        Tick(umbrella);
        Tick(umbrella);
        Check(service.HasPending && service.TotalDiscarded == 0 && inv.Requests.SequenceEqual([(log, 2)]),
            "item 9518 submitted once and unconfirmed until bags change");
        inv.State = new(7, []);
        Tick(umbrella);
        Check(!service.Busy && !service.Failed && service.TotalDiscarded == 2 && inv.Requests.Count == 1,
            "verified removal with the umbrella still open");
        Console.WriteLine("PASS: rain umbrella, busy conditions and single verified submission for item 9518.");
    }

    internal static unsafe void TestTradePanel()
    {
        // Reproduce the actual CN fields on the 17:47:34 preflight. Construct
        // the separate UI array locally. No game or native calls are involved.
        var stale = new TradeSignals(0, 0, false, false, false, true, true, true);
        var guard = new TradeGuard();
        var data = new NumberArrayData();
        var panel = new TradeNumberArray();
        data.IntArray = (int*)&panel;
        data.Size = sizeof(TradeNumberArray)/sizeof(int) - 1;
        Check(TradePanel.Read(null)==null && TradePanel.Read(&data)==null, "missing or truncated panel");
        Check(guard.Check(7,stale,0)==TradeReadiness.Uncertain && guard.Check(7,stale,600)==TradeReadiness.Uncertain &&
              stale.CanResumeRoute, "old buffers alone permit no cleanup but cannot hold manual discard forever");
        data.Size++;
        var clear = stale with { Panel = TradePanel.Read(&data) };
        Check(clear.Panel is {Empty:true} && guard.Check(7,clear,700)==TradeReadiness.Recheck &&
              guard.Check(7,clear,900)==TradeReadiness.Clear, "two empty panel samples resolve stale 0/0 buffers");
        foreach (var active in new[] { clear with {Open=true}, clear with {Syncing=true}, clear with {AgentActive=true},
                     clear with {AgentActive=null}, clear with {Local=TradeState.TradeRequestPending},
                     clear with {Remote=TradeState.LockedIn} })
            Check(!active.CanResumeRoute && guard.Check(7,active,1000)!=TradeReadiness.Clear,
                "active transaction or unavailable agent cannot be overruled by the panel");
        for (int i=0; i<10; ++i)
        {
            panel.ItemData[i].Quantity = 1;
            var offer = stale with {Panel=TradePanel.Read(&data)};
            Check(offer.Panel is {Items:true} && guard.Check(7,offer,1000)!=TradeReadiness.Clear &&
                  guard.Check(7,offer,1200)!=TradeReadiness.Clear, $"trade slot {i} cannot be ignored");
            panel.ItemData[i].Quantity = 0;
        }
        foreach (var other in new[] { new TradeNumberArray { SendGilCount=1 }, new TradeNumberArray { ReceiveGilCount=1 },
            new TradeNumberArray { SelfState=2 }, new TradeNumberArray { OtherState=3 }, new TradeNumberArray { IsLockedIn=true } })
        {
            panel = other;
            var signal = stale with { Panel=TradePanel.Read(&data) };
            Check(signal.Panel is {Empty:false} && guard.Check(7,signal,1500)!=TradeReadiness.Clear &&
                  guard.Check(7,signal,1750)!=TradeReadiness.Clear, "busy panel overrides apparent 0/0");
        }
        var slots = new InventoryItem[6];
        slots[5].ItemId = 1;
        Check(!InventoryService.HasOffer(slots), "zero gil in currency slot");
        slots[5].Quantity = 1;
        Check(InventoryService.HasOffer(slots), "nonzero gil");
        slots[5] = default;
        slots[0].ItemId = 1;
        Check(InventoryService.HasOffer(slots), "no exception for regular offer slot");
        slots[0] = new InventoryItem { IsSymbolic = true };
        Check(InventoryService.HasOffer(slots), "symbolic slots cannot be assumed empty");
        Console.WriteLine("PASS: CN 0/0 conflicting trade buffers, manual recovery, UI states, lock, gil and all 10 offer slots.");
    }

    private static void TestTradeCheck()
    {
        var guard = new TradeGuard();
        var empty = new TradeSignals(0, 0, false, false, false, false, false, false);
        var known = empty with { Local=TradeState.NotTrading, Remote=TradeState.NotTrading };
        Check(guard.Check(7, known, 0) == TradeReadiness.Clear && guard.Check(0, empty, 1) == TradeReadiness.Blocked,
            "both explicitly idle, known character only");
        foreach (var value in new[] { empty, empty with { Remote=TradeState.NotTrading }, empty with { Local=TradeState.NotTrading } })
        {
            guard = new();
            Check(guard.Check(7,value,0)==TradeReadiness.Recheck && guard.Check(7,value,149)==TradeReadiness.Recheck &&
                guard.Check(7,value,150)==TradeReadiness.Clear && guard.Check(7,value,2001)==TradeReadiness.Recheck &&
                guard.Check(8,value,2300)==TradeReadiness.Recheck, "zero needs two recent, independent samples for one character");
        }
        foreach (var state in Enum.GetValues<TradeState>().Where(s=>s!=TradeState.NotTrading)
                     .Concat([(TradeState)7, (TradeState)(-1)]))
            Check(guard.Check(7,empty with {Local=state},100)==TradeReadiness.Blocked &&
                  guard.Check(7,empty with {Remote=state},300)==TradeReadiness.Blocked,"active and unknown trade states");
        foreach (var signal in new[] { empty with {Syncing=true}, empty with {Open=true}, empty with {AgentActive=true},
                     empty with {AgentActive=null}, empty with {HasGoods=true}, empty with {HasPartner=true},
                     empty with {DistanceWarning=true} })
        {
            guard = new();
            Check(guard.Check(7,empty,0)==TradeReadiness.Recheck && guard.Check(7,signal,200)!=TradeReadiness.Clear &&
                  guard.Check(7,signal,500)!=TradeReadiness.Clear && guard.Check(7,empty,600)==TradeReadiness.Recheck,
                  "trade evidence or missing UI data invalidates a previous sample");
        }

        // Exercise actual stacks at Twinpools and the Thavnair report.
        var site = new GatheringNode(1, 1, GatheringJob.Botanist, 3, 50, 397, "库尔札斯西部高地", "双子池",
            NodeKind.Timed, [], 1);
        var vanilla = new InventoryStack(2, 6, 4833, 12, 0);
        var pepper = new InventoryStack(2, 7, 12903, 2, 0);
        var cotton = new InventoryStack(2, 8, 14154, 2, 0);
        Simulate([vanilla, pepper, cotton], ["香草豆", "龙堡红辣椒", "雪棉"], empty);
        var conflict = new TradeSignals(0,0,false,false,false,true,true,true, new TradePanel(0,0,false,false,false));
        site = site with { BaseId=857, Place="众僧林园", Territory="萨维奈岛", Expansion=4 };
        Simulate([new(2,5,36214,12,0),new(2,6,37278,2,0),new(2,7,36207,2,0)],
            ["天然香料", "萨维奈玉米", "金茧"], conflict);
        Console.WriteLine("PASS: Twinpools and Thavnair 12 + 2 + 2 removal simulations.");
        void Simulate(InventoryStack[] stacks, string[] names, TradeSignals signals)
        {
            var before = new InventorySnapshot(7, []);
            var after = new InventorySnapshot(7, stacks);
            long time = 0;
            var inv = new FakeInventory { State=after };
            var service = new DiscardService(inv, () => time);
            service.StartRun([], stacks.Select((s,i)=>new GatheringEntry(s.ItemId, (uint)i+1, names[i], 50, false, false, false, [site])));
            service.Begin(before,after,stacks.ToDictionary(s=>s.ItemId,s=>s.Quantity),DiscardMode.Safe);
            guard = new();
            void Tick(int elapsed)
            {
                time += elapsed;
                inv.Outcome = guard.Check(7,signals,time)==TradeReadiness.Clear ?
                    InventorySubmission.Sent(0) : InventorySubmission.Busy("正在核对交易状态", signals.Detail);
                service.Tick(true);
            }
            Tick(300);
            Check(service.Busy && !service.HasPending && inv.Requests.Count==0, "first zero sample sends nothing");
            for (var i=0;i<stacks.Length;i++)
            {
                Tick(i==0 ? 250 : 550);
                Check(service.HasPending && inv.Requests.Count==i+1 &&
                    inv.Requests[i]==(stacks[i],stacks[i].Quantity),"correct stack and slot after trade recheck");
                var submitted = service.Log[^1];
                Check(service.Log.Count(line => line.Message.Contains("正在核对舍弃结果")) == i+1 &&
                    service.Log.Count(line => line.Message.StartsWith("已确认舍弃 ")) == i &&
                    submitted.ItemId == stacks[i].ItemId && submitted.Kind == EventKind.Normal &&
                    !submitted.Message.Contains('#') && !submitted.Message.Contains("客户端返回") &&
                    submitted.Detail?.Contains("客户端返回 0") == true,
                    "submission is logged separately from a verified change");
                inv.State = new InventorySnapshot(7, stacks[(i+1)..]);
                time += 100;
                service.Tick(true);
                var confirmed = service.Log[^1];
                Check(confirmed.Message == $"已确认舍弃 {names[i]} × {stacks[i].Quantity}" &&
                    confirmed.Raw.Contains($"#{stacks[i].ItemId}") &&
                    confirmed.Detail?.Contains($"背包 {stacks[i].Bag + 1}，格 {stacks[i].Slot + 1}") == true,
                    "only a verified change logs completion, with bag and slot in diagnostics");
            }
            Check(!service.Busy && !service.Failed && !service.SkippedBeforeSubmit &&
                service.TotalDiscarded==16 && inv.Requests.Count==3,"verify all three stack removals independently");
        }
    }

    private static void TestPrompt(InventoryStack target)
    {
        const string prompt="确定要舍弃收藏价值为250的雷砂砾吗？", box="舍弃收藏品";
        var p=new DiscardPrompt(33,prompt,true,5218);
        PromptAction Inspect(DiscardPrompt dialog, ushort opened=33, ushort check=0) =>
            dialog.Inspect(target,prompt,box,opened,check).Action;
        Check(Inspect(p)==PromptAction.Confirm && Inspect(p with {Enabled=false})==PromptAction.Wait, "synchronous and ready");
        Check(Inspect(p,0)==PromptAction.Reject && Inspect(p with {SlotMatches=true},0)==PromptAction.Confirm,
            "asynchronous popup requires agent proof");
        foreach (var other in new[] { p with { Id=37 }, p with { SlotMatches=false }, p with {ItemId=12967},
                     p with {Text=prompt.Replace("250","255")}, p with {Text="确定要中止采集吗？"},
                     p with {Text="确定要使用收藏品吗？"},p with {Text=prompt+"附加提示"},p with {Checkbox="不再提示"} })
            Check(Inspect(other)==PromptAction.Reject, "wrong confirmation declined");
        var checkable=p with {Checkbox=box};
        Check(Inspect(checkable)==PromptAction.Check && Inspect(checkable,33,33)==PromptAction.Wait &&
            Inspect(checkable with {Checked=true},33,33)==PromptAction.Confirm &&
            Inspect(checkable with {Checked=true},33,44)==PromptAction.Reject, "checkbox scoped to this dialog only");
        Check(p.Inspect(target with {SpiritbondOrCollectability=0},prompt,box,33,0).Action==PromptAction.Reject,
            "no zero-value confirmation");
        Console.WriteLine("PASS: old/current materials, split increments and collectible confirmation guards.");
    }
}
