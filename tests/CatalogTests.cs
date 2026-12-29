using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;
using GameAction = Lumina.Excel.Sheets.Action;

namespace GatheringLogHelper.Tests;

// Optional offline integration checks. Counts are a snapshot of the CN data used for this build.
internal static class CatalogTests
{
    internal static void Run(string sqPackPath)
    {
        using var data = new GameData(sqPackPath, new LuminaOptions { DefaultExcelLanguage = Language.ChineseSimplified });
        var rows = GatheringDatabase.Read(data.Excel);
        if (Environment.GetEnvironmentVariable("GLH_BENCH") == "1") PerformanceTests.Run(rows);
        var nodes = rows.SelectMany(e => e.Nodes).ToArray();
        Check(rows.Length == 808 && rows.DistinctBy(e => e.GatheringItemId).Count() == 808 &&
              rows.DistinctBy(e => e.ItemId).Count() == 808, $"Expected 808 distinct items, got {rows.Length}");
        Check(rows.All(e => e.GatheringItemId is > 0 and < 10000 && e.Nodes.Count > 0 && e.Name.Length > 0),
            "Invalid notebook row, special task or missing location");
        var fullCrystals = InventoryService.NearlyFullCrystalNames(rows, _ => 9900);
        Check(fullCrystals.Length == 18 && fullCrystals.Count(n => n.EndsWith("碎晶")) == 6 &&
              fullCrystals.Count(n => n.EndsWith("水晶")) == 6 && fullCrystals.Count(n => n.EndsWith("晶簇")) == 6,
            "Crystal warning should cover all 18 elemental shards, crystals and clusters");
        Check(rows.Count(e => e.Shared) == 90 &&
              rows.Count(e => !e.Shared && e.Job == GatheringJob.Miner) == 288 &&
              rows.Count(e => !e.Shared && e.Job == GatheringJob.Botanist) == 430, "Job coverage");
        Check(nodes.All(n => n.TerritoryId != 0 && n.Kind != NodeKind.Unknown &&
              (n.Kind == NodeKind.Timed) == (n.Windows.Count > 0) &&
              n.Windows.All(w => w.StartMinute is >= 0 and < 1440 && w.DurationMinutes is 120 or 180 or 240)),
            "Incomplete location metadata or unexpected ET window");
        CordialTests.Catalog(data);
        RepairInspectionTests.RunCatalog(data);
        CheckGatheredMinions(data, rows);
        CheckDeliveryTiers(rows);
        CheckDeliveryAccess(data, rows);
        CheckPerceptionGate(rows);
        CheckRegularDistance(rows);
        Check(rows.Where(e=>e.ItemId is 5218 or 12967 or 5224 or 19916 or 33151 or 23221).Count(DiscardService.IsLegacy)==6 &&
              rows.Where(e=>e.Sublime).All(DiscardService.IsLegacy) &&
              rows.Where(e=>e.Nodes.Any(n=>n.Expansion>=5)).All(e=>!DiscardService.IsLegacy(e)),
              "CN legacy exclusions, real collectibles and sublime item eras");
        var addons=data.Excel.GetSheet<Addon>();
        string discardQuestion=addons.GetRow(153).Text.ToMacroString();
        Check(addons.GetRow(110).Text.ToMacroString().Contains("确定要舍弃<sheet(Item,lnum1,0)>×<num(lnum2)>吗？") &&
              addons.GetRow(152).Text.ExtractText()=="舍弃收藏品" && discardQuestion.Contains("确定要舍弃") &&
              discardQuestion.Contains("收藏价值为<num(lnum2)>的") && discardQuestion.Contains("<sheet(Item,lnum1,0)>吗？"),
              "CN discard prompt should identify the item and collectability");
        CheckUiMetadata(data, rows, nodes);
        CheckNamedWindows(rows);
        var platinum = rows.Single(e => e.ItemId == 5120).Nodes.Single();
        Check(platinum.Kind == NodeKind.Timed && platinum.BaseId == 247 && Routes.Left(platinum,419)==1 &&
              Routes.Left(platinum,420)==0 && Routes.OpensIn(platinum,420)==1260,
              "platinum ore closes at ET 07:00 and returns at ET 04:00");

        var crystal = rows.Single(e => e.GatheringItemId == 292);
        var cluster = rows.Single(e => e.GatheringItemId == 387);
        Check(crystal is { ItemId: 10099, Name: "无属性水晶", Hidden: true, Shared: true, Nodes.Count: 37 } &&
              cluster is { ItemId: 10335, Name: "暗物质晶簇", Hidden: true, Shared: true, Nodes.Count: 38 },
            "Hidden shared items or reverse-linked locations");
        Check(crystal.Nodes.Select(n => n.BaseId).ToHashSet().SetEquals(
            cluster.Nodes.Where(n => n.BaseId != 340).Select(n => n.BaseId)) &&
            crystal.Nodes.DistinctBy(n => n.BaseId).Count() == 37, "Shared hidden locations");
        var extra = cluster.Nodes.Single(n => n.BaseId == 340);
        var olive = rows.Single(e => e.GatheringItemId == 230).Nodes.First(n => n.BaseId == 31);
        Check(new uint[] { 30080, 30083, 30084, 30085 }.All(p => GatheringDatabase.Matches(data.Excel, olive, p)) &&
              !GatheringDatabase.Matches(data.Excel, olive, 30119) && !GatheringDatabase.Matches(data.Excel, olive, 31493),
            "Physical points must resolve to the expected base and territory");
        Check(extra is { PointId: 31493, Job: GatheringJob.Botanist, TerritoryId: 398, Kind: NodeKind.Timed } &&
              extra.Windows.SequenceEqual([new GatheringWindow(120, 120), new GatheringWindow(840, 120)]),
            "Base 340 should be open ET 02–04 and 14–16");

        var sublime = rows.Where(e => e.Sublime).Select(e => e.GatheringItemId).ToHashSet();
        Check(sublime.Count == 8 && sublime.SetEquals(rows.Where(e => e.SublimeVariantId != 0)
            .Select(e => e.SublimeVariantId)), "Sublime gathering item pairs");
        CheckSublimeRoutes(rows);
        var tomes = nodes.Where(n => !n.FolkloreUnlocked).DistinctBy(n => n.FolkloreItemId).ToArray();
        var items = data.Excel.GetSheet<Item>();
        foreach (var (id, name, place) in new (uint, string, string)[] {
                     (4833, "香草豆", "双子池"), (12903, "龙堡红辣椒", "双子池"), (14154, "雪棉", "双子池"),
                     (36214, "天然香料", "众僧林园"), (37278, "萨维奈玉米", "众僧林园"), (36207, "金茧", "众僧林园") })
        {
            var item = rows.Single(e => e.ItemId == id);
            Check(item.Name == name && item.Nodes.Any(n => n.Place == place && n.Kind == NodeKind.Timed) &&
                  DiscardService.IsLegacy(item) && !items.GetRow(id).IsIndisposable, $"{place} item {id}");
        }
        foreach (var id in new uint[] { 5218, 12967, 5224, 33151, 23221 })
        {
            var material = items.GetRow(id);
            Check((material.IsCollectable || material.AlwaysCollectable) && !material.IsIndisposable &&
                !material.IsUnique && material.EquipSlotCategory.RowId == 0, $"Unusable collectible fixture {id}");
        }
        Check(tomes.Length == 24 && tomes.All(n => n.FolkloreBook.Length > 0 &&
            items.GetRow(n.FolkloreItemId).ItemAction.Value.Action.RowId == 4107), "Folklore tome item actions");
        foreach (var node in nodes.Where(n => n.FolkloreItemId != 0))
        {
            var action = items.GetRow(node.FolkloreItemId).ItemAction.Value;
            var category = data.Excel.GetSheet<GatheringSubCategory>().GetRow(action.Data[0]);
            Check(GatheringLogService.CheckTome(node, action.Action.RowId, category.Item.RowId,
                category.ClassJob.RowId, () => true) == FolkloreState.Unlocked, $"Folklore mapping {node.BaseId}");
        }
        var platform = rows.Where(e => e.Nodes.Any(n => n.BaseId == 834)).ToArray();
        Check(platform.Select(e=>e.ItemId).Order().SequenceEqual(new uint[] {36215,36216,37279,37694,37695})
            && platform.All(e=>!e.Hidden), "Base 834 physical materials and sublime variant");
        var tiers = AchievementService.ReadTiers(data.Excel).Select(t => t.Info).ToArray();
        Check(tiers.Length == 18 && tiers.All(t => t.Complete == null) &&
              tiers.Where(t => t.Job == GatheringJob.Miner).Select(t => t.Target)
                  .SequenceEqual([15, 30, 50, 100, 150, 180, 220, 260, 280]) &&
              tiers.Where(t => t.Job == GatheringJob.Botanist).Select(t => t.Target)
                  .SequenceEqual([25, 50, 100, 150, 230, 280, 340, 380, 420]), "Gathering achievement tiers");

        var actions = data.Excel.GetSheet<GameAction>();
        (Step Step, string Miner, string Botanist, int Gp)[] expected =
        [
            (Step.Reveal, "登山者的眼力", "开拓者的眼力", 200),
            (Step.Restore, "石工之理", "农夫之智", 300),
            (Step.Wise, "理智同兴", "理智同兴", 0),
            (Step.Boost5, "敏锐视野", "环境探知", 50),
            (Step.Boost15, "敏锐视野II", "环境探知II", 100),
            (Step.Boost50, "敏锐视野III", "环境探知III", 250),
            (Step.Refine, "慎重提纯", "慎重提纯", 0),
            (Step.Scrutiny, "集中检查", "集中检查", 200),
            (Step.Scour, "提纯", "提纯", 0),
            (Step.Brazen, "大胆提纯", "大胆提纯", 0),
            (Step.Collect, "收藏品采集", "收藏品采集", 0),
            (Step.Roll, "收藏品采集", "收藏品采集", 0),
        ];
        foreach (var job in Enum.GetValues<GatheringJob>())
        foreach (var spec in expected)
        {
            var id = GatheringWindowAdapter.ActionId(spec.Step, job);
            var action = actions.GetRow(id);
            Check(action.ClassJob.RowId == (uint)job && action.PrimaryCostValue == spec.Gp &&
                  action.Name.ExtractText() == (job == GatheringJob.Miner ? spec.Miner : spec.Botanist),
                $"{job} {spec.Step} maps to unexpected action {id}");
        }
        Check(data.Excel.GetSheet<Addon>().GetRow(12679).Text.ExtractText().Contains("确定要中止采集吗？") &&
              data.Excel.GetSheet<Addon>().GetRow(12680).Text.ExtractText() == "确定要中止",
            "Timed node abandonment prompt");
        Console.WriteLine($"CN catalog OK: {rows.Length} items, {rows.DistinctBy(e => e.IconId).Count()} icon textures, " +
                          $"{nodes.Length} map links, {tomes.Length} tomes, " +
                          $"{tiers.Length} achievements, {sublime.Count} sublime routes, {expected.Length * 2} action mappings.");
    }

