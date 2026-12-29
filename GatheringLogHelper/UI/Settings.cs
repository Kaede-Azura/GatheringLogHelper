using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private static readonly (string Title, string Keywords)[] Categories =
    [
        ("采集", "采集目标 全部缺失 两职业下一成就 自选清单 按条件采集 筛选 累计目标 仅职业专属 共享 路线优先级 限时优先 就近优先 距离 成就 连续失败后换站 隐藏素材重试次数 未出现 冷却 眼力 换区 重试 成功率 强心剂 GP 阈值 强心剂阈值 隐藏 水晶 常驻 限时 赶路 传承录 套装 沿用 GBR 设置 装备 换装 采矿工 园艺工 MIN BTN 装备修理 自动修理 自行修理 暗物质 耐久 提醒"
            + " 采集前返回原服 原始服务器 回服 跨服 跨界 Lifestream"),
        ("收藏品与升华", "提纯 慎重提纯 满值 1000 连采 连续采集 保护名单 不定性原料"),
        ("背包清理", "安全丢弃 完整丢弃 谨慎舍弃 完整舍弃 保护名单 库存 保留 预览 授权 收藏品 老主顾 第三档 精选 600"),
        ("集成与诊断", "GBR GatherBuddy Reborn vnavmesh Navex Lifestream 导航 降落距离 降落点 提前降落 随机落点 沿用 GBR 设置 落地 飞行 步行 脱困 连接 前置插件 依赖 中转 田园郡 龙堡内陆低地 传承录 老主顾 解锁 兼容 版本 接口 重新检查 刷新 单点测试 调试日志 一键导出日志 ZIP 日志路径 GLH.log"),
        ("界面", "职业 配色 颜色 小窗 自动切换 不透明度 简略 标准 首次引导 使用须知 阅读须知 采集策略 免责声明 环境检查 采集偏好"),
    ];
    private const string CautiousDiscardDescription =
        "只舍弃本站新采到的物品，保留原有库存。\n" +
        "2.x–6.x 包括收藏品和升华素材。\n" +
        "7.x 老主顾收藏品低于第三档、6 种精选收藏品低于 600 分才舍弃。无法确认收藏价值或门槛时保留。\n" +
        "7.x 和版本不明的普通素材，采集前背包里没有才舍弃。";
    private const string SublimeDescription = "收藏价值达到 1000 后连续采集。尽量尝试同时获取不定性和升华素材。";
    private static readonly (string Name, string Description)[] CleanupChoices =
    [
        ("保留全部", "保留全部采集物品，不进行清理。"),
        ("仅预览", "按完整舍弃的规则列出清理计划。"),
        ("谨慎舍弃", CautiousDiscardDescription),
        ("完整舍弃", "舍弃本站新采到且通过核对的物品，包括收藏品、升华素材和与原有库存堆叠的新增数量。"),
    ];
    private const string PermissionTitle = "确认舍弃授权###glh-discard-permission";
    private Preferences? permissionProfile, permissionTarget;
    private DiscardMode mode => permissionProfile?.DiscardForRun() ?? DiscardMode.Preview;
    private DiscardMode? permissionRequest;
    private bool openPermission, understandsLoss;
    private ulong permissionCharacter;
    private string settingQuery = "", protectionQuery = "";
    private int selectedSetting;
    private int historyFilter;
    private bool showRawLog, resetEventScroll;
    private DateTime? selectedReport;
    private long copiedUntil, debugCopiedUntil;
    private Task<string?>? logExport;

    private void ResetPermissions()
    {
        permissionProfile?.ResetTemporaryPermission();
        ClearPermissionPrompt();
        selectedReport = null;
        resetEventScroll = true;
        copiedUntil = debugCopiedUntil = 0;
    }

    private void ClearPermissionPrompt()
    {
        openPermission = understandsLoss = false;
        permissionRequest = null;
        permissionTarget = null;
        permissionCharacter = 0;
    }

    private void SelectCleanup(Preferences p, DiscardMode next, bool confirmed = false)
    {
        var wasAuthorized = p.SafeDiscardAuthorized;
        p.SelectDiscardMode(next, confirmed);
        if (wasAuthorized != p.SafeDiscardAuthorized) save();
    }

    private void Settings(Preferences p)
    {
        var width = ImGui.GetContentRegionAvail().X;
        Header("设置");
        ImGui.SameLine(0, 18 * U);
        ImGui.BeginDisabled(!CanOpenGuide);
        if (Button("回顾首次引导", false, 142 * U)) OpenGuide();
        ImGui.EndDisabled();
        Tip(CanOpenGuide ? "重看须知、采集策略和环境检查，或调整偏好。点取消保留原设置。" : "停止采集并结束换装后可查看。");
        if (run.Active)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Muted, "停止后可修改采集设置");
        }
        float searchWidth = Math.Min(240 * U, width * .36f);
        ImGui.SameLine(width - searchWidth);
        ImGui.SetNextItemWidth(searchWidth);
        bool changed = ImGui.InputTextWithHint("##setting-query", "搜索设置", ref settingQuery, 80);
        Rule(ImGui.GetCursorScreenPos(), width, U, true);
        ImGui.Dummy(V(0, 4));
        var query = settingQuery.Trim();
        bool Matches(int i) => query.Length == 0 ||
            (Categories[i].Title + " " + Categories[i].Keywords).Contains(query, StringComparison.OrdinalIgnoreCase);
        float height = Math.Max(1, ImGui.GetContentRegionAvail().Y);
        int jump = -1;
        ImGui.BeginChild("##settings-index", new Vector2(124 * U, height));
        try
        {
            for (int i = 0; i < Categories.Length; i++)
            {
                if (!Matches(i)) continue;
                if (changed && jump == -1) jump = selectedSetting = i;
                var pos = ImGui.GetCursorScreenPos();
                var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), 31 * U);
                if (ImGui.InvisibleButton($"##settings-{i}", size)) jump = selectedSetting = i;
                bool current = i == selectedSetting;
                bool hover = ImGui.IsItemHovered();
                if (current || hover)
                    DrawList.AddRectFilled(pos, pos + size, Col(current ? Hover : Card), 3 * U);
                Label(pos + V(10, 8), Categories[i].Title, current || hover ? Text : Dim, 15);
            }
        }
        finally { ImGui.EndChild(); }
        ImGui.SameLine(0, 20 * U);
        ImGui.BeginChild("##settings-sections", new Vector2(0, height));
        try
        {
            float scroll = ImGui.GetScrollY();
            int top = -1, last = -1;
            for (int i = 0; i < Categories.Length; i++)
            {
                if (!Matches(i)) continue;
                last = i;
                float y = ImGui.GetCursorPosY();
                if (jump == i) ImGui.SetScrollY(y);
                if (top == -1 || y <= scroll + 40 * U) top = i;
                var pos = ImGui.GetCursorScreenPos();
                ImGui.Dummy(V(0, 25));
                Label(pos + V(0, 4), Categories[i].Title, Text, 17);
                ImGui.BeginDisabled(run.Active && i <= 2);
                try
                {
                    switch (i)
                    {
                        case 0: GatheringSettings(p); break;
                        case 1: CollectionSettings(p); break;
                        case 2: BagSettings(p); break;
                        case 3: DiagnosticSettings(p); break;
                        case 4: DisplayPreferences(p, draft: false); break;
                    }
                }
                finally { ImGui.EndDisabled(); }
                ImGui.Dummy(V(0, 12));
            }
            if (last == -1) ImGui.TextColored(Muted, "没有匹配的设置");
            else if (jump == -1)
            {
                float max = ImGui.GetScrollMaxY();
                if (scroll < max - 4 * U) selectedSetting = top;
                else if (selectedSetting < top) selectedSetting = last;
            }
        }
        finally { ImGui.EndChild(); }
        PermissionDialog(p);
    }

    private void DisplayPreferences(Preferences p, bool draft)
    {
        SettingLabel("职业配色", (Pairs.Length * 48 - 8) * U, "左侧为采矿工，右侧为园艺工。");
        for (int i = 0; i < Pairs.Length; i++)
        {
            var colors = Pairs[i];
            if (i > 0) ImGui.SameLine(0, 8 * U);
            var pos = ImGui.GetCursorScreenPos();
            var size = V(40, 28);
            if (ImGui.InvisibleButton($"##job-color-{i}", size) && p.JobColors != i)
            {
                p.JobColors = i;
                if (!draft) save();
            }
            bool current = p.JobColors == i;
            if (current || ImGui.IsItemHovered())
                DrawList.AddRectFilled(pos, pos + size, Col(current ? Border : Hover), 3 * U);
            if (current) DrawList.AddRect(pos, pos + size, Col(Muted), 3 * U);
            DrawList.AddRectFilled(pos + V(5, 7), pos + V(19, 21), Col(Rgb(colors.Mining)), U);
            DrawList.AddRectFilled(pos + V(21, 7), pos + V(35, 21), Col(Rgb(colors.Botany)), U);
            Tip(colors.Name);
        }
        SettingToggle("开始后自动切换到小窗", ref p.AutoMini, draft: draft);
        SettingLabel("小窗样式", 160 * U);
        int style = p.OneLine ? 1 : 0;
        if (Select("##mini-style", ref style, ["标准", "简略"], 160 * U))
        { p.OneLine = style == 1; if (!draft) save(); }
        int opacity = p.MiniOpacity;
        if (SettingNumber("小窗不透明度", ref opacity, Preferences.MinMiniOpacity, 100, 5, "%"))
        {
            p.MiniOpacity = opacity;
            if (!draft) save();
        }
    }

    private void SettingLabel(string label, float controlWidth, string? tip = null)
    {
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        SettingTitle(label, tip);
        ImGui.SameLine(right - controlWidth);
    }

    private void SettingTitle(string label, string? tip)
    {
        var line = ImGui.GetCursorScreenPos() - V(0, 3);
        Rule(line, ImGui.GetContentRegionAvail().X, U, true);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Muted, label);
        if (tip != null)
        {
            ImGui.SameLine();
            Icon(FontAwesomeIcon.QuestionCircle, Dim);
            Tip(tip);
        }
    }

    private void SettingToggle(string label, ref bool value, string? tip = null, bool draft = false, bool enabled = true)
    {
        if (!enabled) ImGui.BeginDisabled();
        SettingLabel(label, 42 * U, tip);
        var screen = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##" + label, new Vector2(42 * U, ImGui.GetFrameHeight())))
        {
            value = !value;
            if (!draft) Changed();
        }
        var draw = ImGui.GetWindowDrawList();
        var top = screen + new Vector2(0, ImGui.GetFrameHeight() / 2 - 11 * U);
        bool on = enabled && value;
        draw.AddRectFilled(top, top + new Vector2(42, 22) * U, Col(on ? Accent : Border), 11 * U);
        draw.AddCircleFilled(top + new Vector2(on ? 31 : 11, 11) * U, 8 * U, Col(on ? Bg : Muted));
        if (!enabled) ImGui.EndDisabled();
    }

    private bool SettingNumber(string label, ref int value, int min, int max, int step, string suffix, string? tip = null)
    {
        int previous = value;
        SettingLabel(label, 128 * U, tip);
        ImGui.BeginDisabled(value <= min);
        if (Button($"-##{label}", false, 32 * U)) value = Math.Max(min, value - step);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"{value}{suffix}");
        ImGui.SameLine(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - 32 * U);
        ImGui.BeginDisabled(value >= max);
        if (Button($"+##{label}", false, 32 * U)) value = Math.Min(max, value + step);
        ImGui.EndDisabled();
        return value != previous;
    }

    private void GatheringSettings(Preferences p)
    {
        GatheringPreferences(p, draft: false);
        SuppliesPreferences(p, draft: false);
        GatheringExtras(p, draft: false);
    }

    private void GatheringExtras(Preferences p, bool draft)
    {
        SettingToggle("采集前返回原服", ref p.ReturnHomeBeforeGathering, run.Startup.HomeWorldAvailable
            ? "使用 Lifestream 返回同一大区的原始服务器。"
            : "Lifestream 的回服功能暂不可用。恢复后会沿用已保存的设置。", draft, enabled: run.Startup.HomeWorldAvailable);
        if (SettingNumber("连续失败后换站", ref p.MissLimit, 1, 20, 1, " 次",
            "同一站连续失败达到设定次数后，先去别的站，稍后再试。达到两倍次数后，本次运行不再前往。\n隐藏目标未出现或只采水晶刷新时，不计入失败。") && !draft) Changed();
        if (SettingNumber("隐藏素材重试次数", ref p.HiddenRetryLimit, Preferences.MinHiddenRetries,
            Preferences.MaxHiddenRetries, 1, " 次",
            "同一常驻站连续这么多次未出现隐藏目标，且 GP 低于 200、强心剂仍在冷却时，暂时换站。\nGP 恢复到 200 或强心剂冷却结束后，该站重新参与规划。") && !draft) Changed();
        SettingToggle("按需提高采集成功率", ref p.Boost, "采集成功率低于 100% 且 GP 充足时，尝试使用提升成功率的技能。收藏品除外。", draft);
        SettingToggle("用水晶刷新常驻采集点", ref p.Refresh, "寻找隐藏素材时，若常驻采集点没有可采目标，可采集一次普通水晶来刷新采集点。", draft);
    }

    private static void RouteSummary(Preferences p) => ImGui.TextWrapped(p.NearbyFirst
        ? "先去当前地图最近的采集点，不分限时和常驻。跨地图时限时点优先。"
        : "先去限时点，再就近采集常驻点。");

    private void GatheringPreferences(Preferences p, bool draft)
    {
        SettingLabel("采集目标", 264 * U,
            "职业成就只统计专属素材。共享素材在同一采集点顺路采集，想专程采集可在「笔记」中加入自选清单。");
        ImGui.SetNextItemWidth(264 * U);
        if (ImGui.BeginCombo("##gathering-goal", GoalTitle(p), ImGuiComboFlags.HeightLarge))
        {
            try { GoalChoices(p, draft); }
            finally { ImGui.EndCombo(); }
        }
        if (p.Goal == GoalMode.Custom && p.Custom.Count == 0)
            ImGui.TextColored(Warn, "自选清单为空，请更换目标或在「笔记」中添加素材。");
        SettingLabel("达到成就目标后", 180 * U);
        int finish = p.ContinueNext ? 1 : 0;
        if (Select("##on-finish", ref finish, ["停止采集", "继续下一档成就"], 180 * U))
        { p.ContinueNext = finish == 1; if (!draft) Changed(); }
        SettingLabel("路线优先级", 180 * U);
        int order = p.NearbyFirst ? 1 : 0;
        if (Select("##route-order", ref order, ["限时优先", "就近优先"], 180 * U))
        { p.NearbyFirst = order == 1; if (!draft) Changed(); }
        if (!draft) RouteSummary(p);
        GearsetPicker(GatheringJob.Miner, ref p.MinerGearset, draft);
        GearsetPicker(GatheringJob.Botanist, ref p.BotanistGearset, draft);
        if (!draft && !run.Active && run.GearsetNotice is { } notice) ImGui.TextWrapped(notice);
    }

    private void SuppliesPreferences(Preferences p, bool draft)
    {
        SettingLabel("强心剂", 195 * U, "赶路时，冷却结束且 GP 低于设定值才使用。距本站采集点 20 米内，骑乘或步行接近时可提前补药。\n等 GBR 完成上坐骑等操作，每段路最多使用一次。采集和单点测试时不使用。");
        int cordial = Enum.IsDefined(p.Cordial) ? (int)p.Cordial : 0;
        if (Select("##cordial", ref cordial, CordialService.Labels, 195 * U))
        { p.Cordial = (CordialMode)cordial; if (!draft) Changed(); }
        if (p.Cordial != CordialMode.Off) CordialThresholdSlider(p, draft);
        RepairSettings(p, draft);
    }

    private void CordialThresholdSlider(Preferences p, bool draft)
    {
        int cap = run.GatheringMaxGp;
        float width = Math.Min(386 * U, ImGui.GetContentRegionAvail().X - 138 * U);
        float slider = width - 104 * U;
        SettingLabel("强心剂阈值", width,
            "GP 低于右侧数值时才使用，设为 0% 停用。换装或切换采集职业后按新上限换算。\n黄色三角表示可能回复过量，悬停查看详情。");
        var left = ImGui.GetCursorPosX();
        int percent = p.CordialPercent;
        ImGui.SetNextItemWidth(slider);
        if (ImGui.SliderInt("##cordial-percent", ref percent, 0, 100, p.LegacyCordialGp != null ? "待换装" : "%d%%",
            ImGuiSliderFlags.AlwaysClamp)) p.CordialPercent = percent;
        if (ImGui.IsItemDeactivatedAfterEdit() && !draft) save();

        ImGui.SameLine(left + slider + 10 * U);
        ImGui.AlignTextToFramePadding();
        int target = CordialService.ThresholdGp(p.CordialPercent, cap);
        if (cap <= 0 || p.LegacyCordialGp != null)
        {
            ImGui.TextColored(Dim, "— GP");
            Tip("切换至采矿工或园艺工后显示具体 GP。");
        }
        else
        {
            var risk = CordialService.OverflowRisk(p.Cordial, p.CordialPercent, cap, run.CordialStock);
            ImGui.TextColored(target == 0 ? Dim : Text, $"{target} GP");
            Tip(target == 0 ? "已停用强心剂。" : $"当前 GP 上限 {cap}，GP 低于 {target} 时可使用强心剂。");
            if (risk is { } r)
            {
                ImGui.SameLine(left + width - 19 * U);
                var at = ImGui.GetCursorScreenPos();
                ImGui.Dummy(new Vector2(18 * U, ImGui.GetFrameHeight()));
                Glyph(at + new Vector2(9 * U, ImGui.GetFrameHeight() / 2), FontAwesomeIcon.ExclamationTriangle, Warn, 15);
                Tip((r.Estimated ? "未检测到可用药剂，按该模式最高回复量估算。\n" : "按最近一次背包检查估算。\n") +
                    $"GP 为 {r.AtGp} 时使用{r.Dose.Name}（+{r.Dose.Gain} GP），将超出上限 {cap}，浪费 {r.Waste} GP。\n仅提醒，不阻止使用。");
            }
        }

        ImGui.SetCursorPosX(left);
        float gap = 5 * U, button = (slider - 3 * gap) / 4;
        for (int preset = 20; preset <= 80; preset += 20)
        {
            if (preset != 20) ImGui.SameLine(0, gap);
            bool selected = p.LegacyCordialGp == null && p.CordialPercent == preset;
            if (selected)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, Tint);
                ImGui.PushStyleColor(ImGuiCol.Text, Accent);
            }
            if (Button($"{preset}%##cordial-{preset}", false, button) && !selected)
            {
                p.CordialPercent = preset;
                if (!draft) save();
            }
            if (selected) ImGui.PopStyleColor(2);
        }
    }

    private void RepairSettings(Preferences p, bool draft)
    {
        SettingLabel("装备修理", 195 * U,
            "按身上装备的最低耐久判断。关闭后，运行时跳过耐久检查。\n自动修理仅使用背包中暗物质。");
        int mode = (int)RepairPolicy.For(p).Mode;
        if (Select("##repair-mode", ref mode, ["关闭", "仅提醒", "自动修理"], 195 * U))
        { p.Repair = (RepairMode)mode; if (!draft) Changed(); }
        if (p.Repair == RepairMode.Disabled) return;
        if (SettingNumber("装备耐久低于", ref p.RepairThreshold, 10, 90, 5, "%") && !draft) Changed();
        if (p.Repair == RepairMode.Automatic)
        {
            SettingLabel("无法修理时", 195 * U);
            int failure = p.StopOnRepairFailure ? 1 : 0;
            if (Select("##repair-failure", ref failure, ["提醒并继续至 5%", "立即停止"], 195 * U))
            { p.StopOnRepairFailure = failure == 1; if (!draft) Changed(); }
            ImGui.TextWrapped("自动修理仅使用背包中暗物质。");
        }
        else ImGui.TextWrapped("仅提醒，不消耗暗物质。装备最低耐久降至 5% 或以下时，触发保护停止。");
        if (!draft && !run.Active && run.RepairInfo is { } info)
        {
            ImGui.TextColored(info.Minimum < p.RepairThreshold ? Warn : Dim, $"装备最低耐久 {info.Minimum}%");
            if (p.Repair == RepairMode.Automatic)
            {
                ImGui.SameLine();
                ImGui.TextWrapped($"· 暗物质 {info.MaterialSummary}");
                if (info.BlockReason != null) ImGui.TextWrapped(info.BlockReason);
            }
        }
    }

    private const string FollowGbrLabel = "沿用 GBR 设置";

    private void GearsetPicker(GatheringJob job, ref int number, bool draft)
    {
        var book = run.Gearsets;
        var selected = book.Find(job, number);
        var issue = book.Issue(job, number);
        var title = number switch
        {
            GearsetChoices.FollowGbr => FollowGbrLabel,
            GearsetChoices.Auto => selected == null ? "自动选择" : $"自动 · {selected.Number:00} · {selected.Name}",
            _ => selected?.Label ?? $"{number:00} · 不可用"
        };
        ImGui.PushID((int)job);
        ImGui.BeginDisabled(run.Equipping != null);
        try
        {
            float combo = draft ? 264 * U : Math.Clamp(ImGui.GetContentRegionAvail().X - 230 * U, 150 * U, 264 * U);
            SettingLabel(JobName(job) + "套装", combo + (draft ? 0 : 76 * U),
                "出发前自动切换到指定套装（可能应用绑定的投影），设置按角色保存。\n「自动选择」优先保留当前本职业套装，否则选用装等最高的可用套装。");
            ImGui.SetNextItemWidth(combo);
            if (ImGui.BeginCombo("##gearset", title.Replace('#','＃')))
            {
                try
                {
                    int next = number;
                    if (ImGui.Selectable(FollowGbrLabel, number == GearsetChoices.FollowGbr)) next = GearsetChoices.FollowGbr;
                    if (ImGui.Selectable("自动选择", number == GearsetChoices.Auto)) next = GearsetChoices.Auto;
                    Tip("优先保留已装备的本职业套装，否则选择装等最高的可用套装。");
                    ImGui.Separator();
                    bool any = false;
                    foreach (var entry in book.Entries.Where(e => e.Job == job))
                    {
                        any = true;
                        ImGui.BeginDisabled(entry.MissingWeapon);
                        string label = entry.Label.Replace('#','＃') + (entry.Number == book.Current ? " · 当前" : "");
                        if (ImGui.Selectable(label, number == entry.Number)) next = entry.Number;
                        ImGui.EndDisabled();
                    }
                    if (!any) ImGui.TextColored(Dim, book.Available ? "尚未保存该职业套装" : "正在读取套装");
                    if (next != number) { number = next; if (!draft) Changed(); }
                }
                finally { ImGui.EndCombo(); }
            }
            Tip(issue ?? title);
            if (draft)
            {
                if (issue != null) ImGui.TextColored(Warn, issue);
                return;
            }
            ImGui.SameLine();
            bool current = selected != null && selected.Number == book.Current && run.World?.Job == job;
            ImGui.BeginDisabled(selected == null || current);
            try
            {
                if (Button(current ? "已装备" : "换装", false, 68 * U) && selected != null)
                    EquipRequested = selected;
            }
            finally { ImGui.EndDisabled(); }
            Tip(selected == null ? "请先选择套装" : $"立即装备 {selected.Label}，可能应用绑定的投影。");
            if (issue != null) ImGui.TextColored(Warn, issue);
            else if (run.Equipping?.Target.Job == job) ImGui.TextColored(Accent, "等待换装完成…");
        }
        finally { ImGui.EndDisabled(); ImGui.PopID(); }
    }

    private void CollectionSettings(Preferences p)
    {
        ImGui.TextColored(Accent, "普通收藏品");
        ImGui.TextWrapped("使用一次「慎重提纯」后直接收取，用于登记采集笔记。");
        ImGui.TextColored(Accent, "升华素材");
        ImGui.TextWrapped(SublimeDescription);
        ProtectSublime(p);
    }

    private void ProtectionChanged(FirstRunGuide? wizard)
    {
        if (wizard != null)
        {
            wizard.ProtectionChanged();
            return;
        }
        ResetPermissions();
        Changed();
    }

    private void ProtectSublime(Preferences p, FirstRunGuide? wizard = null)
    {
        var ids = run.Entries.Where(e => e.Sublime).Select(e => e.ItemId).Distinct().ToArray();
        ImGui.BeginDisabled(ids.All(p.Protected.Contains));
        if (Button("将升华素材加入保护名单"))
        {
            p.Protected.UnionWith(ids);
            ProtectionChanged(wizard);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextColored(Muted, $"已保护 {ids.Count(p.Protected.Contains)} / {ids.Length} 种");
    }

    private void BagSettings(Preferences p, FirstRunGuide? wizard = null)
    {
        var selected = wizard?.Cleanup ?? (run.Active ? run.Mode : mode);
        for (var i = 0; i < CleanupChoices.Length; i++)
        {
            var option = (DiscardMode)i;
            var line = CleanupChoices[i];
            if (wizard != null && i > 0) ImGui.SameLine(0, 24 * U);
            if (ImGui.RadioButton(line.Name, selected == option) && selected != option)
            {
                if (wizard == null) ResetPermissions();
                else ClearPermissionPrompt();
                if (option is DiscardMode.Safe or DiscardMode.Full)
                {
                    // Switching away from Safe revokes it even if the one-time prompt is cancelled.
                    if (wizard == null && p.SafeDiscardAuthorized) SelectCleanup(p, DiscardMode.Preview);
                    permissionTarget = p;
                    permissionRequest = option;
                    permissionCharacter = run.Character;
                    openPermission = true;
                }
                else if (wizard != null) wizard.SelectCleanup(option);
                else SelectCleanup(p, option);
            }
            if (wizard != null)
            {
                Tip(line.Description);
                continue;
            }
            if (option is DiscardMode.Safe or DiscardMode.Full)
            {
                ImGui.SameLine();
                ImGui.TextColored(Warn, option == DiscardMode.Safe
                    ? (p.SafeDiscardAuthorized ? "当前角色已授权，切换模式可取消" : "授权后按角色保留")
                    : (selected == option ? "仅本次有效 · 不可撤销" : "仅限下一次启动"));
            }
            ImGui.Indent(30 * U);
            ImGui.PushStyleColor(ImGuiCol.Text, Muted);
            ImGui.TextWrapped(line.Description);
            ImGui.PopStyleColor();
            ImGui.Unindent(30 * U);
        }
        if (wizard != null)
        {
            ImGui.TextWrapped(CleanupChoices[(int)wizard.Cleanup].Description);
            ImGui.TextColored(wizard.Cleanup is DiscardMode.Safe or DiscardMode.Full ? Warn : Dim,
                "谨慎舍弃按角色记住，完整舍弃仅限下一次启动。两者均需单独授权。");
            if (wizard.Cleanup == DiscardMode.Full)
                ImGui.TextColored(Warn, "修改保护名单会取消本次完整舍弃授权，恢复为仅预览。");
        }
        ImGui.Separator();
        Icon(FontAwesomeIcon.ShieldAlt, Accent);
        ImGui.SameLine();
        ImGui.TextUnformatted($"保护名单 · {p.Protected.Count} 种");
        ImGui.SameLine();
        ImGui.TextColored(Muted, "始终保留已有库存和水晶");
        if (wizard != null) ProtectSublime(p, wizard);
        if (!run.Active)
        {
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##protect-picker", "添加保护物品"))
            {
                try
                {
                    if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                    ImGui.SetNextItemWidth(-1);
                    ImGui.InputTextWithHint("##protect-query", "搜索物品名或 ID", ref protectionQuery, 80);
                    var q = protectionQuery.Trim();
                    bool any = false;
                    foreach (var e in run.Entries.Where(e => !p.Protected.Contains(e.ItemId) &&
                        (e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || e.ItemId.ToString().Contains(q)))
                        .DistinctBy(e => e.ItemId))
                    {
                        any = true;
                        if (!ImGui.Selectable($"{e.Name}   #{e.ItemId}")) continue;
                        p.Protected.Add(e.ItemId);
                        protectionQuery = "";
                        ProtectionChanged(wizard);
                        break;
                    }
                    if (!any) ImGui.TextColored(Muted, "没有匹配的物品");
                }
                finally { ImGui.EndCombo(); }
            }
        }
        if (p.Protected.Count == 0) ImGui.TextColored(Dim, "暂无保护物品");
        bool first = true;
        float edge = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        foreach (uint id in p.Protected.Order().ToArray())
        {
            var item = run.Entries.FirstOrDefault(e => e.ItemId == id);
            string label = item?.Name ?? $"#{id}";
            float chip = Measure(label, 15) + 60 * U;
            if (!first && edge - ImGui.GetItemRectMax().X > chip + 8 * U) ImGui.SameLine();
            first = false;
            var at = ImGui.GetCursorScreenPos();
            bool clicked = ImGui.InvisibleButton($"##unprotect-{id}", new Vector2(chip, 28 * U));
            bool hot = ImGui.IsItemHovered();
            DrawList.AddRectFilled(at, at + new Vector2(chip, 28 * U), Col(hot ? Tint : Hover), 5 * U);
            if (item != null) ItemAt(at + V(4, 4), item, 20 * U);
            Label(at + V(30, 6), label, Text, 15);
            Glyph(at + new Vector2(chip - 14 * U, 14 * U), FontAwesomeIcon.Times, hot ? Bad : Dim, 12);
            if (clicked)
            {
                p.Protected.Remove(id);
                ProtectionChanged(wizard);
            }
            Tip($"从保护名单移除 #{id}");
        }
    }

    private void PermissionDialog(Preferences p, FirstRunGuide? wizard = null)
    {
        if (openPermission)
        {
            ImGui.OpenPopup(PermissionTitle);
            openPermission = false;
        }
        if (!ImGui.BeginPopupModal(PermissionTitle, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
            return;
        try
        {
            if (!ReferenceEquals(permissionTarget, p) || permissionRequest is not { } requested || permissionCharacter == 0 ||
                permissionCharacter != run.Character || run.Active || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                ClearPermissionPrompt();
                ImGui.CloseCurrentPopup();
                return;
            }
            var full = requested == DiscardMode.Full;
            Icon(FontAwesomeIcon.ExclamationTriangle, Warn);
            ImGui.SameLine();
            ImGui.TextColored(Warn, $"启用{CleanupChoices[(int)requested].Name}？");
            var width = 410 * U;
            ImGui.Dummy(new Vector2(width, 1));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
            ImGui.TextUnformatted(full
                ? "每站采集结束后，舍弃本站新采到且通过核对的物品，包括收藏品和升华素材。\n与原有库存堆叠的普通素材会先拆分出新增数量再舍弃。"
                : CautiousDiscardDescription);
            ImGui.TextUnformatted("舍弃收藏品时会自动确认对应的提示弹窗。");
            ImGui.TextUnformatted($"保护名单共 {p.Protected.Count} 种，原有库存和水晶始终保留。单点测试单独授权。");
            ImGui.TextUnformatted(full
                ? "完整舍弃仅授权下一次采集。再次使用前需重新授权。"
                : "授权仅对当前角色生效，重新登录或修改保护名单后仍有效。选择其他清理模式即可取消授权。");
            ImGui.PopTextWrapPos();
            if (wizard != null) ImGui.TextUnformatted("点击引导末页的「完成设置」后，授权才会生效。");
            ImGui.TextColored(Bad, "舍弃后无法找回。");
            ImGui.Checkbox("我了解此操作不可撤销", ref understandsLoss);
            if (Button("取消", false, 130 * U))
            {
                ClearPermissionPrompt();
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.IsWindowAppearing()) ImGui.SetItemDefaultFocus();
            ImGui.SameLine();
            ImGui.BeginDisabled(!understandsLoss);
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.66f, .16f, .13f, 1));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(.83f, .21f, .16f, 1));
            if (ImGui.Button(full ? "仅启用一次" : "授权并记住", new Vector2(180 * U, 0)) && understandsLoss)
            {
                ClearPermissionPrompt();
                if (wizard != null) wizard.SelectCleanup(requested, confirmed: true);
                else SelectCleanup(p, requested, confirmed: true);
                ImGui.CloseCurrentPopup();
            }
            ImGui.PopStyleColor(2);
            ImGui.EndDisabled();
        }
        finally { ImGui.EndPopup(); }
    }

    private const string TestLabel = "单点测试并舍弃";
    private const string TestTip =
        "只采这一站，结束后舍弃本次所得。\n进点后，GLH 会清空 GBR 的临时导航清单并接手采集。";
    private string? TestResultText => run.TestSucceeded switch
    {
        true => "单点测试结束 · 成功",
        false when run.ShowNotice => "单点测试失败 · " + run.Status.Replace("单点测试结束 · ", ""),
        false => "单点测试结束 · 失败",
        null => null
    };
    private Route? describedTest;
    private string testDestination = "";

    private void EnvironmentActions()
    {
        ImGui.Spacing();
        if (run.TestRoute is { } running)
        {
            ImGui.TextWrapped($"单点测试 · {running.Node.Place} · {run.Status}");
            return;
        }
        ImGui.BeginDisabled(run.Active || StartRequested != null);
        if (Button("重新检查"))
        {
            run.ClearTestResult();
            run.Refresh();
        }
        ImGui.EndDisabled();
        Tip(run.Active ? "停止采集后可重新检查。" : "重新检查前置插件、传承录、老主顾和路线。");
        if (run.Active) return;

        var target = run.TestCandidate;
        var issue = run.TestIssue(target);
        ImGui.SameLine(0, 14 * U);
        // A changed selection between mouse-down and mouse-up cancels the click.
        if (!ReferenceEquals(target, describedTest))
        {
            describedTest = target;
            testDestination = target == null ? "" :
                $"{JobName(target.Node.Job)} · {target.Node.Territory} / {target.Node.Place} · " +
                string.Join("、", target.Targets.Prepend(target.Anchor).DistinctBy(e => e.ItemId).Select(e => e.Name));
        }
        ImGui.PushID(testDestination);
        ImGui.BeginDisabled(issue != null || StartRequested != null || EquipRequested != null);
        if (Button(TestLabel) && target != null) RequestStart(target, discardTestYield: true);
        ImGui.EndDisabled();
        Tip(issue ?? TestTip);
        ImGui.PopID();
        ImGui.SameLine(0, 12 * U);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, issue == null ? Text : Muted);
        ImGui.TextWrapped(issue ?? testDestination);
        ImGui.PopStyleColor();
        if (StartRequested == null && TestResultText is { } result)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, run.TestSucceeded == true ? Accent : Warn);
            ImGui.TextWrapped(result);
            ImGui.PopStyleColor();
        }
        ImGui.Spacing();
    }

    private void NavigationChoices(Preferences p, float offset, bool draft)
    {
        var status = run.Startup;
        bool locked = run.Active || StartRequested != null || run.Equipping != null || EquipRequested != null;
        ImGui.AlignTextToFramePadding();
        Icon(status.NavigationLoaded ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.ExclamationCircle,
            status.NavigationLoaded ? Accent : Warn);
        ImGui.SameLine();
        ImGui.TextUnformatted("导航插件");
        Tip("只有一个可用时自动选用。两者都可用时默认使用 Navex，也可以手动切换。");
        ImGui.SameLine(offset);
        Choice("Navex（推荐）", NavigationProvider.Navex, status.Navex);
        ImGui.SameLine(0, 16 * U);
        Choice("vnavmesh", NavigationProvider.Vnavmesh, status.Vnavmesh);

        void Choice(string label, NavigationProvider provider, DependencyState state)
        {
            bool ready = state == DependencyState.Ready;
            ImGui.BeginDisabled(!ready || locked);
            bool clicked = ImGui.RadioButton(label, status.Provider == provider);
            ImGui.EndDisabled();
            if (!ready) Tip(StartupStatus.Describe(state));
            if (!clicked || !ready || locked || status.Provider == provider) return;
            p.Navigation = provider;
            if (!draft) save();
            run.ClearTestResult();
            run.Refresh();
        }
    }

    private void LandingSetting(Preferences p, bool draft)
    {
        ImGui.BeginDisabled(run.Active || StartRequested != null);
        bool random = p.PreferRandomLanding;
        ImGui.BeginDisabled(p.UseGbrLanding);
        SettingToggle("使用 GBR 随机落点", ref random, "从 GBR 记录的站位中随机选择采集位置。", draft: true);
        ImGui.EndDisabled();
        if (p.PreferRandomLanding != random)
        {
            p.PreferRandomLanding = random;
            run.ClearTestResult();
            if (!draft) save();
        }
        float width = ImGui.GetContentRegionAvail().X;
        float right = ImGui.GetCursorPosX() + width;
        float edge = ImGui.GetCursorScreenPos().X + width;
        SettingTitle("提前降落距离", "会尝试提前降落再步行。");
        if (!p.UseGbrLanding)
        {
            ImGui.SameLine(0, 10 * U);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Dim, "0m直达采集点");
        }

        float fixedWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + Measure(FollowGbrLabel) + 14 * U;
        float available = edge - ImGui.GetItemRectMax().X - 16 * U;
        float controls = Math.Min(width, fixedWidth + 220 * U);
        if (available >= fixedWidth + 100 * U)
            ImGui.SameLine(right - Math.Min(controls, available));
        else
            ImGui.SetCursorPosX(right - controls);

        bool inherit = p.UseGbrLanding;
        if (ImGui.Checkbox(FollowGbrLabel, ref inherit))
        {
            p.UseGbrLanding = inherit;
            run.ClearTestResult();
            if (!draft) save();
        }
        Tip("沿用 GBR 的距离和随机落点设置。");
        ImGui.SameLine(0, 14 * U);
        ImGui.BeginDisabled(inherit);
        int distance = p.CustomLandingDistance;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.SliderInt("##landing-distance", ref distance, 0, Preferences.MaxLandingDistance, "%d 米",
            ImGuiSliderFlags.AlwaysClamp))
        {
            p.CustomLandingDistance = distance;
            run.ClearTestResult();
        }
        if (ImGui.IsItemDeactivatedAfterEdit() && !draft) save();
        ImGui.EndDisabled();
        ImGui.EndDisabled();
    }

    private static async Task<string?> ExportLog(DiagnosticLog file)
    {
        try { return await file.ExportAsync().ConfigureAwait(false); }
        catch (Exception) { return null; }
    }

    private void LogControls(DiagnosticLog file)
    {
        bool exporting = logExport is { IsCompleted: false };
        ImGui.BeginDisabled(exporting);
        if (Button(exporting ? "正在导出…" : "一键导出日志"))
        {
            run.WriteStatus();
            logExport = ExportLog(file);
        }
        ImGui.EndDisabled();
        Tip("打包当前状态、GLH.log 和最近 24 小时内的 GLH.log.old，仅保存到本机。");
        ImGui.SameLine();
        if (Button("记录当前状态")) run.WriteStatus();
        ImGui.SameLine();
        if (Button("复制日志路径")) ImGui.SetClipboardText(file.Path);
        if (logExport is { IsCompletedSuccessfully: true } done)
        {
            if (done.Result is { } archive)
            {
                ImGui.TextWrapped($"已导出 · {archive}");
                if (Button("复制压缩包路径")) ImGui.SetClipboardText(archive);
            }
            else ImGui.TextColored(Warn, "导出失败，请检查日志文件、磁盘空间和写入权限后重试。");
        }
        ImGui.TextWrapped($"本地日志 · {file.Path}");
        if (file.Error is { } error) ImGui.TextColored(Warn, error);
        ImGui.TextColored(Dim, $"输入 {Plugin.Command} status 可记录当前状态。GLH.log.old 超过 24 小时自动清理。");
    }

    private void DiagnosticSettings(Preferences p)
    {
        void CheckLine(string label, bool ok, string detail, string? failure = null)
        {
            Icon(ok ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.ExclamationCircle, ok ? Accent : Warn);
            ImGui.SameLine();
            ImGui.TextUnformatted(label);
            ImGui.SameLine(275 * U);
            ImGui.PushStyleColor(ImGuiCol.Text, ok ? Muted : Warn);
            ImGui.TextWrapped(ok ? detail : failure ?? detail);
            ImGui.PopStyleColor();
        }
        var compatibility = run.Startup.GbrCompatibility;
        CheckLine("GatherBuddy Reborn", run.Startup.GbrIssue == null, compatibility ?? "已加载", compatibility ?? "未就绪");
        if (run.Startup.RecoveryIssue != null)
            ImGui.TextWrapped("内置脱困当前不可用，已改用 GBR 自带脱困。详细原因见调试日志。");
        NavigationChoices(p, Math.Clamp(ImGui.GetContentRegionAvail().X - 295 * U, 110 * U, 275 * U), draft: false);
        LandingSetting(p, draft: false);
        CheckLine("Lifestream（中转）", run.Startup.LifestreamReady, "可用", StartupStatus.Describe(run.Startup.Lifestream));
        if (!run.Startup.LifestreamReady)
            ImGui.TextWrapped("经田园郡自动前往龙堡内陆低地需要启用 Lifestream。\n暂不可用时可手动进入该区域，其他区域照常采集。");
        CheckLine("采集笔记", run.Entries.Count > 0, $"已读取 {run.Entries.Count} 种", "尚未读取");
        EnvironmentActions();
        FolkloreCheck();
        int stations = run.Plans.Count + run.Upcoming.Count;
        CheckLine("路线试算", stations > 0, $"可规划 {stations} 站", "没有可去的采集点");
        if (run.Upcoming.Count > 0)
            Tip($"当前有 {run.Plans.Count} 站可采，另有 {run.Upcoming.Count} 站需要等待限时采集点开放。");
        ImGui.TextWrapped($"可在「采集」中指定各职业套装。选择「{FollowGbrLabel}」时，套装名称取自 GBR 的「通用 → 套装名称」。");
        if (ImGui.CollapsingHeader("调试日志###settings-debug"))
        {
            if (run.Diagnostics is { } file) LogControls(file);
            var details = run.DebugInfo;
            if (string.IsNullOrWhiteSpace(details))
            {
                ImGui.TextColored(Dim, "暂无调试信息");
                return;
            }
            if (Button(Environment.TickCount64 < debugCopiedUntil ? "已复制" : "复制日志", false, 96 * U))
            {
                ImGui.SetClipboardText(details);
                debugCopiedUntil = Environment.TickCount64 + 1400;
            }
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(details);
            ImGui.PopTextWrapPos();
        }
    }
}
