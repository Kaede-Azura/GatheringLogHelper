using System.Numerics;
using Dalamud.Utility;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace GatheringLogHelper.Services;

/// <summary>Static metadata only. Can be exercised with an offline Lumina ExcelModule.</summary>
internal static class GatheringDatabase
{
    // GatheringItemPoint commonly lists just one representative. A live gathering object can be
    // any sibling point of the same base in this territory, e.g. 30080, 30083–30085 for base 31.
    internal static bool Matches(ExcelModule excel, GatheringNode node, uint pointId) =>
        pointId != 0 && excel.GetSheet<GatheringPoint>().TryGetRow(pointId, out var p) &&
        p.GatheringPointBase.RowId == node.BaseId && p.TerritoryType.RowId == node.TerritoryId;

    internal static GatheringEntry[] Read(ExcelModule excel)
    {
        var items = excel.GetSheet<Item>();
        var gathering = excel.GetSheet<GatheringItem>();
        var links = excel.GetSubrowSheet<GatheringItemPoint>();
        var times = excel.GetSheet<GatheringPointTransient>();
        var areas = excel.GetSheet<ExportedGatheringPoint>();
        var deliveries = ReadDeliveries(excel);
        var points = new Dictionary<uint, GatheringNode>();
        var sublimeIds = gathering.Select(r => r.SublimeVariant.RowId).Where(id => id != 0).ToHashSet();
        var seen = new HashSet<uint>();
        var entries = new List<GatheringEntry>();

        foreach (var page in excel.GetSheet<GatheringNotebookList>())
        foreach (var reference in page.GatheringItem)
        {
            // Empty slots use -1. The separate 10xxx series includes restoration, tool
            // quests and special collectables with no confirmed regular completion bit.
            var id = reference.RowId;
            if (id is 0 or >= 10000 || !seen.Add(id) || !gathering.TryGetRow(id, out var row) ||
                !items.TryGetRow(row.Item.RowId, out var item) || !links.TryGetRow(id, out var locations))
                continue;

            // Hidden items such as 292 and 387 are absent from GatheringPointBase.Item.
            // The reverse link sheet also retains both jobs and alternative timed points.
            var nodes = new List<GatheringNode>(locations.Count);
            foreach (var link in locations)
            {
                if (!points.TryGetValue(link.GatheringPoint.RowId, out var node))
                {
                    if (link.GatheringPoint.ValueNullable is not { } point ||
                        point.GatheringPointBase.ValueNullable is not { } basis ||
                        basis.GatheringType.RowId > 3 || point.TerritoryType.ValueNullable is not { } zone ||
                        zone.RowId == 0)
                        continue;

                    var type = basis.GatheringType.RowId;
                    var job = type < 2 ? GatheringJob.Miner : GatheringJob.Botanist;
                    var (kind, windows) = Schedule(times.GetRowOrDefault(point.RowId));
                    var folklore = point.GatheringSubCategory.ValueNullable;
                    node = new GatheringNode(point.RowId, basis.RowId, job, type, basis.GatheringLevel,
                        zone.RowId, zone.PlaceName.Value.Name.ExtractText(), point.PlaceName.Value.Name.ExtractText(),
                        kind, windows, checked((int)zone.ExVersion.RowId))
                    {
                        FolkloreItemId = folklore?.Item.RowId ?? 0,
                        FolkloreBook = folklore?.FolkloreBook.ExtractText() ?? "",
                        MapId = zone.Map.RowId,
                        Center = areas.TryGetRow(basis.RowId, out var center)
                            ? new Vector2(center.X, center.Y) : null,
                        MapPosition = areas.TryGetRow(basis.RowId, out var area) &&
                                      zone.Map.ValueNullable is { SizeFactor: > 0 } map
                            ? MapUtil.WorldToMap(new Vector2(area.X, area.Y), map)
                            : null,
                        // Type 5 is a legendary node. Missing metadata must not enable it.
                        FolkloreUnlocked = point.Type != 5 && (folklore?.Item.RowId ?? 0) == 0,
                    };
                    points.Add(point.RowId, node);
                }
                nodes.Add(node);
            }

            if (nodes.Count == 0)
                continue;

            deliveries.TryGetValue(item.RowId, out var delivery);
            // In this CN data, category 3 identifies delivery materials. Only use it to
            // withhold a missing mapping, never to grant access or infer a client.
            var client = delivery.Client ?? (item.IsCollectable && row.Unknown3 == 3 ? DeliveryClient.Unknown : null);
            entries.Add(new GatheringEntry(item.RowId, id, item.Name.ExtractText(),
                row.GatheringItemLevel.Value.GatheringItemLevel, row.IsHidden, item.IsCollectable,
                false, nodes.ToArray(), row.PerceptionReq)
            {
                IconId = item.Icon,
                Stars = row.GatheringItemLevel.Value.Stars,
                SublimeVariantId = row.SublimeVariant.RowId,
                Sublime = sublimeIds.Contains(id),
                IsReducible = item.AetherialReduce > 0,
                Delivery = client,
                ThirdTier = item.IsCollectable && item.AetherialReduce == 0 && nodes.All(n => n.Expansion == 5)
                    ? delivery.Tier : null,
            });
        }
        if (entries.Count == 0)
            throw new PluginMessageException("未能读取采集笔记，无法生成清单。请刷新笔记后重试。");
        return entries.OrderBy(e => e.Level).ThenBy(e => e.GatheringItemId).ToArray();
    }