    private static void CheckDeliveryTiers(GatheringEntry[] rows)
    {
        // CN SatisfactionSupply groups 51–60. The last item of each client
        // occurs only in subrow 9 of the weekly group.
        uint[] deliveries = [44850, 44851, 44852, 44853, 44854, 52017, 52018, 52019, 52020, 52021];
        uint[] reductions = [43931, 43932, 43933, 43934, 46247, 46248];
        var current = rows.Where(e => e.Collectable && e.Nodes.Any(n => n.Expansion == 5)).ToArray();
        Check(current.Length == 16 && current.All(e => e.Nodes.All(n => n.Expansion == 5)) &&
              current.All(e => DiscardService.SafeCollectableCutoff(e) == 600) &&
              current.Where(e => e.ThirdTier == 600 && !e.IsReducible).Select(e => e.ItemId).ToHashSet().SetEquals(deliveries) &&
              current.Where(e => e.ThirdTier == null && e.IsReducible).Select(e => e.ItemId).ToHashSet().SetEquals(reductions) &&
              rows.Count(e => e.ThirdTier != null) == deliveries.Length,
            "CN 7.x notebook should have ten custom deliveries at 600 and six reduction items without a delivery tier");

        Check(GatheringDatabase.ThirdTier([(240, 450, 600), (240, 450, 600)]) == 600 &&
              GatheringDatabase.ThirdTier([(1, 2, 1000)]) == 1000 &&
              GatheringDatabase.ThirdTier([]) == null &&
              GatheringDatabase.ThirdTier([(0, 450, 600)]) == null &&
              GatheringDatabase.ThirdTier([(450, 450, 600)]) == null &&
              GatheringDatabase.ThirdTier([(240, 600, 600)]) == null &&
              GatheringDatabase.ThirdTier([(240, 450, 1001)]) == null &&
              GatheringDatabase.ThirdTier([(240, 450, 600), (241, 450, 600)]) == null &&
              GatheringDatabase.ThirdTier([(240, 450, 600), (240, 451, 600)]) == null &&
              GatheringDatabase.ThirdTier([(240, 450, 600), (240, 450, 700), (240, 450, 600)]) == null,
            "Only consistent, strictly ascending and valid delivery thresholds may supply a third tier");
    }

