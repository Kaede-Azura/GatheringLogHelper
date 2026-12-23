using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using Fa = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    // Browsing is independent of the goal being run. Rebuild only on a scan or filter change.
    private sealed class NotebookView
    {
        public string Search = "";
        public int Status, Job, Time, Kind, Folklore, Version, Sort = 1;
        public bool Exclusive, Descending = true, CustomOnly, IgnoredOnly, ResetScroll;
        public uint Selected;
        public IReadOnlyList<GatheringEntry>? Last;
        public readonly int[] Counts = new int[7];
        public readonly List<(GatheringEntry Entry, GatheringNode Point)> Rows = [];

        public void Refresh()
        {
            Last = null;
            ResetScroll = true;
        }

        public void Update(IReadOnlyList<GatheringEntry> log, Preferences p)
        {
            if (ReferenceEquals(Last, log)) return;
            Last = log;
            Rows.Clear();
            Array.Clear(Counts);
            var query = Search.Trim();
            foreach (var e in log)
            {
                if (Status != 2 && e.Gathered != (Status == 1) || Job == 3 && !e.Shared || Exclusive && e.Shared ||
                    CustomOnly && !p.Custom.Contains(e.ItemId) || IgnoredOnly && !p.Ignored.Contains(e.ItemId) ||
                    Kind != 0 && Kind != ItemKind(e)) continue;
                bool itemMatches = query.Length == 0 || e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    e.ItemId.ToString().StartsWith(query, StringComparison.Ordinal);

                // Count distinct items in each matching version, including alternate locations.
                int mask = 0;
                GatheringNode? point = null;
                foreach (var n in e.Nodes)
                {
                    if (Job == 1 && n.Job != GatheringJob.Miner || Job == 2 && n.Job != GatheringJob.Botanist ||
                        Time == 1 && n.Kind != NodeKind.Regular || Time == 2 && n.Kind != NodeKind.Timed ||
                        !itemMatches && !n.FolkloreBook.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        Folklore == 1 && n.FolkloreStatus != FolkloreState.Locked ||
                        Folklore == 2 && n.FolkloreStatus != FolkloreState.Unknown ||
                        Folklore == 3 && n.FolkloreStatus != FolkloreState.Unlocked) continue;
                    if (n.Expansion is >= 0 and < 6) mask |= 1 << n.Expansion;
                    if ((Version == 0 || Version == n.Expansion + 1) &&
                        (point == null || !point.FolkloreUnlocked && n.FolkloreUnlocked)) point = n;
                }
                if (mask == 0 && point == null) continue;
                Counts[0]++;
                for (int i = 1; i < Counts.Length; ++i)
                    if ((mask & (1 << (i - 1))) != 0) Counts[i]++;
                if (point != null) Rows.Add((e, point));
            }
            if (Selected != 0 && Rows.All(row => row.Entry.ItemId != Selected)) Selected = 0;
            Rows.Sort((a, b) =>
            {
                int order = Sort switch
                {
                    0 => string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.CurrentCulture),
                    2 => (a.Point.Territory, a.Point.Place).CompareTo((b.Point.Territory, b.Point.Place)),
                    _ => (a.Entry.Level, a.Entry.Stars).CompareTo((b.Entry.Level, b.Entry.Stars))
                };
                return order == 0 ? a.Entry.ItemId.CompareTo(b.Entry.ItemId) : Descending ? -order : order;
            });
        }
    }

    private NotebookView book = new();
    private readonly Dictionary<GatheringJob, int> selectedTier = [];
    private static readonly string[] KindLabels = ["不限类型", "普通", "隐藏", "收藏品", "升华"];
    private static readonly string[] TomeLabels = ["不限", "未解锁", "未确认", "已解锁"];
    private static int ItemKind(GatheringEntry e) => e.Sublime ? 4 : e.Collectable ? 3 : e.Hidden ? 2 : 1;
    private string bookNotice = "";
    private long noticeUntil;

    // Equal-sized edits made between visits to a page must invalidate its cached result too.
    private void NotebookListsChanged(bool ignoredChanged = false)
    {
        if (book.CustomOnly || book.IgnoredOnly && ignoredChanged) book.Last = null;
        maskEntries = null;
        if (ignoredChanged) candidateLog = null;
        Changed();
    }

    private void BookCopy(string text, string message)
    {
        if (text.Length != 0) ImGui.SetClipboardText(text);
        bookNotice = message;
        noticeUntil = Environment.TickCount64 + 2200;
    }

    private void Notebook(Preferences p)
    {
        var width = ImGui.GetContentRegionAvail().X;
        Header("采集笔记");
        var canChoose = p.Custom.Count > 0;
        var actionsWidth = (canChoose ? 301 : 134) * U;
        if (width >= actionsWidth + 148 * U)
            ImGui.SameLine(ImGui.GetCursorPosX() + width - actionsWidth);
        if (canChoose)
        {
            bool current = p.Goal == GoalMode.Custom;
            ImGui.BeginDisabled(run.Active || current);
            if (Button($"{(current ? "当前目标" : "采集自选清单")} · {p.Custom.Count}", true, 158 * U))
            {
                p.Goal = GoalMode.Custom;
                Changed();
            }
            ImGui.EndDisabled();
            Tip("将自选清单设为目标，仅采集其中未登记的物品。");
            ImGui.SameLine(0, 9 * U);
        }
        bool notice = Environment.TickCount64 < noticeUntil;
        if (Button(notice ? bookNotice : "复制 GBR 清单", false, 134 * U))
        {
            book.Update(run.Entries, p);
            var ids = book.Rows.Where(r => r.Point.FolkloreUnlocked && r.Entry.DeliveryReady && !r.Entry.Gathered && !p.Ignored.Contains(r.Entry.ItemId))
                .Select(r => Routes.NavigationId(r.Entry, run.Entries))
                .Where(i => i != 0 && !p.Ignored.Contains(i)).Distinct().ToArray();
            if (ids.Length == 0) BookCopy("", "无可导出项");
            else BookCopy(ListExport.Encode(ids), $"已复制 {ids.Length} 种");
        }
        Tip("仅导出未登记且未忽略的物品，跳过传承录或老主顾未解锁、未确认的目标。\n每种 1 个，升华素材会替换为对应的不定性原料。");

        NotebookFilters(width, p);
        book.Update(run.Entries, p);
        NotebookVersions(width, p);
        var selected = book.Selected == 0 ? null : run.Entries.FirstOrDefault(e => e.ItemId == book.Selected);
        var size = ImGui.GetContentRegionAvail();
        float height = Math.Max(170 * U, size.Y);
        bool split = selected != null && size.X >= 610 * U;
        float listWidth = split ? size.X - 265 * U : size.X;
        if (split || selected == null)
        {
            if (ImGui.BeginChild("##notebook", new Vector2(listWidth, height)))
                NotebookList(p);
            ImGui.EndChild();
        }
        if (selected == null) return;
        if (split) ImGui.SameLine(0, 10 * U);
        ImGui.PushID((nint)selected.ItemId);
        if (ImGui.BeginChild("##inspector", new Vector2(0, height))) Inspector(p, selected);
        ImGui.EndChild();
        ImGui.PopID();
    }

    private void NotebookFilters(float width, Preferences p)
    {
        bool wrap = width < 625 * U;
        ImGui.SetNextItemWidth(wrap ? width : width - 470 * U);
        if (ImGui.InputTextWithHint("##notebookSearch", "名称、ID 或传承录", ref book.Search, 100)) book.Refresh();
        if (!wrap) ImGui.SameLine(0, 8 * U);
        if (Segments("reg", ref book.Status, ["未登记", "已登记", "全部"], 182 * U)) book.Refresh();
        if (width >= 377 * U) ImGui.SameLine(0, 8 * U);
        if (Segments("job", ref book.Job, ["全部", "采矿", "园艺", "共享"], 180 * U))
        {
            if (book.Job == 3) book.Exclusive = false;
            book.Refresh();
        }
        if (width >= 470 * U) ImGui.SameLine(0, 8 * U);
        int extra = (book.Time > 0 ? 1 : 0) + (book.Kind > 0 ? 1 : 0) + (book.Exclusive ? 1 : 0) +
                    (book.CustomOnly || book.IgnoredOnly ? 1 : 0) + (book.Folklore > 0 ? 1 : 0);
        if (Button(extra > 0 ? $"筛选 · {extra}" : "筛选", extra > 0, 84 * U)) ImGui.OpenPopup("##more");
        if (!ImGui.BeginPopup("##more")) return;
        bool dirty = Select("采集时间", ref book.Time, ["不限时间", "常驻", "限时"], 135 * U);
        dirty |= Select("素材类型", ref book.Kind, KindLabels, 135 * U);
        dirty |= Select("传承录", ref book.Folklore, TomeLabels, 135 * U);
        Tip("按采集点筛选。「未确认」表示暂未确认传承录解锁状态，规划路线时会先跳过。");
        if (ImGui.Checkbox("仅职业专属", ref book.Exclusive))
        {
            if (book.Job == 3) book.Job = 0;
            dirty = true;
        }
        if (ImGui.Checkbox("仅自选清单", ref book.CustomOnly))
        {
            book.IgnoredOnly = false;
            dirty = true;
        }
        if (ImGui.Checkbox("仅已忽略", ref book.IgnoredOnly))
        {
            book.CustomOnly = false;
            dirty = true;
        }
        if (dirty) book.Refresh();
        ImGui.Separator();
        book.Update(run.Entries, p);
        ImGui.BeginDisabled(run.Active || book.Rows.Count == 0 || book.Status == 1 || book.IgnoredOnly);
        if (ImGui.MenuItem("将筛选结果加入自选"))
        {
            int before = p.Custom.Count;
            foreach (var (e, point) in book.Rows)
                if (point.FolkloreUnlocked && !e.Gathered && EntryBlock(e, p) == null) p.Custom.Add(e.ItemId);
            int added = p.Custom.Count - before;
            if (added > 0) NotebookListsChanged();
            BookCopy("", added == 0 ? "无新增素材" : $"已加入 {added} 种");
        }
        ImGui.EndDisabled();
        Tip("仅添加未登记、未忽略且满足采集条件的物品，不覆盖已有自选。");
        if (ImGui.MenuItem("重置筛选")) book = new() { ResetScroll = true };
        ImGui.EndPopup();
    }

    private bool Segments(string id, ref int selected, string[] labels, float width)
    {
        bool changed = false;
        ImGui.PushID(id);
        float part = (width - (labels.Length - 1) * 2 * U) / labels.Length;
        for (int i = 0; i < labels.Length; i++)
        {
            if (i != 0) ImGui.SameLine(0, 2 * U);
            var at = ImGui.GetCursorScreenPos();
            var size = new Vector2(part, 30 * U);
            var center = at + size / 2;
            if (ImGui.InvisibleButton(labels[i], size)) { selected = i; changed = true; }
            bool hot = ImGui.IsItemHovered();
            var ink = selected == i ? Accent : hot ? Text : Muted;
            DrawList.AddRectFilled(at, at + size, Col(selected == i ? Tint : hot ? Hover : Panel), 5 * U);
            if (id == "job" && i != 0)
            {
                if (i == 3) Glyph(center, Fa.Link, ink, 14);
                else JobGlyph(center, i == 1 ? GatheringJob.Miner : GatheringJob.Botanist, ink);
                Tip(labels[i]);
            }
            else Middle(center, labels[i], ink, 15);
        }
        ImGui.PopID();
        return changed;
    }

    private void NotebookVersions(float width, Preferences p)
    {
        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var part = width / book.Counts.Length;
        float h = 32 * U;
        draw.AddLine(pos + new Vector2(0, h), pos + new Vector2(width, h), Col(Border));
        for (int k = 0; k < book.Counts.Length; ++k)
        {
            int v = k == 0 ? 0 : book.Counts.Length - k;
            if (k != 0) ImGui.SameLine(0, 0);
            if (ImGui.InvisibleButton($"##ver{v}", new Vector2(part, h)))
            {
                book.Version = v;
                book.Refresh();
                book.Update(run.Entries, p);
            }
            bool active = book.Version == v;
            var name = v == 0 ? "全部" : $"{v + 1}.0";
            var count = book.Counts[v].ToString();
            bool showCount = part > 78 * U;
            float title = ImGui.CalcTextSize(name).X;
            float full = title + (showCount ? 5 * U + ImGui.CalcTextSize(count).X : 0);
            Vector2 pt = pos + new Vector2(k * part + (part - full) / 2, 6 * U);
            draw.AddText(pt, Col(active ? Accent : ImGui.IsItemHovered() ? Text : Muted), name);
            if (showCount) draw.AddText(pt + new Vector2(title + 5 * U, 0), Col(active ? Accent : Dim), count);
            if (active) draw.AddLine(pos + new Vector2(k * part + 6 * U, h),
                pos + new Vector2((k + 1) * part - 6 * U, h), Col(Accent), 2 * U);
            Tip($"{name} · {count} 种素材。跨版本物品会出现在每个相关版本。");
        }
    }

    private static string TimesAt(GatheringNode n, bool compact = false)
    {
        if (n.Kind != NodeKind.Timed) return n.Kind == NodeKind.Regular ? "常驻" : "时间未知";
        string Format(int m) => compact && m % 60 == 0 ? $"{m / 60 % 24:00}" : Clock(m);
        return string.Join(" / ", n.Windows.Select(w => $"{Format(w.StartMinute)}–{Format(w.StartMinute + w.DurationMinutes)}"));
    }

    private static string LocationOf(GatheringNode node) =>
        string.IsNullOrWhiteSpace(node.Place) || node.Territory == node.Place
            ? node.Territory : $"{node.Territory} · {node.Place}";

    private void OpenMap(GatheringNode node)
    {
        if (node.MapPosition is not { } pos || node.MapId == 0 || gui == null) return;
        if (!gui.OpenMapWithMapLink(new MapLinkPayload(node.TerritoryId, node.MapId, pos.X, pos.Y)))
            BookCopy("", "未能打开地图");
    }

    private void NotebookList(Preferences p)
    {
        var width = ImGui.GetContentRegionAvail().X - 12 * U;
        bool times = width > 545 * U;
        bool location = width > 370 * U;
        var timeX = width - (times ? 134 : 28) * U;
        var placeX = location ? timeX - Math.Min(256 * U, (timeX - 120 * U) * .46f) : timeX;
        float levelX = placeX - 58 * U, jobX = levelX - 25 * U;
        var head = ImGui.GetCursorScreenPos();
        void SortAt(int index, string label, float x)
        {
            ImGui.SetCursorScreenPos(head + new Vector2(x, 0));
            if (ImGui.InvisibleButton($"##sort{index}", V(56, 22)))
            {
                book.Descending = index == book.Sort ? !book.Descending : index == 1;
                book.Sort = index;
                book.Refresh();
            }
            var color = ImGui.IsItemHovered() || book.Sort == index ? Text : Dim;
            Label(head + new Vector2(x, 3 * U), label, color, 14);
            if (book.Sort == index)
                Glyph(head + new Vector2(x + Measure(label, 14) + 9 * U, 11 * U),
                    book.Descending ? Fa.CaretDown : Fa.CaretUp, color, 12);
        }
        SortAt(0, "名称", 49 * U);
        SortAt(1, "等级", levelX);
        if (location) SortAt(2, "采集点", placeX);
        if (times) Label(head + new Vector2(timeX, 3 * U), "时间 (ET)", Dim, 14);
        ImGui.SetCursorScreenPos(head + V(0, 26));

        if (ImGui.BeginChild("##rows", Vector2.Zero, false, ImGuiWindowFlags.AlwaysVerticalScrollbar))
        {
            if (book.ResetScroll) { ImGui.SetScrollY(0); book.ResetScroll = false; }
            if (book.Rows.Count == 0)
            {
                ImGui.Dummy(V(1, 20));
                Middle(ImGui.GetCursorScreenPos() + new Vector2(width / 2, 0), "没有符合条件的素材", Muted, 16);
                ImGui.Dummy(V(1, 10));
                ImGui.SetCursorPosX(Math.Max(0, width / 2 - 52 * U));
                if (Button("重置筛选", false, 104 * U)) book = new();
            }
            // Keep fixed row heights and request textures only for the visible rows.
            float rowH = 36 * U;
            int first = Math.Clamp((int)(ImGui.GetScrollY() / rowH) - 1, 0, book.Rows.Count);
            int last = Math.Min(book.Rows.Count, first + 3 + (int)(ImGui.GetWindowHeight() / rowH));
            var origin = ImGui.GetCursorScreenPos();
            for (int i = first; i < last; i++)
            {
                var (e, n) = book.Rows[i];
                Vector2 pos = origin + new Vector2(0, i * rowH);
                ImGui.SetCursorScreenPos(pos);
                ImGui.PushID((nint)e.ItemId);
                if (ImGui.InvisibleButton("##entry", new Vector2(width, rowH)))
                    book.Selected = book.Selected == e.ItemId ? 0 : e.ItemId;
                bool hot = ImGui.IsItemHovered();
                if (hot)
                {
                    string tome = n.FolkloreStatus == FolkloreState.NotRequired ? "" : $"\n{TomeText(n)}";
                    string? block = e.Gathered ? null : EntryBlock(e, p);
                    string reason = block == null || block == n.FolkloreReason ? "" : $"\n{block}";
                    Tip($"{e.Name}  #{e.ItemId}  ·  {KindLabels[ItemKind(e)]}\n{LocationOf(n)}  ·  {TimesAt(n)}{tome}{reason}\n单击查看详情，右键打开菜单");
                }
                if (ImGui.BeginPopupContextItem("##entryMenu"))
                {
                    ImGui.TextColored(Muted, e.Name);
                    EntryActions(e, p, true);
                    if (ImGui.MenuItem("复制名称")) BookCopy(e.Name, "已复制名称");
                    ImGui.EndPopup();
                }
                if (hot || book.Selected == e.ItemId)
                    DrawList.AddRectFilled(pos, pos + new Vector2(width, rowH), Col(book.Selected == e.ItemId ? Tint : Hover), 5 * U);
                var mark=pos+V(2,14);
                if(e.Gathered) DrawList.AddRectFilled(mark,mark+V(8,8),Col(e.Shared?FieldColor(2):JobColor(n.Job)));
                else DrawList.AddRect(mark,mark+V(8,8),Col(Dim));
                ItemAt(pos + V(16, 5), e, 26 * U);
                int kind = ItemKind(e);
                float maxName = jobX - (kind == 1 ? 64 : 83) * U;
                Label(pos + V(49, 10), e.Name, e.Gathered ? Muted : Text, 16, maxName);
                if (kind != 1)
                    Glyph(pos + new Vector2(60 * U + Math.Min(Measure(e.Name, 16), maxName), rowH / 2),
                        kind == 2 ? Fa.EyeSlash : kind == 3 ? Fa.Award : Fa.WandMagicSparkles, Dim, 12);
                var jobPos = pos + new Vector2(jobX, rowH / 2);
                if (e.Shared) Glyph(jobPos, Fa.Link, Dim, 14);
                else JobGlyph(jobPos, n.Job, JobColor(n.Job));
                Label(pos + new Vector2(levelX, 10 * U), e.Stars > 0 ? $"{e.Level} {e.Stars}★" : $"{e.Level}", Muted, 14, 55 * U);
                if (location)
                {
                    var suffix = e.Nodes.Count > 1 ? $" +{e.Nodes.Count - 1}" : "";
                    var place = Fit(LocationOf(n), timeX - placeX - 10 * U - Measure(suffix, 14), 14);
                    Label(pos + new Vector2(placeX, 10 * U), place + suffix, Muted, 14);
                }
                if (times) Label(pos + new Vector2(timeX, 10 * U), TimesAt(n, true),
                    n.Kind == NodeKind.Timed ? Text : Dim, 14, 106 * U);
                bool chosen = p.Custom.Contains(e.ItemId), ignored = p.Ignored.Contains(e.ItemId);
                if (!ignored && (!n.FolkloreUnlocked || !e.DeliveryReady && !e.Gathered))
                    Glyph(pos + new Vector2(width - 13 * U, rowH / 2),
                        n.FolkloreStatus == FolkloreState.Locked || e.DeliveryUnlocked == false ? Fa.Lock : Fa.QuestionCircle, Warn, 14);
                else if (chosen || ignored || e.Gathered)
                    Glyph(pos + new Vector2(width - 13 * U, rowH / 2),
                        ignored ? Fa.Ban : e.Gathered ? Fa.Check : Fa.ClipboardCheck, chosen && !e.Gathered ? Accent : Dim, 14);
                ImGui.PopID();
            }
            if (book.Rows.Count != 0)
            {
                ImGui.SetCursorScreenPos(origin + new Vector2(0, rowH * book.Rows.Count));
                ImGui.Dummy(Vector2.One);
            }
        }
        ImGui.EndChild();
    }

    private static string TomeText(GatheringNode n)
    {
        string book = n.FolkloreBook.Length > 0 ? n.FolkloreBook :
            n.FolkloreItemId == 0 ? "缺少采集点传承录信息" : $"传承录 #{n.FolkloreItemId}";
        return $"{(n.FolkloreUnlocked ? "已解锁" : n.FolkloreReason)} · {book}";
    }

    private string? EntryBlock(GatheringEntry e, Preferences p)
    {
        if (p.Ignored.Contains(e.ItemId)) return "已忽略此素材";
        if (e.Sublime)
        {
            var source = Routes.NavigationId(e, run.Entries);
            if (source == 0) return "未找到不定性原料";
            if (p.Ignored.Contains(source)) return "原料已被忽略";
        }
        if (!e.DeliveryReady) return e.DeliveryReason;
        if (!e.Nodes.Any(n => n.FolkloreUnlocked))
            return e.Nodes.Any(n => n.FolkloreStatus == FolkloreState.Unknown) ? "传承录未确认" : "传承录未解锁";
        if (run.World is not { } world) return "角色数据尚未加载";
        if (!e.Nodes.Any(n => n.FolkloreUnlocked && world.Level(n.Job) >= e.Level)) return "等级不足";
        if (e.Collectable && !e.Nodes.Any(n => n.FolkloreUnlocked && world.Level(n.Job) >= e.Level && world.CanCollect(n.Job)))
            return "未解锁收藏品";
        if (!world.ChangingEquipment && e.RequiredPerception > world.Perception && e.Nodes.All(n => !n.FolkloreUnlocked || n.Job == world.Job))
            return "鉴别力不足";
        return e.Nodes.Any(n => world.CanPlan(e, n)) ? null : "没有可用采集点";
    }

    private void EntryActions(GatheringEntry e, Preferences p, bool menu)
    {
        bool ActionButton(string label, bool primary = false) => menu
            ? ImGui.MenuItem(label) : Button(label, primary, ImGui.GetContentRegionAvail().X);
        bool chosen = p.Custom.Contains(e.ItemId), ignored = p.Ignored.Contains(e.ItemId);
        ImGui.BeginDisabled(run.Active);
        if (!e.Gathered || chosen)
        {
            var reason = chosen ? null : EntryBlock(e, p);
            ImGui.BeginDisabled(reason != null);
            if (ActionButton(chosen ? "移出自选清单" : reason ?? "加入自选清单", !chosen && reason == null))
            {
                if (chosen) p.Custom.Remove(e.ItemId);
                else p.Custom.Add(e.ItemId);
                NotebookListsChanged();
            }
            ImGui.EndDisabled();
            if (run.Active) Tip("停止采集后可编辑自选清单。");
        }
        if (!e.Gathered || ignored || e.SublimeVariantId != 0)
        {
            if (ActionButton(ignored ? "取消忽略" : "规划时忽略"))
            {
                if (ignored) p.Ignored.Remove(e.ItemId);
                else
                {
                    p.Ignored.Add(e.ItemId);
                    p.Custom.Remove(e.ItemId);
                }
                NotebookListsChanged(ignoredChanged: true);
            }
            Tip(e.SublimeVariantId == 0 ? "忽略后不再安排采集此物品。" : "忽略不定性原料后，对应的升华素材也会一并跳过。");
        }
        if (menu && ImGui.MenuItem(p.Protected.Contains(e.ItemId) ? "取消背包保护" : "加入背包保护"))
        {
            ResetPermissions();
            if (!p.Protected.Remove(e.ItemId)) p.Protected.Add(e.ItemId);
            Changed();
        }
        ImGui.EndDisabled();
    }

    private void Inspector(Preferences p, GatheringEntry e)
    {
        var at = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        DrawList.AddLine(at, at + new Vector2(0, ImGui.GetContentRegionAvail().Y), Col(Border));
        ImGui.Indent(10 * U);
        ItemIcon(e, 40 * U);
        Label(at + V(58, 1), e.Name, Text, 16, width - 90 * U);
        Label(at + V(58, 22), $"#{e.ItemId}", Dim, 14);
        ImGui.SameLine(width - 30 * U);
        if (IconButton("##close", Fa.Times, "关闭详情")) book.Selected = 0;

        float reserve = 0;
        if (!e.Gathered || p.Custom.Contains(e.ItemId)) reserve += ImGui.GetFrameHeight() + 6 * U;
        if (!e.Gathered || p.Ignored.Contains(e.ItemId) || e.SublimeVariantId != 0) reserve += ImGui.GetFrameHeight() + 6 * U;
        float available = Math.Max(60 * U, ImGui.GetContentRegionAvail().Y - reserve);
        if (ImGui.BeginChild("##fields", new Vector2(0, available)))
        {
            void Field(string label, string value, Vector4 color)
            {
                var a = ImGui.GetCursorScreenPos();
                var w = ImGui.GetContentRegionAvail().X;
                ImGui.Dummy(new Vector2(w, 16 * U));
                Label(a, label, Dim, 14);
                EndLabel(a + new Vector2(w - 2 * U, 0), value, color, 14);
            }
            Field("状态", e.Gathered ? "已登记" : "未登记", e.Gathered ? Muted : Accent);
            Field("职业", e.Shared ? "采矿工 / 园艺工" : JobName(e.Job), Text);
            Field("等级", $"{e.Level}{new string('★', e.Stars)}", Text);
            Field("类型", $"{KindLabels[ItemKind(e)]} · {(e.Kind == NodeKind.Timed ? "限时" : "常驻")}", Text);
            if (e.Delivery is { } client)
            {
                Field("老主顾", client.Name, e.DeliveryReady ? Text : Warn);
                ImGui.TextColored(e.DeliveryReady ? Muted : Warn, e.DeliveryReady ? "老主顾已解锁" : e.DeliveryReason);
                if (client.QuestId > 0 && client.QuestName.Length > 0)
                {
                    ImGui.TextColored(Dim, "任务");
                    ImGui.SameLine();
                    QuestLink(client, ImGui.GetContentRegionAvail().X);
                }
            }
            if (e.RequiredPerception > 0)
                Field("鉴别力", $"≥ {e.RequiredPerception}", run.World is { } w && w.Job == e.Job &&
                    w.Perception < e.RequiredPerception ? Warn : Text);
            if (e.Sublime && run.Entries.FirstOrDefault(x => x.SublimeVariantId == e.GatheringItemId) is { } source)
            {
                Field("原料", source.Name, Text);
                ImGui.TextColored(Muted, "满收藏价值后概率升华");
            }
            ImGui.TextColored(Dim, $"采集点 · {e.Nodes.Count}");
            foreach (var n in e.Nodes)
            {
                ImGui.Separator();
                var loc = ImGui.GetCursorScreenPos();
                float w = ImGui.GetContentRegionAvail().X;
                var coords = n.MapPosition is { } pos ? $"({pos.X:F1}, {pos.Y:F1})" : "";
                var time = (n.Kind == NodeKind.Timed ? "ET " : "") + TimesAt(n, true);
                if (ImGui.InvisibleButton($"##location{n.PointId}", new Vector2(w, 37 * U))) OpenMap(n);
                bool hot = ImGui.IsItemHovered();
                Label(loc, LocationOf(n), hot ? Accent : Text, 15, w);
                Label(loc + V(0, 21), coords.Length == 0 ? time : $"{coords} · {time}", Dim, 13, w);
                if (hot) Tip($"{LocationOf(n)} · {JobName(n.Job)}\n{coords}  {TimesAt(n)}\n点击在地图标记采集区域中心");
                if (n.FolkloreStatus != FolkloreState.NotRequired)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, n.FolkloreUnlocked ? Muted : Warn);
                    ImGui.TextWrapped(TomeText(n));
                    ImGui.PopStyleColor();
                    if (!n.FolkloreUnlocked)
                        Tip(n.FolkloreStatus == FolkloreState.Locked
                            ? "解锁对应职业的传承录后，刷新笔记即可纳入路线。"
                            : "暂未确认该采集点的传承录状态，已跳过。请等角色数据加载完成后刷新笔记。");
                }
            }
        }
        ImGui.EndChild();
        EntryActions(e, p, false);
        ImGui.Unindent(10 * U);
    }

    private IReadOnlyList<GatheringEntry>? candidateLog;
    private HashSet<uint>? candidateIgnored;
    private World? candidateWorld;
    private int ignoredCount, availableMin, availableBtn;

    // Only the parts of World used by EntryBlock and CanPlan affect these counts.
    // Navigation, GP recovery and the passage of time can replace World every few frames.
    private static bool SameEligibility(World? a, World? b) =>
        ReferenceEquals(a, b) || a != null && b != null &&
        a.Job == b.Job && a.Miner == b.Miner && a.Botanist == b.Botanist &&
        a.Perception == b.Perception && a.OtherJobPerception == b.OtherJobPerception &&
        a.ChangingEquipment == b.ChangingEquipment &&
        a.MinerCollect == b.MinerCollect && a.BotanistCollect == b.BotanistCollect;

    private void Achievements(Preferences p)
    {
        var width = ImGui.GetContentRegionAvail().X;
        Header("采集成就");
        if (width >= 355 * U) ImGui.SameLine(ImGui.GetCursorPosX() + width - 178 * U);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Dim, "仅统计职业专属素材");
        Tip("采矿工和园艺工都能采集的共享素材，不计入任一职业的成就。");
        var tiers = run.Achievements;
        if (tiers.Count == 0)
        {
            ImGui.TextColored(Muted, "正在等待游戏同步成就数据");
            return;
        }
        CountJobs();
        if (!ReferenceEquals(candidateLog, run.Entries) || !ReferenceEquals(candidateIgnored, p.Ignored) ||
            ignoredCount != p.Ignored.Count || !SameEligibility(candidateWorld, run.World))
        {
            candidateLog = run.Entries;
            candidateIgnored = p.Ignored;
            candidateWorld = run.World;
            ignoredCount = p.Ignored.Count;
            availableMin = availableBtn = 0;
            foreach (var e in candidateLog)
            {
                if (e.Gathered || e.Shared || EntryBlock(e, p) != null) continue;
                if (e.Job == GatheringJob.Miner) availableMin++;
                else availableBtn++;
            }
        }
        Rule(ImGui.GetCursorScreenPos(), width, 1.5f * U, true);
        void Track(GatheringJob job, GatheringAchievement[] milestones)
        {
            if (milestones.Length == 0) return;
            ImGui.PushID((nint)job);
            AchievementTrack(p, job, milestones, width);
            ImGui.PopID();
        }
        Track(GatheringJob.Miner, minerTiers);
        Track(GatheringJob.Botanist, botanistTiers);
        if (!achievementsKnown)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Dim);
            ImGui.TextWrapped("当前进度按笔记估算。打开游戏内「成就」窗口后可确认实际达成状态。");
            ImGui.PopStyleColor();
        }
    }

    private void AchievementTrack(Preferences p, GatheringJob job, GatheringAchievement[] tiers, float width)
    {
        var ink = JobColor(job);
        bool mining = job == GatheringJob.Miner;
        int count = mining ? miner : botanist;
        int next = Array.FindIndex(tiers, t => t.Target > count && t.Complete != true);
        int target = p.Goal == GoalMode.BothNext || p.Goal == GoalMode.Milestone && p.GoalJob == job
            ? Aim(p, job) : 0;
        int goal = Array.FindIndex(tiers, t => t.Target == target);
        int selected = Array.FindIndex(tiers, t => t.Target == selectedTier.GetValueOrDefault(job));
        if (selected < 0) selected = goal >= 0 ? goal : next >= 0 ? next : tiers.Length - 1;
        var top = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, 40 * U));
        JobGlyph(top + V(12, 23), job, ink);
        Label(top + V(30, 14), JobName(job), Text, 18);
        var total = $" / {(mining ? minerTotal : botanistTotal)}";
        EndLabel(top + new Vector2(width, 16 * U), total, Dim, 16);
        EndLabel(top + new Vector2(width - Measure(total, 16), 11 * U), count.ToString(), Text, 21);

        const int rows = 6;
        float spacing=9*U;
        int Size(int i) => tiers[i].Target-(i>0?tiers[i-1].Target:0);
        int Columns(int i) => (Size(i)+rows-1)/rows;
        float pitch = Math.Min(13*U,(width-spacing*(tiers.Length-1))/Enumerable.Range(0,tiers.Length).Sum(Columns));
        float side = Math.Max(1,pitch-1.3f*U);
        var start=ImGui.GetCursorScreenPos();
        float x=0;
        for(int i=0;i<tiers.Length;i++)
        {
            var t=tiers[i];
            float w=Columns(i)*pitch;
            var origin=start+new Vector2(x,0);
            ImGui.SetCursorScreenPos(origin);
            if(ImGui.InvisibleButton($"##tier{t.Id}",new Vector2(w,pitch*rows+27*U)))
            {
                selected=i;
                selectedTier[job]=t.Target;
            }
            bool hot=ImGui.IsItemHovered();
            int n=Size(i), acquired=Math.Clamp(count-t.Target+n,0,n);
            var filled=Col(Vector4.Lerp(Bg,ink,.5f+.5f*i/Math.Max(1,tiers.Length-1)));
            var empty=Col(i<=selected ? Vector4.Lerp(Bg,ink,.30f) : Border);
            for(int k=0;k<n;k++)
            {
                var point=origin+new Vector2(k/rows,k%rows)*pitch;
                DrawList.AddRectFilled(point,point+new Vector2(side),k<acquired?filled:empty);
            }
            var bottom=origin+new Vector2(w,pitch*rows);
            EndLabel(bottom+V(0,4),t.Target.ToString(),selected==i||hot?Text:Muted,14);
            if(i==selected || hot)
                DrawList.AddRectFilled(bottom+new Vector2(-w,22*U),bottom+V(0,24),Col(i==selected?ink:Muted));
            Tip($"{t.Name} · {t.Target} 种\n{(t.Complete == true ? "已达成" : t.Complete == false ? "未达成" : "成就状态未加载")}");
            x+=w+spacing;
        }
        var tier = tiers[selected];
        int left = tier.Complete == true ? 0 : Math.Max(0, tier.Target - count);
        var at = ImGui.GetCursorScreenPos();
        bool narrow = width < 495 * U;
        var size = new Vector2(width, (narrow ? 112 : 72) * U);
        ImGui.Dummy(size);
        var after = ImGui.GetCursorScreenPos();
        Rule(at + new Vector2(0,size.Y-1),width,U,true);
        Label(at + V(14, 14), tier.Name, Text);
        Label(at + V(14, 39), $"登记 {tier.Target} 种专属素材 · 成就点数 {tier.Points}", Muted, 14);
        var right = at + new Vector2(width - 14 * U, 0);
        if (left == 0)
            EndLabel(right + V(0, narrow ? 73 : 27), tier.Complete == true ? "已达成" :
                tier.Complete == false ? "打开成就窗口确认" : "笔记已达标", ink, 16);
        else
        {
            int available = mining ? availableMin : availableBtn;
            var info = right + V(-126, narrow ? 64 : 12);
            EndLabel(info, $"还差 {left} 种", ink, 17);
            EndLabel(info + V(0, 25), available < left ? "部分素材暂无法采集" : $"可选 {available} 种", Dim, 14);
            if (selected == goal) EndLabel(right + V(0, narrow ? 73 : 26), "当前目标", ink, 16);
            else
            {
                ImGui.SetCursorScreenPos(right + V(-104, narrow ? 70 : 21));
                ImGui.BeginDisabled(run.Active);
                if (Button("设为目标", true, 104 * U))
                {
                    p.Goal = GoalMode.Milestone;
                    p.GoalJob = job;
                    p.GoalTarget = tier.Target;
                    Changed();
                }
                ImGui.EndDisabled();
                if (run.Active) Tip("停止采集后可更改目标。");
                ImGui.SetCursorScreenPos(after);
            }
        }
    }
}