    private static Dictionary<uint, (DeliveryClient Client, int? Tier)> ReadDeliveries(ExcelModule excel)
    {
        try
        {
            var clients = new Dictionary<uint, DeliveryClient>();
            foreach (var npc in excel.GetSheet<SatisfactionNpc>())
            {
                if (npc.RowId == 0) continue;
                var client = npc.QuestRequired.ValueNullable is { RowId: > 0 } quest && npc.Npc.ValueNullable is { } resident
                    ? new DeliveryClient(quest.RowId, resident.Singular.ExtractText(), quest.Name.ExtractText())
                    : DeliveryClient.Unknown;
                for (int i = 0; i < npc.SatisfactionNpcParams.Count; ++i)
                {
                    int index = npc.SatisfactionNpcParams[i].SupplyIndex;
                    if (index <= 0) continue;
                    if (!clients.TryAdd((uint)index, client) && clients[(uint)index] != client)
                        clients[(uint)index] = DeliveryClient.Unknown;
                }
            }

            // Slot 2 is the gathering request. Include the weekly pool: some items
            // (e.g. #52021) appear only in its last gathering subrow.
            return excel.GetSubrowSheet<SatisfactionSupply>()
                .SelectMany(group => group)
                .Where(row => row.Slot == 2 && row.Item.RowId != 0)
                .GroupBy(row => row.Item.RowId)
                .ToDictionary(group => group.Key, group =>
                {
                    var owners = group.Select(r => clients.GetValueOrDefault(r.RowId, DeliveryClient.Unknown)).Distinct().ToArray();
                    return (owners.Length == 1 ? owners[0] : DeliveryClient.Unknown,
                        ThirdTier(group.Select(r => (r.CollectabilityLow, r.CollectabilityMid, r.CollectabilityHigh))));
                });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // This sheet is optional. Never use partial results if it could not be read.
            return [];
        }
    }

    internal static int? ThirdTier(IEnumerable<(ushort Low, ushort Mid, ushort High)> rows)
    {
        (ushort Low, ushort Mid, ushort High)? agreed = null;
        foreach (var row in rows)
        {
            if (row.Low == 0 || row.Low >= row.Mid || row.Mid >= row.High || row.High > 1000 ||
                agreed is { } prior && prior != row)
                return null;
            agreed = row;
        }
        return agreed?.High;
    }

    private static (NodeKind, GatheringWindow[]) Schedule(GatheringPointTransient? row)
    {
        if (row is not { } data)
            return (NodeKind.Unknown, []);

        if (data.GatheringRarePopTimeTable.RowId != 0)
        {
            if (data.GatheringRarePopTimeTable.ValueNullable is not { } table)
                return (NodeKind.Unknown, []);
            var windows = new List<GatheringWindow>();
            for (int i = 0; i < table.StartTime.Count; ++i)
            {
                var start = table.StartTime[i];
                var duration = table.Duration[i];
                if (start == ushort.MaxValue || duration == 0)
                    continue;
                windows.Add(new GatheringWindow(Minutes(start), Minutes(duration)));
            }
            return windows.Count > 0 ? (NodeKind.Timed, windows.ToArray()) : (NodeKind.Unknown, []);
        }

        var from = data.EphemeralStartTime;
        var to = data.EphemeralEndTime;
        if (from == ushort.MaxValue && to == ushort.MaxValue)
            return (NodeKind.Regular, []);
        if (from == ushort.MaxValue || to == ushort.MaxValue || from == to)
            return (NodeKind.Unknown, []);

        var length = (Minutes(to) - Minutes(from) + 1440) % 1440;
        return (NodeKind.Timed, [new GatheringWindow(Minutes(from), length)]);
    }

    // HHMM durations in the rare table use 160 for 1 h + 60 min and 300 for 3 h.
    private static int Minutes(ushort value) => value / 100 * 60 + value % 100;
}