    private static void CheckDeliveryAccess(GameData data, GatheringEntry[] rows)
    {
        // Independent CN fixtures. Each client's fifth gathering item only occurs in the weekly pool.
        (uint FirstItem, uint Quest, string Name)[] clients =
        [
            (17557, 67087, "熙洛·阿里亚珀"), (20780, 68541, "梅·娜格"), (23148, 68675, "红"),
            (24567, 68713, "亚德基拉"), (28199, 69265, "凯·希尔"), (30498, 69425, "艾尔·图"),
            (33229, 69615, "狄兰达尔伯爵"), (36669, 70059, "阿梅莉安丝"), (38820, 70251, "安登"),
            (41068, 70351, "玛格拉特"), (44850, 70775, "尼托维凯"), (52017, 70996, "缇索加")
        ];
        var quests = data.Excel.GetSheet<Quest>();
        Check(rows.Count(e => e.Delivery != null) == 60 && rows.Where(e => e.Delivery == null)
            .All(e => e.DeliveryReady && e.DeliveryUnlocked == null), "only custom deliveries require client access");
        foreach (var (first, quest, name) in clients)
        {
            var owner = new DeliveryClient(quest, name, quests.GetRow(quest).Name.ExtractText());
            var group = rows.Where(e => e.ItemId >= first && e.ItemId < first + 5).ToArray();
            Check(group.Length == 5 && owner.QuestName.Length > 0 && group.All(e =>
                e.Shared && e.Collectable && e.Delivery == owner && e.DeliveryUnlocked == null && !e.DeliveryReady),
                $"five shared materials mapped to {name} and quest {quest}, initially unverified");
            string title = quest == 70996 ? "缇姨家的塔可饼的老主顾" : name + "的老主顾";
            Check(owner.QuestWikiUrl == "https://ff14.huijiwiki.com/wiki/%E4%BB%BB%E5%8A%A1%3A" + Uri.EscapeDataString(title),
                $"CN quest {quest} links to its Huiji Wiki task page");
        }
        Check(DeliveryClient.Unknown.QuestWikiUrl == null && new DeliveryClient(1, "", " ").QuestWikiUrl == null,
            "missing delivery quests have no external link");
        Check(new DeliveryClient(1, "", "A/B?#").QuestWikiUrl!.EndsWith("A%2FB%3F%23", StringComparison.Ordinal),
            "a quest name is encoded as one wiki title");

        IReadOnlyList<GatheringEntry> Scan(IReadOnlyList<GatheringEntry> previous, Func<uint, bool?> completed)
        {
            var reads = new List<uint>();
            var result = GatheringLogService.RefreshSnapshot(previous, _ => false, _ => FolkloreState.Unlocked,
                id => { reads.Add(id); return completed(id); });
            Check(reads.Count == 12 && reads.ToHashSet().SetEquals(clients.Select(c => c.Quest)),
                "read each client quest exactly once per scan, including failed reads");
            return result;
        }

        var locked = Scan(rows, _ => false);
        var open = Scan(locked, _ => true);
        Check(locked.Where(e => e.Delivery != null).All(e => !e.DeliveryReady && e.DeliveryUnlocked == false) &&
              open.Where(e => e.Delivery != null).All(e => e.DeliveryReady && e.DeliveryUnlocked == true) &&
              ReferenceEquals(open, Scan(open, _ => true)), "all 60 items track quest changes and stable scans reuse the list");
        Check(locked.Zip(open).Where(pair => pair.First.Delivery == null)
            .All(pair => ReferenceEquals(pair.First, pair.Second)) &&
              open.SelectMany(e => e.Nodes).Where(n => n.FolkloreItemId != 0).All(n => n.FolkloreUnlocked),
            "client access changes leave unrelated entries and tome unlocks intact");

        var taco = rows.Single(e => e.ItemId == 52021);
        Check(taco is { Name: "亚斯拉尼荒野的夹饼素材", GatheringItemId: 822, Level: 97,
                  Delivery.QuestName: "缇姨家的塔可饼的老主顾" } &&
              taco.Nodes.Select(n => n.BaseId).Order().SequenceEqual([983u, 1003u]), "weekly-only taco material");
        var world = new Core.World(0, taco.Nodes[0].TerritoryId, GatheringJob.Miner, 100, 100, 5000, 800);
        static IEnumerable<GatheringEntry> Deliveries(IReadOnlyList<GatheringEntry> entries) =>
            entries.Where(e => e.Delivery != null);
        Check(Routes.Plan(Deliveries(locked), new(), world, new(), 0).Count == 0 &&
              Routes.Plan(Deliveries(open), new(), world, new(), 0).SelectMany(r => r.Targets)
                .Select(e => e.ItemId).Distinct().Count() == 60, "the same quest policy applies across expansions");

        var nextCharacter = Scan(open, id => id == 70775);
        var unavailable = Scan(open, id => id == 70996 ? throw new InvalidOperationException() : true);
        Check(nextCharacter.Count(e => e.DeliveryUnlocked == true) == 5 &&
              unavailable.Count(e => e.Delivery != null && !e.DeliveryReady) == 5 &&
              unavailable.Where(e => e.Delivery?.QuestId == 70996).All(e => e.DeliveryUnlocked == null),
            "neither a character change nor a failed quest read inherits a previous unlock");
        HashSet<uint> Targets(IReadOnlyList<GatheringEntry> entries, uint baseId) =>
            Routes.Plan(entries.Where(e => e.Nodes.Any(n => n.BaseId == baseId)), new(), world, new(), 0)
                .Single(r => r.Node.BaseId == baseId).Targets.Select(e => e.ItemId).ToHashSet();
        foreach (var node in taco.Nodes)
        {
            var ordinary = rows.Where(e => !e.Collectable && e.Nodes.Any(n => n.BaseId == node.BaseId))
                .Select(e => e.ItemId).ToArray();
            Check(ordinary.Length > 0 && Targets(rows, node.BaseId).SetEquals(ordinary) &&
                  Targets(nextCharacter, node.BaseId).SetEquals(ordinary) &&
                  Targets(unavailable, node.BaseId).SetEquals(ordinary) &&
                  Targets(open, node.BaseId).SetEquals(ordinary.Append(taco.ItemId)),
                $"only skip the locked or unknown material at {node.Job} base {node.BaseId}");
        }
        var baseTargets = Targets(locked, 977);
        Check(baseTargets.Count > 0 && !baseTargets.Overlaps([44854u, 52020u]) &&
              Targets(nextCharacter, 977).SetEquals(baseTargets.Append(44854u)) &&
              Targets(Scan(open, id => id == 70996), 977).SetEquals(baseTargets.Append(52020u)) &&
              Targets(open, 977).SetEquals([.. baseTargets, 44854u, 52020u]),
            "base 977 may independently offer two clients' materials alongside ordinary targets");

        var all = new SessionGoal(new() { Goal = GoalMode.All }, open, []);
        List<Core.Route> upcoming = [];
        var active = Routes.Plan(open, all.Filter, world, new(), 0, upcoming);
        Check(active.Count > 0 && upcoming.Count > 0 && active.Concat(upcoming).All(r =>
            !r.Anchor.Shared && !r.Targets[0].Shared && r.Targets.SkipWhile(e => !e.Shared).All(e => r.IsExtra(e))),
            "active and upcoming CN routes start with exclusive targets and put shared items last");
        Check(active.Any(r => r.Targets.Any(e => e.Delivery != null && r.IsExtra(e))) &&
              Routes.Plan(locked, all.Filter, world, new(), 0).All(r => r.Targets.All(e => e.Delivery == null)),
            "an unlocked delivery can ride along at a mixed base, a locked delivery cannot");

        var sharedLeft = open.Select(e => e with { Gathered = !e.Shared }).ToArray();
        all.Refresh(sharedLeft, []);
        Check(all.OnlySharedLeft && all.Remaining == 90 &&
              Routes.Plan(sharedLeft, all.Filter, world, new(), 0, upcoming).Count == 0 && upcoming.Count == 0,
            "after exclusive entries are registered, no trips or waits for the remaining 90 shared entries");
        var custom = new SessionGoal(new() { Goal = GoalMode.Custom, Custom = [30501, 33232] }, sharedLeft, []);
        var pair = Routes.Plan(sharedLeft, custom.Filter, world, new(), 0);
        Check(!custom.OnlySharedLeft && pair.Select(r => r.Node.BaseId).Order().SequenceEqual([729u, 730u]) &&
              pair.All(r => !r.HasExtras && r.Targets.Select(e => e.ItemId).SequenceEqual([30501u, 33232u])),
            "explicitly selecting 招待菜肴的素材 and 茶会用品的素材 allows either gathering job");
        Console.WriteLine("PASS: 60 CN delivery materials, 12 client quests, mixed bases, shared routing and per-character unlocks.");
    }

