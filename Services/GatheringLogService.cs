using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace GatheringLogHelper.Services;

internal enum GatheringJob { Miner = 16, Botanist = 17 }
internal enum NodeKind { Regular, Timed, Unknown }
internal enum FolkloreState { NotRequired, Unknown, Locked, Unlocked }

/// <summary>Minutes in one Eorzean day. Windows may span midnight.</summary>
internal readonly record struct GatheringWindow(int StartMinute, int DurationMinutes);

internal sealed record GatheringNode(
    uint PointId, uint BaseId, GatheringJob Job, uint GatheringTypeId, int Level,
    uint TerritoryId, string Territory, string Place, NodeKind Kind,
    IReadOnlyList<GatheringWindow> Windows, int Expansion = 0)
{
    public uint FolkloreItemId { get; init; }
    public string FolkloreBook { get; init; } = "";
    // A false catalog flag means a check is required, not proof that the player lacks a book.
    private readonly FolkloreState? folklore;
    public FolkloreState FolkloreStatus
    {
        get => folklore switch
        {
            FolkloreState.Unknown => FolkloreState.Unknown,
            FolkloreState.Locked when FolkloreItemId == 0 => FolkloreState.Unknown,
            _ when FolkloreItemId == 0 => FolkloreState.NotRequired,
            FolkloreState.Unlocked => FolkloreState.Unlocked,
            FolkloreState.Locked => FolkloreState.Locked,
            _ => FolkloreState.Unknown
        };
        init => folklore = value;
    }
    public bool FolkloreUnlocked
    {
        get => FolkloreStatus is FolkloreState.NotRequired or FolkloreState.Unlocked;
        init => folklore = value ? FolkloreState.Unlocked : FolkloreState.Unknown;
    }
    public string FolkloreReason => FolkloreStatus switch
    {
        FolkloreState.Locked => "传承录未解锁",
        FolkloreState.Unknown => "传承录未确认",
        _ => ""
    };
    // World X/Z coordinates in yalms. MapPosition below is in map display units.
    public Vector2? Center { get; init; }
    // Centre of the gathering area. Regular bases have several actual points.
    public Vector2? MapPosition { get; init; }
    public uint MapId { get; init; }
}

internal sealed record DeliveryClient(uint QuestId, string Name, string QuestName)
{
    internal static readonly DeliveryClient Unknown = new(0, "未确认", "");
    internal string? QuestWikiUrl => QuestId == 0 || string.IsNullOrWhiteSpace(QuestName) ? null
        : "https://ff14.huijiwiki.com/wiki/" + Uri.EscapeDataString("任务:" + QuestName);
}

internal sealed record GatheringEntry(
    uint ItemId, uint GatheringItemId, string Name, int Level, bool Hidden, bool Collectable,
    bool Gathered, IReadOnlyList<GatheringNode> Nodes, uint RequiredPerception = 0)
{
    public uint IconId { get; init; }
    public int Stars { get; init; }
    public uint SublimeVariantId { get; init; } // GatheringItem ID, not inventory Item ID.
    public bool Sublime { get; init; }
    public int? ThirdTier { get; init; } // Verified 7.x custom delivery threshold, if available.
    public bool IsReducible { get; init; }
    public DeliveryClient? Delivery { get; init; }
    public bool? DeliveryUnlocked { get; init; }
    public bool DeliveryReady => Delivery == null || DeliveryUnlocked == true;
    public string DeliveryReason => DeliveryReady ? "" :
        DeliveryUnlocked == false ? "老主顾未解锁" : "老主顾未确认";

    // Job is only a representative for shared items. Use Nodes to plan an actual route.
    public GatheringJob Job => Nodes[0].Job;
    public bool Shared => Nodes.Any(n => n.Job != Job);
    public bool IsAvailableTo(GatheringJob job) => Nodes.Any(n => n.Job == job);
    public NodeKind Kind => Nodes.Any(n => n.Kind == NodeKind.Regular) ? NodeKind.Regular :
        Nodes.Any(n => n.Kind == NodeKind.Timed) ? NodeKind.Timed : NodeKind.Unknown;
}

/// <summary>Read only on the framework thread after login. Never cache a character's flags.</summary>
internal sealed class GatheringLogService(IDataManager data)
{
    private GatheringEntry[]? catalog;
    private HashSet<uint>? validIds;

    private GatheringEntry[] Catalog => catalog ??= GatheringDatabase.Read(data.Excel);

    public bool IsFolkloreUnlocked(GatheringNode node, IUnlockState unlocks) =>
        ReadFolklore(node, unlocks) is FolkloreState.NotRequired or FolkloreState.Unlocked;

