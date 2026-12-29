using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private FirstRunGuide? guide;
    internal NavigationProvider? GuideNavigation => guide?.Draft.Navigation;
    private bool guideRequested;
    private (GuideStep, PreferencePage)? drawnPage;
    private static readonly string[] PreferenceTitles = ["采集与套装", "强心剂与修理", "背包清理", "界面与小窗"];
    private static readonly (string Command, string Description)[] GuideCommands =
    [
        (Plugin.Command, "开关窗口"), (Plugin.Command + " mini", "切换小窗"),
        (Plugin.Command + " settings", "打开设置"), (Plugin.Command + " guide", "回顾引导"),
        (Plugin.Command + " scan", "刷新笔记"), (Plugin.Command + " pause", "暂停采集"),
        (Plugin.Command + " resume", "继续采集"), (Plugin.Command + " stop", "停止采集"),
        (Plugin.Command + " status", "记录诊断"),
    ];

    // Dalamud prefixes the first line with the registered command and arrow.
    internal static string CommandHelp => string.Join('\n', GuideCommands.Select((entry, index) =>
        index == 0 ? entry.Description : $"{entry.Command} → {entry.Description}"));

    private string? copiedGuideItem;
    private long guideCopiedUntil;
    private bool CanOpenGuide => !run.Active && cleanupStep == CleanupStep.Closed &&
        run.Equipping == null && StartRequested == null && EquipRequested == null;

    public void OpenGuide()
    {
        if (!CanOpenGuide) return;
        Open();
        guideRequested = true;
    }

    private void ResetGuide()
    {
        if (guide != null) run.Refresh();
        if (guide != null && ReferenceEquals(permissionTarget, guide.Draft)) ClearPermissionPrompt();
        guide = null;
        guideRequested = false;
        drawnPage = null;
        copiedGuideItem = null;
        guideCopiedUntil = 0;
    }

    private void PrepareGuide(Preferences? p)
    {
        if (p != null && guide?.CanTest(p, run.Character) == true)
        {
            if (run.OneNode || StartRequested?.Test != null) return;
            // Return from the mini window to the same draft after a guide test.
            mini = false;
        }
        if (!CanOpenGuide) { ResetGuide(); return; }
        if (p == null || run.Character == 0)
        {
            // An explicit /glh guide may arrive before the first visible scan.
            if (guide != null) ResetGuide();
            return;
        }
        if (guide != null && !guide.Matches(p, run.Character)) ResetGuide();
        if (guide == null && (!p.GuideCompleted || guideRequested))
        {
            guide = new FirstRunGuide(p, run.Character);
            mini = folded = false;
        }
        guideRequested = false;
    }

    private void DrawGuide(FirstRunGuide current, Preferences p, Vector2 origin, Vector2 area)
    {
        var step = current.Step;
        var left = origin + V(28, 33);
        float width = area.X - 56 * U;
        GuideHeader(step, left, width);
        float footer = step == GuideStep.Notice ? 94 : 62;
        var bottom = origin + new Vector2(0, area.Y - footer * U);
        var content = left + V(0, 68);
        if (step == GuideStep.Preferences)
        {
            PreferenceTabs(current, content, width);
            content.Y += 46 * U;
        }
        ImGui.SetCursorScreenPos(content);
        bool visible = ImGui.BeginChild($"##guide-{step}-{current.Page}", new Vector2(width, bottom.Y - content.Y - 10 * U));
        try
        {
            if (visible)
            {
                if (drawnPage != (step, current.Page)) ImGui.SetScrollY(0);
                drawnPage = (step, current.Page);
                switch (step)
                {
                    case GuideStep.Notice:
                        current.Observe(ImGui.GetFrameCount(), Environment.TickCount64);
                        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, V(8, 4));
                        try { Notice(); }
                        finally { ImGui.PopStyleVar(); }
                        break;
                    case GuideStep.Checks:
                        CheckEnvironment(current.Draft);
                        break;
                    case GuideStep.Preferences:
                        GuidePreferences(current, p);
                        break;
                }
            }
        }
        finally { ImGui.EndChild(); }
        if (step == GuideStep.Preferences && current.Page == PreferencePage.Cleanup)
            PermissionDialog(current.Draft, current);
        DrawList.AddRectFilled(bottom, origin + area, Col(Panel));
        Rule(bottom, area.X, U, true);
        GuideFooter(current, p, bottom + V(28, 9), width);
    }

    private static void BoldLabel(Vector2 pos, string value, Vector4 color, float size = 17)
    {
        Label(pos, value, color, size);
        // Keep the native Chinese glyphs. A faint second stroke adds emphasis
        // without substituting a font that may lack CJK characters.
        color.W *= .62f;
        Label(pos + Vector2.UnitX, value, color, size);
    }

    private void GuideHeader(GuideStep step, Vector2 at, float width)
    {
        BoldLabel(at + V(0, 16), "欢迎使用 " + Plugin.Title, Text, 21);
        var start = at + new Vector2(width - 340 * U, 27 * U);
        for (int i = 0; i < 3; ++i)
        {
            var center = start + V(122 * i + 10, 0);
            bool past = i < (int)step, active = i == (int)step;
            if (i != 0) Rule(center - V(34, 0), 17 * U, U, !past && !active);
            DrawList.AddCircleFilled(center, 11 * U, Col(active || past ? RightColor : Hover));
            if (past) Glyph(center, FA.Check, Panel, 13);
            else Middle(center, (i + 1).ToString(), active ? Panel : Dim, 16);
            string label = i switch { 0 => "阅读须知", 1 => "环境检查", _ => "采集偏好" };
            Label(center + V(17, -8), label, active ? Text : Dim);
        }
        Rule(at + V(0, 54), width, U, true);
    }

    private void GuideFooter(FirstRunGuide current, Preferences p, Vector2 at, float width)
    {
        if (run.OneNode || StartRequested?.Test != null)
        {
            string status = run.OneNode ? $"单点测试 · {Activity().Name} · {RunTime}" : "正在准备单点测试";
            Label(at + V(0, 15), status, RightColor, 17, width - 200 * U);
            if (run.OneNode) Controls(at + new Vector2(width, 24 * U), false);
            return;
        }
        if (current.Step == GuideStep.Notice)
        {
            ImGui.SetCursorScreenPos(at);
            bool read = current.Acknowledged;
            ImGui.BeginDisabled(current.RemainingSeconds > 0);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, Border);
            if (ImGui.Checkbox("我已阅读上述声明与使用须知，了解相关风险并自行承担后果。", ref read))
                current.Acknowledge(read);
            ImGui.PopStyleColor();
            DrawList.AddRect(at, at + new Vector2(ImGui.GetFrameHeight()), Col(Dim), 5 * U);
            ImGui.EndDisabled();
            at.Y += 32 * U;
        }
        at.Y += 7 * U;
        ImGui.SetCursorScreenPos(at);
        if (Button(p.GuideCompleted ? "取消" : "退出", false, 88 * U))
        {
            ResetGuide();
            if (!p.GuideCompleted) Toggle();
            return;
        }
        Tip("放弃本次引导中尚未保存的修改。");
        if (current.Step == GuideStep.Preferences)
            Label(at + V(106, 8), $"第 {(int)current.Page + 1} / {PreferenceTitles.Length} 页 · 完成设置后生效", Dim, 15);
        var end = at + new Vector2(width - 140 * U, 0);
        if (current.Step != GuideStep.Notice)
        {
            ImGui.SetCursorScreenPos(end - V(110, 0));
            if (Button("上一步", false, 98 * U)) { current.Back(); return; }
        }
        ImGui.SetCursorScreenPos(end);
        if (!current.Acknowledged)
        {
            ImGui.BeginDisabled();
            Button(current.RemainingSeconds > 0 ? $"请阅读（{current.RemainingSeconds}s）" : "下一步", false, 140 * U);
            ImGui.EndDisabled();
            return;
        }
        if (current.CanComplete)
        {
            if (Button("完成设置", true, 140 * U) && CanOpenGuide)
            {
                var draft = current.Draft;
                bool goalChanged = p.Goal != draft.Goal || p.GoalJob != draft.GoalJob ||
                    p.GoalTarget != draft.GoalTarget || p.Filter != draft.Filter;
                if (!current.Complete(p, run.Character)) return;
                if (goalChanged) GoalChanged();
                else Changed();
                ResetGuide();
            }
        }
        else if (Button("下一步", true, 140 * U) && current.Next() && current.Step == GuideStep.Checks)
            run.Refresh();
    }

    private void GuideSection(string title)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(V(0, 22));
        BoldLabel(pos + V(0, 2), title, Text);
    }

    private void Notice()
    {
        float width = ImGui.GetContentRegionAvail().X;
        float commands = Math.Max(Measure(Plugin.Command + " settings") + Measure("切换小窗") + 66 * U,
            Math.Clamp(width * .29f, 250 * U, 350 * U));
        if (width - commands < 620 * U)
        {
            NoticeBody();
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            CommandList();
            return;
        }

        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, V(16, 0));
        try
        {
            if (!ImGui.BeginTable("##notice-columns", 2, ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX)) return;
            try
            {
                ImGui.TableSetupColumn("##notice", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##commands", ImGuiTableColumnFlags.WidthFixed, commands);
                ImGui.TableNextColumn();
                NoticeBody();
                ImGui.TableNextColumn();
                CommandList();
            }
            finally { ImGui.EndTable(); }
        }
        finally { ImGui.PopStyleVar(); }
    }

    private void CopyGuideText(string text, string? key = null)
    {
        ImGui.SetClipboardText(text);
        copiedGuideItem = key ?? text;
        guideCopiedUntil = Environment.TickCount64 + 1400;
    }

    private bool JustCopied(string key) =>
        key == copiedGuideItem && Environment.TickCount64 < guideCopiedUntil;

    private void CommandList()
    {
        var start = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        GuideSection("常用指令");
        EndLabel(start + new Vector2(width, 2 * U), "点击复制", Dim);
        float labelX = width - Measure("切换小窗") - 34 * U;
        foreach (var (command, description) in GuideCommands)
        {
            var at = ImGui.GetCursorScreenPos();
            var size = new Vector2(width, 35 * U);
            if (ImGui.InvisibleButton($"##copy-{command}", size)) CopyGuideText(command);
            if (!ImGui.IsItemVisible()) continue;
            bool hover = ImGui.IsItemHovered();
            bool copied = JustCopied(command);
            DrawList.AddRectFilled(at, at + size, Col(hover ? Hover : Card), 4 * U);
            Label(at + V(10, 9), command, command == Plugin.Command + " stop" ? LeftColor : RightColor);
            Label(at + new Vector2(labelX, 9 * U), copied ? "已复制" : description, copied ? RightColor : Muted);
            Glyph(at + new Vector2(width - 16 * U, size.Y / 2), copied ? FA.Check : FA.Copy,
                copied ? RightColor : hover ? Text : Dim, 14);
            if (hover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
    }

    private void NoticeBody()
    {
        GuideSection("关于项目");
        NoticeText(("GLH 是", null), ("独立开发的第三方采集笔记插件", LeftColor),
            ("，与 SQUARE ENIX、盛趣游戏均无附属关系。", null));
        NoticeText(("本项目", null), ("免费提供", RightColor),
            ("，请从项目官方渠道获取。切勿购买、倒卖或使用来路不明的修改版。", null));
        if (host is { IsDev: false } && host.Manifest.RepoUrl is { } repo &&
            repo == "https://github.com/Kaede-Azura/GatheringLogHelper")
        {
            if (Button("项目主页", false, 104 * U)) Dalamud.Utility.Util.OpenLink(repo);
            Tip("在浏览器中打开 GitHub 项目主页。");
            ImGui.SameLine();
            if (Button("问题反馈", false, 104 * U)) Dalamud.Utility.Util.OpenLink(repo + "/issues");
            Tip("在浏览器中打开 GitHub Issues。反馈前请遮盖角色名、服务器和本机路径。");
        }
        ImGui.Dummy(V(0, 2));
        GuideSection("使用须知");
        NoticeText(("插件可自动传送、换职、移动、采集、修理及使用消耗品，请留意角色状态。", null));
        NoticeText(("连续采集默认", null), ("仅预览", RightColor), ("清理方案，实际舍弃需单独授权。", null),
            ("「单点测试并舍弃」", LeftColor), ("仅授权本次测试。舍弃后", null), ("无法找回", Bad), ("。", null));
        NoticeText(("如需停止运行，请在聊天框输入 ", null), (Plugin.Command + " stop", Text),
            ("。", null), ("关闭主窗口不会中断正在进行的采集。", Text));
        ImGui.Dummy(V(0, 2));
        GuideSection("采集策略");
        NoticeText(("赶路　", RightColor), ("赶不上的限时点留到下次。共享素材只在同点顺路采集，可用自选清单单独前往。", null));
        NoticeText(("门槛　", RightColor), ("跳过等级或鉴别力不足的素材。", null));
        NoticeText(("同点　", RightColor), ("普通素材每种尝试一次，再对普通收藏品使用一次「慎重提纯」后收取。", null));
        NoticeText(("升华　", RightColor), (SublimeDescription, null));
        NoticeText(("离开　", RightColor), ("本站目标完成或触发「再次发现」时直接离开，无需耗尽耐久。", null));
        ImGui.Dummy(V(0, 2));
        GuideSection("免责声明");
        NoticeText(("使用第三方工具可能导致", null), ("账号受到处罚", Bad), ("，请自行评估并承担相关风险。", null));
        NoticeText(("社区维护无法保证兼容所有环境或及时适配更新。", null));
    }

    // ImGui's default word wrapping can break CJK text in the middle of the
    // emphasized words. Move those spans intact and wrap the rest by glyph.
    private void NoticeText(params (string Text, Vector4? Ink)[] spans)
    {
        var start = ImGui.GetCursorScreenPos();
        var pos = start;
        float right = start.X + ImGui.GetContentRegionAvail().X - 2 * U;
        void NewLine() { pos.X = start.X; pos.Y += 23 * U; }
        foreach (var (value, ink) in spans)
        {
            bool command = value == Plugin.Command + " stop";
            string rest = value;
            while (rest.Length > 0)
            {
                float width = Measure(rest) + (command ? 14 * U : 0);
                if (pos.X + width > right && pos.X > start.X && (ink != null || right - pos.X < 17 * U))
                    NewLine();
                int count = rest.Length;
                if (pos.X + width > right)
                {
                    int low = 1, high = count;
                    while (low < high)
                    {
                        int mid = (low + high + 1) / 2;
                        if (Measure(rest[..mid]) <= right - pos.X) low = mid;
                        else high = mid - 1;
                    }
                    count = low;
                    if (count > 1 && count < rest.Length && "，。、；".Contains(rest[count])) --count;
                    width = Measure(rest[..count]);
                }
                if (command)
                {
                    var box = pos - V(0, 3);
                    var size = new Vector2(width, 23 * U);
                    ImGui.SetCursorScreenPos(box);
                    if (ImGui.InvisibleButton("##copy-stop", size)) CopyGuideText(value);
                    DrawList.AddRectFilled(box, box + size, Col(ImGui.IsItemHovered() ? Hover : Panel), 4 * U);
                    BoldLabel(pos + V(7, 0), value, Text);
                    Tip(JustCopied(value) ? "已复制" : "点击复制停止命令");
                }
                else if (ink.HasValue) BoldLabel(pos, rest[..count], ink.Value);
                else Label(pos, rest[..count], Muted);
                pos.X += width;
                rest = rest[count..];
                if (rest.Length > 0) NewLine();
            }
        }
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(0, pos.Y - start.Y + 18 * U));
    }

    // Prefer a path boundary on each line. Never copy the display line breaks.
    private static string WrapRepository(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width) return text;
        for (int slash = text.LastIndexOf('/'); slash > 0; slash = text.LastIndexOf('/', slash - 1))
        {
            if (text[slash - 1] is ':' or '/') break;
            var prefix = text[..(slash + 1)];
            if (ImGui.CalcTextSize(prefix).X <= width)
                return prefix + "\n" + WrapRepository(text[(slash + 1)..], width);
        }
        return text;
    }

    private void GuideRepository(string title, string repo)
    {
        bool copied = JustCopied(title);
        ImGui.BeginGroup();
        Icon(copied ? FA.Check : FA.Copy, RightColor);
        ImGui.SameLine();
        var displayed = WrapRepository(repo, ImGui.GetContentRegionAvail().X);
        ImGui.PushStyleColor(ImGuiCol.Text, RightColor);
        ImGui.PushTextWrapPos(0);
        try { ImGui.TextUnformatted(displayed); }
        finally { ImGui.PopTextWrapPos(); ImGui.PopStyleColor(); ImGui.EndGroup(); }
        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (ImGui.IsItemClicked()) CopyGuideText(repo, title);
        Tip(copied ? "已复制库链" : "点击复制库链，粘贴到卫月的自定义插件仓库。");
    }

    private void CheckEnvironment(Preferences draft)
    {
        const string gatheringRepo = "https://plugins.atmoomen.top/pluginmaster.json";
        const string transferRepo = "https://raw.githubusercontent.com/NiGuangOwO/DalamudPlugins/main/pluginmaster.json";
        var status = run.Startup;
        bool needTransfer = status.Lifestream is not (DependencyState.Ready or DependencyState.Unknown);
        bool needNavigation = !status.NavigationAvailable && status.Navigation != DependencyState.Unknown;
        float linkWidth = Measure(needTransfer ? transferRepo : gatheringRepo) + 34 * U;
        float width = ImGui.GetContentRegionAvail().X;
        float linkX = needNavigation ? Math.Clamp(width - linkWidth, 406 * U, 550 * U) :
            Math.Clamp(width - linkWidth, 340 * U, 500 * U);

        void Row(string title, string detail, bool? ready, string? repo = null, string? hint = null)
        {
            var color = ready switch { true => RightColor, false => Warn, null => Dim };
            Icon(ready switch { true => FA.CheckCircle, false => FA.ExclamationCircle, null => FA.InfoCircle }, color);
            ImGui.SameLine();
            ImGui.TextUnformatted(title);
            ImGui.SameLine(242 * U);
            ImGui.PushStyleColor(ImGuiCol.Text, ready == false ? Warn : Muted);
            ImGui.PushTextWrapPos(repo == null ? 0 : linkX - 12 * U);
            try { ImGui.TextUnformatted(detail); }
            finally { ImGui.PopTextWrapPos(); ImGui.PopStyleColor(); }
            if (hint != null) Tip(hint);
            if (repo == null) return;
            ImGui.SameLine(linkX);
            GuideRepository(title, repo);
        }

        GuideSection("采集环境");
        Row("采集笔记", run.Entries.Count > 0 ? $"已读取 {run.Entries.Count} 种" : "尚未读取", run.Entries.Count > 0);
        bool needGbr = status.GbrIssue != null && status.Gbr is not (DependencyState.Unknown or DependencyState.Duplicate);
        string? issue = status.GbrIssue ?? status.Conflict;
        Row("GatherBuddy Reborn", needGbr ? status.GbrCompatibility ??
            (status.Gbr == DependencyState.Ready ? "暂不可用" : StartupStatus.Describe(status.Gbr)) :
            issue ?? status.GbrCompatibility ?? "已加载", issue == null, needGbr ? gatheringRepo : null, needGbr ? issue : null);
        float rowX = ImGui.GetCursorScreenPos().X;
        NavigationChoices(draft, needNavigation ? Math.Min(242 * U, linkX - 294 * U) : 242 * U, draft: true);
        if (needNavigation)
        {
            ImGui.SameLine(Math.Max(linkX, ImGui.GetItemRectMax().X - rowX + 14 * U));
            GuideRepository("导航插件", gatheringRepo);
        }
        Row("Lifestream（可选）", status.LifestreamReady ? "可用" : StartupStatus.Describe(status.Lifestream),
            status.LifestreamReady ? true : null, needTransfer ? transferRepo : null,
            needTransfer ? "前往龙堡内陆低地时需手动进入该区域。" : null);
        EnvironmentActions();
        FolkloreCheck();
        if (!status.Ready || run.Entries.Count == 0)
            ImGui.TextWrapped("可继续完成引导。采集笔记和必要插件就绪后，才能开始采集。");
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        GuideSection("当前装备");
        var repair = run.RepairInfo;
        int threshold = Math.Clamp(draft.RepairThreshold, 10, 90);
        Row("装备最低耐久", repair == null ? "尚未读取" : repair.Minimum < threshold
            ? $"{repair.Minimum}% · 低于设定的 {threshold}%" : $"{repair.Minimum}%",
            repair == null ? null : repair.Minimum >= threshold);
        Row("自行修理", repair == null ? "尚未读取" : repair.BlockReason ?? "可用",
            repair == null ? null : repair.BlockReason == null);
        Row("暗物质", repair?.MaterialSummary ?? "尚未读取", null);
    }

    private void PreferenceTabs(FirstRunGuide current, Vector2 at, float width)
    {
        float tabWidth = width / PreferenceTitles.Length;
        for (int i = 0; i < PreferenceTitles.Length; ++i)
        {
            var page = (PreferencePage)i;
            var pos = at + new Vector2(tabWidth * i, 0);
            ImGui.SetCursorScreenPos(pos);
            var size = new Vector2(tabWidth, 32 * U);
            bool enabled = current.CanRevisit(page);
            ImGui.BeginDisabled(!enabled);
            if (ImGui.InvisibleButton($"##preference-page-{i}", size)) current.Revisit(page);
            ImGui.EndDisabled();
            bool selected = page == current.Page;
            if (selected || ImGui.IsItemHovered())
                DrawList.AddRectFilled(pos, pos + size, Col(selected ? Tint : Hover), 4 * U);
            Middle(pos + size * .5f, $"{i + 1}  {PreferenceTitles[i]}", selected ? Accent : enabled ? Text : Dim, 16);
            Rule(pos + new Vector2(0, size.Y), tabWidth, (selected ? 2 : 1) * U, !selected);
            if (!enabled) Tip("首次设置请按「下一步」依次查看，已看过的页面可以随时返回。");
        }
    }

    private void GuidePreferences(FirstRunGuide current, Preferences p)
    {
        var draft = current.Draft;
        // A character can change to a gathering job while the guide is open.
        if (draft.LegacyCordialGp != null && p.LegacyCordialGp == null) draft.CordialPercent = p.CordialPercent;
        switch (current.Page)
        {
            case PreferencePage.Gathering:
                GatheringPreferences(draft, draft: true);
                LandingSetting(draft, draft: true);
                GatheringExtras(draft, draft: true);
                ImGui.Spacing();
                RouteSummary(draft);
                break;
            case PreferencePage.Supplies:
                SuppliesPreferences(draft, draft: true);
                break;
            case PreferencePage.Cleanup:
                BagSettings(draft, current);
                break;
            case PreferencePage.Display:
                DisplayPreferences(draft, draft: true);
                ImGui.Spacing();
                ImGui.TextColored(Dim, $"小窗背景不透明度可在 {Preferences.MinMiniOpacity}% 到 100% 之间调整。");
                ImGui.Spacing();
                GuideSection("确认偏好");
                ImGui.TextUnformatted($"采集目标 · {GoalTitle(draft)}");
                ImGui.TextUnformatted($"路线 · {(draft.NearbyFirst ? "就近优先" : "限时优先")}　　背包 · {CleanupChoices[(int)current.Cleanup].Name}　　保护名单 · {draft.Protected.Count} 种");
                break;
        }
    }
}