    private static void CheckRegularDistance(GatheringEntry[] rows)
    {
        // South Shroud, starting at the Silent Arbor. The old coverage score alone
        // preferred the two distant oak targets over the closer single walnut.
        var start = rows.Single(e => e.Name == "陆行鸟之羽").Nodes.Single(n => n.BaseId == 27);
        var entries = rows.Where(e => e.Name is "胡桃" or "橡树枝" or "橡木原木").ToArray();
        var world = new Core.World(0, start.TerritoryId, GatheringJob.Botanist, 100, 100, 5000, 850)
            { Position = start.Center };
        foreach (var filter in new[] { new Filter(), new Filter { NearbyFirst = true } })
        {
            var plan = Routes.Plan(entries, filter, world, new(), 0);
            Check(plan is [{ Node.BaseId: 24, Targets.Length: 1 }, { Node.BaseId: 28, Targets.Length: 2 }] &&
                plan[0].Score < plan[1].Score && world.DistanceTo(plan[0].Node) < world.DistanceTo(plan[1].Node),
                "沉默花坛 → 高径 → 低径 in both modes, regardless of distant target count");
        }
    }

    private static void CheckPerceptionGate(GatheringEntry[] rows)
    {
        var ore = rows.Single(e => e.ItemId == 45969);
        var point = ore.Nodes.Single();
        Check(ore.RequiredPerception == 4740 && ore.Delivery == null && point.FolkloreItemId != 0 &&
              point.Kind == NodeKind.Timed && !point.FolkloreUnlocked, "CN #45969 perception and tome requirements");
        var unlocked = GatheringLogService.RefreshSnapshot([ore], _ => false, _ => FolkloreState.Unlocked,
            _ => throw new Exception("ore is not a custom delivery"));
        var world = new Core.World(point.Windows[0].StartMinute, point.TerritoryId, point.Job, 100, 100, 4740, 800);
        Check(Routes.Plan([ore], new(), world, new(), 0).Count == 0 &&
              Routes.Plan(unlocked, new(), world with { Perception = 4739 }, new(), 0).Count == 0 &&
              Routes.Plan(unlocked, new(), world, new(), 0).Single().Anchor.ItemId == 45969,
            "八面体陨铁矿石 requires the tome and at least 4740 perception in the active ET window");
    }

