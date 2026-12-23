using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private const int LaneMinutes = 12 * 60;
    private sealed class LaneBlock(int start, int end)
    {
        public readonly int Start = start;
        public int End = end, Row;
        public readonly List<Route> Stops = [];
    }

    private readonly List<LaneBlock> laneBlocks = [];
    private IReadOnlyList<Route>? lanePlans, laneUpcoming;
    private Route? laneCurrent;
    private int laneMinute = -1, laneRows;
    private uint? laneFocus;

    // Called at the start of Station, before the off-screen row shortcut.
    private void FocusLaneStation(Route route, int group)
    {
        if (group != 0 || laneFocus != route.Node.BaseId) return;
        laneFocus = null;
        expanded.Add((route.Node.BaseId, group));
        ImGui.SetScrollY(Math.Max(0, ImGui.GetCursorPosY() - 3 * U));
    }

    private void UpdateLane(int et)
    {
        if (laneMinute == et && ReferenceEquals(lanePlans, run.Plans) &&
            ReferenceEquals(laneUpcoming, run.Upcoming) && ReferenceEquals(laneCurrent, DisplayRoute)) return;
        laneMinute = et;
        lanePlans = run.Plans;
        laneUpcoming = run.Upcoming;
        laneCurrent = DisplayRoute;
        laneBlocks.Clear();
        laneRows = 0;
        var groups = new Dictionary<(int, int), LaneBlock>();
        var seen = new HashSet<uint>();
        void Add(Route r)
        {
            var n = r.Node;
            if (n.Kind != NodeKind.Timed || !seen.Add(n.BaseId)) return;
            // Include the remainder of an open window or the next opening, even across midnight.
            int start = r.OpensFrom(et);
            if (start is < 0 or >= LaneMinutes) return;
            int end = start + Routes.Left(n, (et + start) % 1440);
            if (end <= start) return;
            if (!groups.TryGetValue((start, end), out var block))
                groups[(start, end)] = block = new(start, end);
            block.Stops.Add(r);
        }
        foreach (var r in lanePlans)
            if (r.Node.BaseId != laneCurrent?.Node.BaseId) Add(r);
        foreach (var r in laneUpcoming)
            if (r.Node.BaseId != laneCurrent?.Node.BaseId) Add(r);
        if (laneCurrent != null) Add(laneCurrent);

        // Share a button for simultaneous stops. Merge only overlapping overflow on row three.
        var tails = new LaneBlock?[3];
        foreach (var block in groups.Values.OrderBy(b => b.Start).ThenBy(b => b.End))
        {
            int row = Array.FindIndex(tails, t => t == null || t.End <= block.Start);
            if (row < 0)
            {
                var tail = tails[^1]!;
                tail.End = Math.Max(tail.End, block.End);
                tail.Stops.AddRange(block.Stops);
                continue;
            }
            laneRows = Math.Max(laneRows, row + 1);
            block.Row = row;
            tails[row] = block;
            laneBlocks.Add(block);
        }
    }

    private float TimeLane(Vector2 at, float width)
    {
        laneFocus = null;
        if (run.World == null || EtMinute < 0 || width < 100 * U) return 0;
        UpdateLane(EtMinute);
        if (laneRows == 0) return 0;

        float step = (laneRows == 3 ? 20 : 25) * U;
        float ticks = laneRows * step;
        string clock = Clock(laneMinute);
        float inset = Math.Max(62 * U, Measure(clock, 19) + 8 * U);
        float span = width - inset;
        var axis = at + new Vector2(inset, 0);
        Label(at, clock, Text, 19);
        Label(at + V(0, 21), "ET", Dim, 13);
        ImGui.SetCursorScreenPos(at);
        ImGui.InvisibleButton("##laneClock", new Vector2(inset, ticks + 14 * U));
        Tip("艾欧泽亚时间 · 未来 12 小时的限时采集点");
        float X(int offset) => span * Math.Min(offset, LaneMinutes) / LaneMinutes;
        for (int t = (laneMinute + 119) / 120 * 120; t < laneMinute + LaneMinutes; t += 120)
        {
            float x = X(t - laneMinute);
            var pt = axis + new Vector2(x, ticks);
            DrawList.AddLine(pt, pt + V(0, 13), Col(Border));
            if (x + 21 * U < span) Label(pt + V(4, 0), $"{t / 60 % 24:00}", Dim, 12);
        }

        for (int i = 0; i < laneBlocks.Count; i++)
        {
            var b = laneBlocks[i];
            float left = Math.Min(X(b.Start), span - 3 * U);
            float w = Math.Max(3 * U, X(b.End) - left - 2 * U);
            var pos = axis + new Vector2(left, b.Row * step);
            var size = new Vector2(w, step - 2 * U);
            ImGui.SetCursorScreenPos(pos);
            if (ImGui.InvisibleButton($"##laneStop{i}", size))
                laneFocus = b.Stops.FirstOrDefault(r => r.Node.BaseId != laneCurrent?.Node.BaseId)?.Node.BaseId;
            bool hot = ImGui.IsItemHovered();
            DrawList.AddRectFilled(pos, pos + size, Col(hot ? Hover : b.Start == 0 ? Tint : Card), 3 * U);
            float icon = step - 8 * U, used = 4 * U;
            int count = b.Stops.Count;
            int shown = Math.Clamp((int)((w - 4 * U) / (icon + 3 * U)), 0, Math.Min(count, 3));
            while (shown > 1 && shown < count && used + shown * (icon + 3 * U) + 22 * U > w) shown--;
            for (int j = 0; j < shown; j++)
            {
                var stop = b.Stops[j];
                ItemAt(pos + new Vector2(used, 1.5f * U), stop.Sublime?.Result ?? stop.Anchor, icon);
                used += icon + 3 * U;
            }
            var name = count == 1 ? b.Stops[0].Node.Place : count > shown ? $"+{count - shown}" : "";
            if (shown > 0 && w - used > 15 * U)
                Label(pos + new Vector2(used, (step - 18 * U) * .5f), name, hot || b.Start == 0 ? Text : Muted, 13, w - used - 2 * U);
            float part = w / count;
            for (int j = 0; j < count; j++)
            {
                var bar = pos + new Vector2(j * part, size.Y - 3 * U);
                var color = b.Stops[j].Node.Job == GatheringJob.Miner ? LeftColor : RightColor;
                DrawList.AddRectFilled(bar, bar + new Vector2(part > 4 * U ? part - U : part, 3 * U), Col(color));
            }
            if (!hot) continue;
            var lines = b.Stops.Select(r =>
                $"{LocationOf(r.Node)} · {JobName(r.Node.Job)} · ET {Timings(r)}\n{string.Join("、", r.Targets.Select(e => e.Name))}");
            var hint = b.Stops.Any(r => r.Node.BaseId != laneCurrent?.Node.BaseId)
                ? "点击定位并展开这个时段的第一站" : "当前站点";
            Tip(string.Join("\n\n", lines) + "\n" + hint);
        }
        DrawList.AddLine(axis, axis + new Vector2(0, ticks + 13 * U), Col(Text), 1.5f * U);
        return ticks + 19 * U;
    }
}