    private FolkloreState ReadFolklore(GatheringNode node, IUnlockState unlocks)
    {
        if (node.FolkloreItemId == 0) return node.FolkloreStatus;
        if (!data.GetExcelSheet<Item>().TryGetRow(node.FolkloreItemId, out var tome) ||
            tome.ItemAction.ValueNullable is not { } action || action.Data.Count == 0 ||
            action.Data[0] == 0 ||
            !data.GetExcelSheet<GatheringSubCategory>().TryGetRow(action.Data[0], out var category))
            return FolkloreState.Unknown;

        // For action 4107 Dalamud calls PlayerState.IsFolkloreBookUnlocked with Data[0].
        // This is the canonical subcategory of the book. Division is shared across jobs.
        return CheckTome(node, action.Action.RowId, category.Item.RowId, category.ClassJob.RowId,
            () => unlocks.IsItemUnlockable(tome) ? unlocks.IsItemUnlocked(tome) : null);
    }

    internal static FolkloreState CheckTome(GatheringNode node, uint actionId, uint categoryBook,
        uint categoryJob, Func<bool?> read)
    {
        if (node.FolkloreItemId == 0 || actionId != 4107 || categoryBook != node.FolkloreItemId ||
            categoryJob != (uint)node.Job) return FolkloreState.Unknown;
        try
        {
            return read() switch
            {
                true => FolkloreState.Unlocked,
                false => FolkloreState.Locked,
                null => FolkloreState.Unknown
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException or KeyNotFoundException)
        {
            return FolkloreState.Unknown;
        }
    }

    public IReadOnlyList<GatheringEntry> Scan(IUnlockState unlocks, IReadOnlyList<GatheringEntry> previous)
    {
        EnsureReady();
        return RefreshSnapshot(previous.Count == 0 ? Catalog : previous,
            static id => QuestManager.IsGatheringItemGathered(checked((ushort)id)),
            node => ReadFolklore(node, unlocks),
            id => data.GetExcelSheet<Quest>().TryGetRow(id, out var quest) ? unlocks.IsQuestCompleted(quest) : null);
    }

    // Never mutate a route's original entries. The UI can reuse derived lists
    // until a live log bit or a tome state actually changes.
    internal static IReadOnlyList<GatheringEntry> RefreshSnapshot(IReadOnlyList<GatheringEntry> previous,
        Func<uint, bool> isGathered, Func<GatheringNode, FolkloreState> readFolklore,
        Func<uint, bool?>? questComplete = null)
    {
        var quests = new Dictionary<uint, bool?>(12);
        var books = new Dictionary<(uint, GatheringJob), FolkloreState>(24);
        GatheringEntry[]? result = null;
        for (int i = 0; i < previous.Count; ++i)
        {
            var entry = previous[i];
            GatheringNode[]? updated = null;
            for (int j = 0; j < entry.Nodes.Count; ++j)
            {
                var node = entry.Nodes[j];
                if (node.FolkloreItemId == 0)
                    continue;
                var key = (node.FolkloreItemId, node.Job);
                if (!books.TryGetValue(key, out var state))
                    books[key] = state = readFolklore(node);
                if (state == node.FolkloreStatus) continue;
                updated ??= entry.Nodes.ToArray();
                updated[j] = node with { FolkloreStatus = state };
            }
            bool gathered = isGathered(entry.GatheringItemId);
            bool? unlocked = null;
            if (entry.Delivery is { QuestId: > 0 } client && !quests.TryGetValue(client.QuestId, out unlocked))
            {
                try { unlocked = questComplete?.Invoke(client.QuestId); }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException or KeyNotFoundException)
                { unlocked = null; }
                quests[client.QuestId] = unlocked;
            }
            if (updated == null && gathered == entry.Gathered && unlocked == entry.DeliveryUnlocked) continue;
            result ??= previous.ToArray();
            result[i] = entry with { Nodes = updated ?? entry.Nodes, Gathered = gathered, DeliveryUnlocked = unlocked };
        }
        return result ?? previous;
    }

    public bool IsGathered(uint gatheringItemId)
    {
        validIds ??= Catalog.Select(e => e.GatheringItemId).ToHashSet();
        if (!validIds.Contains(gatheringItemId))
            throw new PluginMessageException("无法在采集笔记中找到此物品，已停止。请刷新笔记后重试。",
                new ArgumentOutOfRangeException(nameof(gatheringItemId), gatheringItemId, "该采集条目不在可查询的笔记中。"));
        EnsureReady();
        return QuestManager.IsGatheringItemGathered(checked((ushort)gatheringItemId));
    }

    private static unsafe void EnsureReady()
    {
        var player = PlayerState.Instance();
        if (player == null || !player->IsLoaded || player->ContentId == 0 || QuestManager.Instance() == null)
            throw new PluginMessageException("采集笔记正在加载，请稍候。");
    }
}