    private static void CheckGatheredMinions(GameData data, GatheringEntry[] rows)
    {
        (uint ItemId, uint GatheringId, uint CompanionId, string Name, GatheringJob Job, uint Base, int Hour)[] expected =
        [
            (6199, 59, 38, "矿爬虫虫", GatheringJob.Miner, 223, 9),
            (6209, 195, 48, "小小蔓德拉", GatheringJob.Botanist, 218, 21),
        ];
        var items = data.Excel.GetSheet<Item>();
        var companions = data.Excel.GetSheet<Companion>();
        // Scan the entire sheet independently of the notebook and the production allowlist.
        // This includes hidden gathering items and the special 10xxx series.
        var gathered = data.Excel.GetSheet<GatheringItem>()
            .Where(g => items.TryGetRow(g.Item.RowId, out var item) &&
                (item.ItemUICategory.RowId == 81 || item.ItemAction.ValueNullable?.Action.RowId == 853))
            .Select(g => (ItemId: g.Item.RowId, GatheringId: g.RowId)).OrderBy(pair => pair.ItemId);
        Check(gathered.SequenceEqual(expected.Select(p => (p.ItemId, p.GatheringId))),
            "CN directly gathered minions have changed");

        foreach (var p in expected)
        {
            var entry = rows.Single(e => e.ItemId == p.ItemId);
            var node = entry.Nodes.Single();
            Check(entry.GatheringItemId == p.GatheringId && entry.Name == p.Name && !entry.Hidden &&
                  node.Job == p.Job && node.BaseId == p.Base && node.Kind == NodeKind.Timed &&
                  node.Windows.SequenceEqual([new GatheringWindow(p.Hour * 60, 180)]),
                $"Gathered minion notebook entry and job for {p.Name}");
            var item = items.GetRow(p.ItemId);
            Check(item.ItemUICategory.RowId == 81 && item.ItemAction.ValueNullable is { } action &&
                  action.Action.RowId == 853 && action.Data.Count > 0 && action.Data[0] == p.CompanionId &&
                  companions.GetRow(p.CompanionId).Singular.ExtractText() == p.Name &&
                  GatheredMinions.CompanionId(p.ItemId) == p.CompanionId && GatheredMinions.Matches(item),
                $"Gathered minion unlock mapping for {p.Name}");
        }
        var otherIds = rows.Select(e => e.ItemId).Except(expected.Select(p => p.ItemId)).Append(6003u);
        Check(items.GetRow(6003).ItemUICategory.RowId == 81 &&
              otherIds.All(id => GatheredMinions.CompanionId(id) == 0 && !GatheredMinions.Matches(items.GetRow(id))),
            "Other notebook items and an unrelated minion must not match");
    }

