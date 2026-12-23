using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Services;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private sealed record UnlockRow(uint Id, string Name, bool? Unlocked, GatheringJob? Job = null, DeliveryClient? Client = null);
    private sealed record UnlockGroup(GatheringJob? Job, string Heading, UnlockRow[] Rows);
    private sealed record UnlockSection(string Heading, UnlockGroup[] Groups, bool HasUnavailable, string? MissingHint);
    private sealed record UnlockSnapshot(IReadOnlyList<GatheringEntry> Source, UnlockSection Tomes, UnlockSection Clients);
    private UnlockSnapshot? unlockSnapshot;

    private static UnlockSnapshot SummarizeUnlocks(IReadOnlyList<GatheringEntry> entries)
    {
        // A shared material can have nodes for both jobs. Count books, not materials
        // or locations. Missing metadata on a legendary node isn't a new book.
        var books = new Dictionary<uint, UnlockRow>();
        var clients = new Dictionary<uint, UnlockRow>();
        bool missingBook = false, missingClient = false;
        foreach (var entry in entries)
        {
            missingClient |= entry.Delivery is { QuestId: 0 };
            if (entry.Delivery is { QuestId: > 0 } client && !clients.ContainsKey(client.QuestId))
            {
                string name = client.QuestName.Length > 0 ? client.QuestName : $"老主顾任务 #{client.QuestId}";
                clients.Add(client.QuestId, new(client.QuestId, name, entry.DeliveryUnlocked, Client: client));
            }
            foreach (var node in entry.Nodes)
            {
                uint id = node.FolkloreItemId;
                if (id == 0)
                {
                    missingBook |= node.FolkloreStatus == FolkloreState.Unknown;
                    continue;
                }
                if (books.ContainsKey(id)) continue;
                string name = node.FolkloreBook.Length > 0 ? node.FolkloreBook : $"传承录 #{id}";
                bool? unlocked = node.FolkloreStatus switch
                {
                    FolkloreState.Unlocked => true,
                    FolkloreState.Locked => false,
                    _ => null
                };
                books.Add(id, new(id, name, unlocked, node.Job));
            }
        }
        return new(entries,
            SummarizeSection("传承录", books.Values, missingBook ? "部分采集点缺少对应的传承录信息，暂不计入总数。" : null),
            SummarizeSection("老主顾", clients.Values, missingClient ? "部分采集物缺少对应的老主顾任务信息，暂不计入总数。" : null));
    }

    private static UnlockSection SummarizeSection(string title, IReadOnlyCollection<UnlockRow> items, string? missing)
    {
        if (items.Count == 0)
            return new(missing != null ? $"{title} · 未确认，缺少对应信息" : $"{title} · 暂无数据", [], false, missing);

        var groups = items.GroupBy(row => row.Job).OrderBy(g => g.Key).Select(group =>
        {
            var rows = group.OrderBy(row => row.Unlocked == true).ThenBy(row => row.Id).ToArray();
            string label = group.Key is { } job ? $"{JobName(job)} {rows.Count(r => r.Unlocked == true)} / {rows.Length}" : "";
            return new UnlockGroup(group.Key, label, rows);
        }).ToArray();
        int locked = items.Count(row => row.Unlocked == false);
        int unknown = items.Count(row => row.Unlocked == null);
        string heading = $"{title} · 已解锁 {items.Count - locked - unknown} / {items.Count}";
        if (locked > 0) heading += $" · 未解锁 {locked}";
        if (unknown > 0) heading += $" · 未确认 {unknown}";
        else if (missing != null) heading += " · 部分未确认";
        return new(heading + "###unlock-" + title, groups, locked + unknown > 0 || missing != null, missing);
    }

    private void FolkloreCheck()
    {
        // GatheringLogService replaces the immutable snapshot on an unlock change.
        if (unlockSnapshot == null || !ReferenceEquals(unlockSnapshot.Source, run.Entries))
            unlockSnapshot = SummarizeUnlocks(run.Entries);
        DrawUnlockSection(unlockSnapshot.Tomes, "##folklore-details", "展开查看采矿工和园艺工的全部传承录。");
        DrawUnlockSection(unlockSnapshot.Clients, "##delivery-details", "展开查看老主顾解锁任务。");
        if (unlockSnapshot.Tomes.HasUnavailable || unlockSnapshot.Clients.HasUnavailable)
            ImGui.TextWrapped("未解锁或未确认的素材会自动跳过，不影响其他采集。解锁后点「重新检查」。");
    }

    private void DrawUnlockSection(UnlockSection summary, string id, string tip)
    {
        if (summary.Groups.Length == 0)
        {
            Icon(FA.InfoCircle, Dim);
            ImGui.SameLine();
            ImGui.TextColored(summary.MissingHint != null ? Warn : Dim, summary.Heading);
            return;
        }

        if (!ImGui.CollapsingHeader(summary.Heading))
        {
            Tip(tip);
            return;
        }
        if (summary.MissingHint != null) ImGui.TextWrapped(summary.MissingHint);

        bool wide = summary.Groups.Length > 1 && ImGui.GetContentRegionAvail().X >= 800 * U;
        if (!ImGui.BeginTable(id, wide ? 2 : 1, ImGuiTableFlags.SizingStretchSame)) return;
        try
        {
            foreach (var group in summary.Groups)
            {
                ImGui.TableNextColumn();
                if (group.Job is { } job) ImGui.TextColored(JobColor(job), group.Heading);
                foreach (var row in group.Rows)
                {
                    var pos = ImGui.GetCursorScreenPos();
                    float width = ImGui.GetContentRegionAvail().X - (wide && group == summary.Groups[0] ? 16 * U : 0);
                    float textWidth = width - (row.Unlocked == true ? 0 : 72 * U);
                    if (row.Client is { QuestName.Length: > 0 } client)
                        QuestLink(client, textWidth);
                    else
                    {
                        ImGui.Dummy(new Vector2(width, 17 * U));
                        if (!ImGui.IsItemVisible()) continue;
                        Label(pos, row.Name, row.Unlocked == true ? Muted : Text, 17, textWidth);
                        if (ImGui.IsItemHovered()) Tip($"{row.Name} · #{row.Id}");
                    }
                    if (row.Unlocked != true)
                        EndLabel(pos + new Vector2(width, 0), row.Unlocked == false ? "未解锁" : "未确认",
                            row.Unlocked == false ? Warn : Bad);
                }
            }
        }
        finally { ImGui.EndTable(); }
    }

    private void QuestLink(DeliveryClient client, float width)
    {
        string title = Fit(client.QuestName, width, 17);
        if (title.Length == 0) { ImGui.Dummy(V(0, 17)); return; }
        var at = ImGui.GetCursorScreenPos();
        var size = new Vector2(Measure(title), 17 * U);
        if (ImGui.InvisibleButton($"##quest-{client.QuestId}", size) && client.QuestWikiUrl is { } url)
            Dalamud.Utility.Util.OpenLink(url);
        bool hovered = ImGui.IsItemHovered();
        Label(at, title, hovered ? Text : Rgb(0x88c4ef));
        if (!hovered) return;
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        DrawList.AddLine(at + new Vector2(0, size.Y), at + size, Col(Text));
        Tip($"「{client.QuestName}」 · #{client.QuestId}\n点击在浏览器中打开灰机 Wiki");
    }
}
