using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private static readonly string[] EventFilters = ["重要", "问题", "全部"];
    private readonly ConditionalWeakTable<RunReport, RunReportCache> archivedRecords = new();
    private RunReportCache? liveRecords, displayedRecords;
    private DateTime? liveStartedAt;
    private string LiveResult => run.Active ? run.Status : run.LastResult;

    private void ResetRecords()
    {
        archivedRecords.Clear();
        liveRecords = displayedRecords = null;
        liveStartedAt = selectedReport = null;
        resetEventScroll = true;
        copiedUntil = 0;
    }

    private RunReportCache RecordRows(RunReport? report)
    {
        if (report != null)
        {
            if (!archivedRecords.TryGetValue(report, out var rows))
            {
                rows = new RunReportCache(report, run.Entries);
                archivedRecords.Add(report, rows);
            }
            return rows;
        }
        if (liveRecords == null || liveStartedAt != run.StartedAt)
        {
            liveRecords = new();
            liveStartedAt = run.StartedAt;
        }
        liveRecords.Update(run.HistoryRevision, run.History, run.CleanupRevision, run.CleanupHistory,
            run.Registrations, run.Skipped, run.Visits, run.Entries);
        return liveRecords;
    }

    private void History(Preferences p)
    {
        float width = ImGui.GetContentRegionAvail().X;
        Header("运行记录");
        for (int i = 0; i < EventFilters.Length; i++)
        {
            if (i == 0) ImGui.SameLine(width - 196 * U);
            else ImGui.SameLine();
            if (Button(EventFilters[i], historyFilter == i, 60 * U))
            {
                historyFilter = i;
                resetEventScroll = true;
            }
        }
        Rule(ImGui.GetCursorScreenPos(), width, U, true);
        ImGui.Dummy(V(0, 6));
        if (run.History.Count == 0 && run.Reports.Count == 0)
        {
            var center = ImGui.GetCursorScreenPos() + ImGui.GetContentRegionAvail() * .5f;
            Glyph(center - V(0, 38), FontAwesomeIcon.History, Dim, 25);
            Middle(center, "还没有运行记录，开始采集后会显示在这里。", Text, 16);
            return;
        }
        // A null report is the live session. Archives are fixed snapshots owned by the controller.
        RunReport? selected = null;
        if (selectedReport.HasValue)
        {
            foreach (var old in run.Reports)
                if (old.StartedAt == selectedReport) { selected = old; break; }
            if (selected == null) selectedReport = null;
        }
        float h = Math.Max(220 * U, ImGui.GetContentRegionAvail().Y);
        float w = Math.Clamp(width * .235f, 137 * U, 178 * U);
        ImGui.BeginChild("##history-sessions", new Vector2(w, h));
        try
        {
            for (int index = 0; index <= run.Reports.Count; ++index)
            {
                var report = index == 0 ? null : run.Reports[index - 1];
                bool chosen = ReferenceEquals(selected, report);
                var pos = ImGui.GetCursorScreenPos();
                var box = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), 54 * U);
                if (ImGui.InvisibleButton("##session-" + index, box))
                {
                    selected = report;
                    selectedReport = report?.StartedAt;
                    resetEventScroll = true;
                }
                if (chosen || ImGui.IsItemHovered())
                    DrawList.AddRectFilled(pos, pos + box, Col(chosen ? Card : Hover), 6 * U);
                var time = report?.Elapsed ?? run.Elapsed;
                var title = report == null ? (run.Active ? "本次运行" : "最近一次") : $"{report.StartedAt:MM-dd HH:mm}";
                Label(pos + V(11, 8), title, chosen ? Accent : Text, 16);
                Label(pos + V(11, 30), $"+{report?.Added ?? run.Added} · {(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}",
                    Muted, 13, box.X - 15 * U);
                if (ImGui.IsItemHovered())
                    Tip($"{report?.StartedAt ?? run.StartedAt:yyyy-MM-dd HH:mm:ss}  {report?.Result ?? LiveResult}");
            }
        }
        finally { ImGui.EndChild(); }
        ImGui.SameLine();
        ImGui.BeginChild("##history-detail", new Vector2(0, h));
        try { ReportDetail(selected); }
        finally { ImGui.EndChild(); }
    }

    private void ReportDetail(RunReport? report)
    {
        var rows = RecordRows(report);
        if (!ReferenceEquals(rows, displayedRecords))
        {
            resetEventScroll = true;
            copiedUntil = 0;
            displayedRecords = rows;
        }
        var origin = ImGui.GetCursorScreenPos();
        float width = ImGui.GetContentRegionAvail().X;
        void Total(int i, string caption, int value)
        {
            var at = origin + new Vector2(width / 6 * i, 0);
            Label(at + V(0, 2), i == 0 ? $"+{value}" : value.ToString(), i == 0 ? Accent : Text, 20);
            Label(at + V(0, 27), caption, Muted, 14);
        }
        Total(0, "新增", report?.Added ?? run.Added);
        Total(1, "跳过或重试", rows.Skips.Length);
        Total(2, "新增隐藏", report?.Hidden ?? run.HiddenAdded);
        Total(3, "新增升华", report?.Sublime ?? run.SublimeAdded);
        Total(4, "已舍弃", report?.Discarded ?? run.Discarded);
        Total(5, "已保护", report?.Protected ?? run.ProtectedCount);
        ImGui.Dummy(V(0, 47));
        string result = report?.Result ?? LiveResult;
        if (result.Length > 0) ImGui.TextWrapped(result);
        ImGui.Separator();
        var available = ImGui.GetContentRegionAvail().Y;
        var debugHeight = showRawLog ? Math.Clamp(available * .34f, 78 * U, 136 * U) : 0;
        ImGui.BeginChild("##events",
            new Vector2(0, Math.Max(92 * U, available - 52 * U - debugHeight)));
        try
        {
            if (resetEventScroll) { ImGui.SetScrollY(0); resetEventScroll = false; }
            int registrations = report?.Registrations.Length ?? run.Registrations.Count;
            if (historyFilter != 1 && registrations > 0 &&
                ImGui.CollapsingHeader($"新增登记 · {registrations} 种###new-entries"))
                ImGui.TextWrapped(rows.RegistrationText);
            foreach (var reason in rows.Skips) ImGui.TextColored(Warn, reason);
            bool shown = rows.Skips.Length > 0;
            if (historyFilter != 1 && rows.BagEvents.Length > 0 &&
                ImGui.CollapsingHeader($"背包核对 · {report?.Cleanup ?? run.Cleanup}###bag-events"))
            {
                for (int i = rows.BagEvents.Length - 1; i >= 0; --i)
                {
                    var line = rows.BagEvents[i];
                    if (!line.Visible(historyFilter)) continue;
                    HistoryLine(line, line.Problem);
                    shown = true;
                }
            }
            var events = historyFilter == 1 ? rows.Timeline : rows.History;
            for (int i = events.Length - 1; i >= 0; --i)
            {
                var line = events[i];
                if (!line.Visible(historyFilter)) continue;
                HistoryLine(line, line.Problem);
                shown = true;
            }
            if (!shown) ImGui.TextColored(Muted, historyFilter == 1 ? "没有异常记录" : "没有符合筛选条件的记录");
        }
        finally { ImGui.EndChild(); }
        var debugWidth = Math.Max(80 * U, ImGui.GetContentRegionAvail().X - 105 * U);
        var debugPos = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##raw-log", new Vector2(debugWidth, 30 * U))) showRawLog = !showRawLog;
        Glyph(debugPos + V(12, 15), FontAwesomeIcon.Terminal, Muted, 14);
        Label(debugPos + V(30, 7), "调试日志", ImGui.IsItemHovered() ? Text : Muted, 15);
        Glyph(debugPos + new Vector2(debugWidth - 15 * U, 15 * U),
            showRawLog ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight, Dim, 12);
        ImGui.SameLine();
        if (Button(Environment.TickCount64 < copiedUntil ? "已复制" : "复制日志", false, 96 * U))
        {
            ImGui.SetClipboardText(rows.CopyText());
            copiedUntil = Environment.TickCount64 + 1400;
        }
        if (showRawLog && debugHeight > 0)
        {
            ImGui.BeginChild("##history-raw", new Vector2(0, debugHeight), true);
            try
            {
                ImGui.PushTextWrapPos(0);
                try { foreach (var line in rows.Timeline) ImGui.TextUnformatted(line.Raw); }
                finally { ImGui.PopTextWrapPos(); }
            }
            finally { ImGui.EndChild(); }
        }
    }

    private void HistoryLine(ReportLine line, bool problem)
    {
        var pos = ImGui.GetCursorScreenPos();
        float w = ImGui.GetContentRegionAvail().X;
        ImGui.Dummy(new Vector2(Math.Max(w, 1), 26 * U));
        if (!ImGui.IsItemVisible()) return;
        if (line.Stamp.Length > 0) Label(pos + V(1, 6), line.Stamp, Dim, 13);
        var color = problem ? Warn : line.Gain ? Accent : Muted;
        if (line.Item != null) ItemAt(pos + V(66, 3), line.Item, 20 * U);
        else Glyph(pos + V(76, 13), problem ? FontAwesomeIcon.ExclamationTriangle : line.Bag ? FontAwesomeIcon.Archive :
                line.Gain ? FontAwesomeIcon.Plus : FontAwesomeIcon.Clock, color, 13);
        Label(pos + V(93, 5), line.Message, problem ? Warn : Text, 15, w - 99 * U);
        DrawList.AddLine(pos + V(0, 28), pos + new Vector2(w, 28 * U), Col(Card));
        Tip(line.Message);
    }
}