    private static void CheckUiMetadata(GameData data, GatheringEntry[] rows, GatheringNode[] nodes)
    {
        var items = data.Excel.GetSheet<Item>();
        var icons = new HashSet<uint>();
        foreach (var entry in rows)
        {
            uint id = entry.IconId;
            Check(id != 0 && id == items.GetRow(entry.ItemId).Icon, $"Incorrect icon for {entry.Name}");
            if (!icons.Add(id)) continue;
            var path = $"ui/icon/{id / 1000 * 1000:D6}/{id:D6}.tex";
            Check(data.FileExists(path), $"Missing texture for {entry.Name}: {path}");
        }
        Check(icons.Count == 349, $"Unexpected icon coverage: {icons.Count}");

        var points = data.Excel.GetSheet<GatheringPoint>();
        var areas = data.Excel.GetSheet<ExportedGatheringPoint>();
        Check(nodes.Length == 1355 && nodes.DistinctBy(n => n.BaseId).Count() == 431, "Map link coverage");
        foreach (var n in nodes)
        {
            var point = points.GetRow(n.PointId);
            var zone = point.TerritoryType.Value;
            var map = zone.Map.Value;
            Check(n.BaseId == point.GatheringPointBase.RowId && n.TerritoryId == zone.RowId &&
                  n.MapId != 0 && n.MapId == map.RowId && map.SizeFactor > 0,
                $"Incorrect map for gathering point {n.PointId}");
            var area = areas.GetRow(n.BaseId);
            var center = Dalamud.Utility.MapUtil.WorldToMap(new System.Numerics.Vector2(area.X, area.Y), map);
            float limit = 1 + 4100f / map.SizeFactor;
            Check(n.MapPosition is { } pos && pos.X >= 1 && pos.X <= limit && pos.Y >= 1 && pos.Y <= limit &&
                  System.Numerics.Vector2.Distance(pos, center) < .001f, $"Incorrect area center for {n.PointId}");
        }
    }

    private static void CheckNamedWindows(GatheringEntry[] rows)
    {
        // A name alone cannot identify a window. Even within the same place, bases can have
        // different schedules, and a raw point need not be linked to any notebook entry.
        (string Territory, string Place, uint Base, uint Map, float X, float Y, GatheringJob Job,
            int FirstHour, uint[] Items)[] expected =
        [
            ("迷津", "内环", 400, 695, 11.146f, 21.391f, GatheringJob.Miner, 10, [37822, 39909, 39910]),
            ("迷津", "内环", 937, 695, 19.047f, 35.902f, GatheringJob.Botanist, 2, [39705, 41413, 41414]),
            ("厄尔庇斯", "十二奇园", 463, 700, 9.816f, 29.822f, GatheringJob.Botanist, 2, [37818, 39234, 39235])
        ];
        var named = rows.SelectMany(e => e.Nodes, (entry, node) => (entry.ItemId, Node: node))
            .Where(x => x.Node.Place is "内环" or "十二奇园").ToArray();
        Check(named.Select(x => x.Node.BaseId).ToHashSet().SetEquals(expected.Select(x => x.Base)),
            "Unexpected notebook bases for 内环 or 十二奇园");
        foreach (var p in expected)
        {
            var links = named.Where(x => x.Node.BaseId == p.Base).ToArray();
            Check(links.Select(x => x.ItemId).Order().SequenceEqual(p.Items), $"Wrong items at {p.Base}");
            var n = links.Select(x => x.Node).Distinct().Single();
            int first = p.FirstHour * 60;
            Check(n.Territory == p.Territory && n.Place == p.Place && n.MapId == p.Map && n.Job == p.Job &&
                  n.MapPosition is { } pos && Math.Abs(pos.X - p.X) < .002f && Math.Abs(pos.Y - p.Y) < .002f &&
                  n.Windows.SequenceEqual([new GatheringWindow(first, 120), new GatheringWindow(first + 720, 120)]),
                $"Location or ET window mismatch at {p.Base}");
            // Check both sides of every boundary, including the 22:00–00:00 mining window.
            for (int et = 0; et < 1440; ++et)
            {
                int elapsed = (et - first + 720) % 720;
                Check(Routes.Left(n, et) == Math.Max(0, 120 - elapsed) &&
                      Routes.OpensIn(n, et) == (elapsed < 120 ? 0 : 720 - elapsed),
                    $"Wrong ET availability at base {p.Base}, minute {et}");
            }
        }
    }

    private static void CheckSublimeRoutes(GatheringEntry[] rows)
    {
        (uint Source, uint Result, uint SourceItem, uint ResultItem, uint Base, uint Book, int Perception,
            GatheringJob Job, int Hour)[] pairs =
        [
            (702, 703, 37691, 37692, 858, 36604, 3700, GatheringJob.Botanist, 10),
            (704, 705, 37694, 37695, 834, 36598, 3700, GatheringJob.Miner, 0),
            (721, 722, 39237, 39238, 346, 36600, 3850, GatheringJob.Miner, 8),
            (723, 724, 39234, 39235, 463, 36605, 3850, GatheringJob.Botanist, 2),
            (731, 732, 39909, 39910, 400, 36598, 4000, GatheringJob.Miner, 10),
            (733, 734, 39906, 39907, 627, 36602, 4000, GatheringJob.Botanist, 0),
            (735, 736, 41416, 41417, 933, 36600, 4000, GatheringJob.Miner, 4),
            (737, 738, 41413, 41414, 937, 36602, 4000, GatheringJob.Botanist, 2),
        ];
        foreach (var p in pairs)
        {
            var original = rows.Single(e => e.GatheringItemId == p.Source);
            var variant = rows.Single(e => e.GatheringItemId == p.Result);
            var point = original.Nodes.Single();
            Check(!original.Sublime && original.SublimeVariantId == p.Result && variant.Sublime &&
                  original.ItemId == p.SourceItem && variant.ItemId == p.ResultItem &&
                  original.Collectable && variant.Collectable && original.Level == 90 && variant.Level == 90 &&
                  original.RequiredPerception == p.Perception && variant.RequiredPerception == p.Perception &&
                  variant.Nodes.Single() == point && point.Job == p.Job && point.BaseId == p.Base &&
                  point.FolkloreItemId == p.Book && !point.FolkloreUnlocked &&
                  point.Windows.SequenceEqual([new GatheringWindow(p.Hour * 60, 120),
                      new GatheringWindow((p.Hour + 12) * 60, 120)]), $"Unexpected pair data for {p.Result}");
            Check(Routes.NavigationId(original, rows) == p.SourceItem &&
                  Routes.NavigationId(variant, rows) == p.SourceItem &&
                  Routes.NavigationId(variant, [variant]) == 0, $"Variant navigation {p.Result}");

            var unlocked = point with { FolkloreUnlocked = true };
            var source = original with { Nodes = [unlocked] };
            var result = variant with { Nodes = [unlocked] };
            var registered = source with { Gathered = true };
            var world = new Core.World(p.Hour * 60, point.TerritoryId, p.Job, 90, 90, p.Perception, 800);
            var scope = new Filter(Job: p.Job, Scope: ItemScope.Sublime);
            var visits = new Visits();
            var route = Routes.Plan([registered, result], scope, world, visits, 0).Single();
            Check(route.Anchor == registered && route.Sublime == new SublimeGoal(registered, result) &&
                  route.Targets.SequenceEqual([result]), $"Registered source must still navigate for {p.Result}");
            var both = Routes.Plan([result, source], new(), world, visits, 0).Single();
            Check(both.Anchor == source && both.Targets.Length == 2 && both.Score == route.Score &&
                  both.Sublime == new SublimeGoal(source, result), $"Shared slot score for {p.Result}");
            Check(Routes.Plan([source, result], scope, world, visits, 0).Single().Targets.SequenceEqual([result]) &&
                  Routes.Plan([source, result with { Gathered = true }], new(), world, visits, 0)
                      .Single().Sublime == null, $"Scoped variant targets {p.Result}");
            Check(Routes.Plan([result], scope, world, visits, 0).Count == 0 &&
                  Routes.Plan([original, result], scope, world, visits, 0).Count == 0 &&
                  Routes.Plan([source, result], scope, world with { Perception = p.Perception - 1 }, visits, 0).Count == 0 &&
                  Routes.Plan([source, result], scope, world with { Minute = world.Minute + 120 }, visits, 0).Count == 0 &&
                  Routes.Plan([source with { Nodes = [unlocked with { BaseId = 0 }] }, result], scope, world, visits, 0).Count == 0 &&
                  Routes.Plan([source with { Nodes = [unlocked with { Job = p.Job == GatheringJob.Miner
                      ? GatheringJob.Botanist : GatheringJob.Miner }] }, result], new(Scope: ItemScope.Sublime),
                      world, visits, 0).Count == 0, $"Variant eligibility guards for {p.Result}");

            uint[] ordinary = p.Base switch
            {
                858 => [36214, 36217],
                834 => [36215, 36216, 37279],
                346 => [37820],
                463 => [37818],
                400 => [37822],
                627 => [37819],
                933 => [39706],
                937 => [39705],
                _ => throw new InvalidOperationException($"Missing ordinary items for base {p.Base}")
            };
            var local = rows.Where(e => e.Nodes.Any(n => n.PointId == point.PointId))
                .Select(e => e with { Nodes = [unlocked] }).ToArray();
            Check(local.Where(e => !e.Collectable).Select(e => e.ItemId).Order().SequenceEqual(ordinary),
                $"Ordinary material coverage at base {p.Base}");
            // The source is visible even when registered. There is no separate slot for its variant.
            var slots = local.Where(e => !e.Sublime).OrderByDescending(e => e.Collectable)
                .Select(e => new Slot(e.ItemId, e.Hidden, e.Collectable, false, 100)).ToArray();
            foreach (bool sourceKnown in new[] { false, true })
            {
                string label = $"base {p.Base}, source registered={sourceKnown}";
                var log = local.Select(e => e with { Gathered = sourceKnown && e.ItemId == p.SourceItem }).ToArray();
                var mixed = Routes.Plan(log, new(), world with { Perception = 5000 }, new Visits(), 0).Single();
                var needed = mixed.Targets.Select(e => e.ItemId).ToHashSet();
                Check(mixed.Sublime is { } goal && goal.Source.ItemId == p.SourceItem && goal.Result.ItemId == p.ResultItem &&
                      needed.SetEquals(log.Where(e => !e.Gathered).Select(e => e.ItemId)), $"Mixed targets at {label}");
                var planner = new NodePlanner { Goal = mixed.Sublime };
                var frame = new Frame(6, 6, slots, false, false);
                Decision Next() => planner.Decide(frame, needed, false, false, 800, _ => false, false, false);
                var remaining = ordinary.ToHashSet();
                while (remaining.Count > 0)
                {
                    var hit = Next();
                    Check(hit.Step == Step.Gather && remaining.Remove(hit.Id), $"Skipped or repeated ordinary item at {label}");
                    planner.Sent(hit);
                    // Keep the original target set to model delayed notebook updates.
                    frame = frame with { Integrity = frame.Integrity - 1, Touched = true };
                }
                var open = Next();
                Check(open.Step == Step.Open && open.Id == p.SourceItem, $"Expected source after ordinary items at {label}");
                planner.Sent(open);
            }
        }
        Console.WriteLine("PASS: 8 CN mixed nodes, 16 ordinary-to-prime handoff scenarios.");
    }

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException($"CN catalog check failed: {detail}");
    }
}
