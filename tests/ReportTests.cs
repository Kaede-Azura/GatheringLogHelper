using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class ReportTests
{
    internal static void Run()
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"Reports: {label}");
        }

        var node = new GatheringNode(11, 22, GatheringJob.Miner, 0, 90, 1, "地区", "地点", NodeKind.Regular, []);
        var ore = new GatheringEntry(500, 501, "铁矿", 90, false, false, false, [node]);
        Route[] skipped = [new(node, ore, [ore], 0, 0)];
        var visits = new Visits();
        visits.Record(skipped[0], 0, 0, 0, "失败");
        var history = new Queue<RunEvent>([
            new("23:59:59", "获得 铁矿", EventKind.Added),
            new("23:59:59", "正在提纯", EventKind.Detail)]);
        List<RunEvent> bag = [new("23:59:59", "仅预览 · 铁矿 × 1", Detail: "背包 3，格 6", ItemId: 500)];
        history.Enqueue(new("00:00:00", "采集没有得到游戏回应", EventKind.Issue, "技能 815 · 状态码 0"));
        bag.Add(new("00:00:00", "请查看铁矿", EventKind.Issue, ItemId: 500));
        bag.Add(new("00:00:00", "没有异常记录", ItemId: 999));
        string[] registered = ["铁矿", "铜矿"];
        long revision = 3, cleanup = 3;
        var cache = new RunReportCache();
        void Update() => cache.Update(revision, history, cleanup, bag, registered, skipped, visits, [ore]);

        Update();
        var first = cache.History;
        var bags = cache.BagEvents;
        var reasons = cache.Skips;
        var text = cache.RegistrationText;
        Check(first[0].Stamp == "23:59:59" && first[0].Message == "获得 铁矿" && first[0].Gain &&
              first[0].Visible(0) && !first[0].Visible(1), "normal event and timestamp");
        Check(!first[1].Visible(0) && !first[1].Visible(1) && first[1].Visible(2) &&
              first[2].Visible(0) && first[2].Visible(1), "durability hidden unless important or all");
        Check(bags[0].Item == ore && bags[0].Message == "仅预览 · 铁矿 × 1" && bags[0].Raw.Contains("#500") &&
              !bags[0].Message.Contains("背包 3") && bags[0].Raw.Contains("背包 3") &&
              bags[1].Visible(1) && bags[1].Message == "请查看铁矿" &&
              bags[2].Item == null && !bags[2].Visible(1) && bags[2].Message == bag[2].Message,
              "item identity, visibility and category do not depend on words");
        Check(!first[2].Message.Contains("815") && first[2].Raw.Contains("技能 815") && first[2].Problem,
              "technical context is available only in the debug record");
        Check(text == "铁矿、铜矿" && reasons.Length == 2, "registration and skip summaries");
        var snapshot = new RunReport(DateTime.Now, TimeSpan.Zero, 2, 0, 0, 0, 0, "", "",
            history.ToArray(), bag.ToArray(), registered.ToArray(), reasons);
        var archived = new RunReportCache(snapshot, [ore]);
        var timeline = cache.Timeline;
        var raw = string.Join(Environment.NewLine, first[0].Raw, first[1].Raw, bags[0].Raw,
            first[2].Raw, bags[1].Raw, bags[2].Raw);
        Check(archived.CopyText() == raw && cache.CopyText() == raw, "raw copy is unfiltered and chronological");
        Update();
        Check(cache.Timeline == timeline && cache.History == first && cache.BagEvents == bags && cache.Skips == reasons &&
              ReferenceEquals(text, cache.RegistrationText), "unchanged frames keep cached data");

        history.Dequeue();
        history.Enqueue(new("", "新记录"));
        ++revision;
        Update();
        Check(cache.History[0] == first[1] && cache.History[1] == first[2] &&
              cache.History[^1].Raw == "新记录" && cache.BagEvents == bags, "reuse surviving history rows");
        var rotated = cache.History;
        bag.RemoveRange(0, 2);
        bag.AddRange([new("", "背包变化"), new("", "查看背包", EventKind.Issue)]);
        cleanup += 2;
        Update();
        Check(cache.History == rotated && cache.BagEvents[0] == bags[2] &&
              cache.BagEvents[^1].Visible(1) && cache.Timeline[^1].Raw == "查看背包", "multiple bag updates between frames");
        registered[0] = "银矿";
        skipped[0] = skipped[0] with { Node = node with { Place = "新地点" } };
        visits.Record(skipped[0], 1, 0, 0, "重试");
        Update();
        Check(cache.Skips.Length == 2 && cache.Skips[0].Contains("新地点") && cache.Skips[1].Contains("重试") &&
              cache.RegistrationText == "银矿、铜矿" && cache.History == rotated,
            "updated skip reasons and registration text without log changes");
        history.Clear();
        bag.Clear();
        ++revision;
        ++cleanup;
        Update();
        Check(cache.CopyText() == "" && archived.CopyText() == raw && archived.RegistrationText == text &&
              archived.Skips == reasons, "cleared live session does not mutate archived rows");
        history.Enqueue(new("", "单点测试结束"));
        history.Enqueue(new("", "单点测试结束", EventKind.Issue));
        revision += 2;
        Update();
        Check(!cache.History[0].Visible(1) && cache.History[1].Visible(1), "same words, distinct event types");

        var retained = new List<RunEvent>(RunHistory.Capacity);
        void Append(string message, EventKind kind)
        {
            RunHistory.Append(retained, new("", message, kind));
            ++revision;
        }
        void Refresh() => cache.Update(revision, retained, cleanup, bag, registered, skipped, visits, [ore]);
        Append("未确认", EventKind.Issue);
        Append("旧动作", EventKind.Detail);
        Append("已登记", EventKind.Added);
        bag.Add(new("", "背包核对", EventKind.Issue));
        ++cleanup;
        Append("新动作", EventKind.Detail);
        for (int i = 0; i < 196; ++i) Append($"导航 {i}", EventKind.Normal);
        Refresh();
        var full = cache.History;
        Append("操作", EventKind.Detail);
        Check(full.Length == 200 && retained.Count == 200 &&
              retained[2].Message == "新动作", "drop the oldest detail first");
        Append("新导航", EventKind.Normal);
        Append("新问题", EventKind.Issue);
        Append("新登记", EventKind.Added);
        Refresh();
        Check(cache.History.Length == 200 && cache.History[0] == full[0] && cache.History[1] == full[2] &&
              cache.History[2] == full[6] && cache.History[^4].Message == "操作" && cache.History[^1].Gain &&
              cache.Timeline.Where(l => l.Visible(1)).Select(l => l.Message)
                  .SequenceEqual(["未确认", "背包核对", "新问题"]) &&
              cache.CopyText().StartsWith(string.Join(Environment.NewLine, "未确认", "已登记", "背包核对", "导航 2")),
              "evict interior details before normals, reuse rows and preserve chronological exports");

        retained.Clear();
        for (int i = 0; i < 140; ++i) Append($"登记 {i}", EventKind.Added);
        Append("最近第 60 条", EventKind.Detail);
        for (int i = 0; i < 59; ++i) Append($"问题 {i}", EventKind.Issue);
        Append("导航", EventKind.Normal);
        Check(retained.Count == 200 && retained[0].Message == "登记 1" && retained[^61].Message == "最近第 60 条",
              "the oldest gain makes room while all 60 recent entries are protected");
        Append("提纯", EventKind.Detail);
        Refresh();
        Check(cache.History[0].Message == "登记 1" && cache.History[^3].Message == "问题 58" &&
              cache.History[^2].Message == "导航" && cache.History[^1].Message == "提纯" &&
              cache.BagEvents.Single().Message == "背包核对", "the detail becomes eligible after leaving the recent tail");

        retained.Clear();
        bag.Clear();
        ++cleanup;
        EventKind[] station = [EventKind.Normal, EventKind.Normal, EventKind.Detail, EventKind.Detail,
            EventKind.Added, EventKind.Detail, EventKind.Added];
        List<RunEvent> written = [];
        for (int i = 1; i <= 150; ++i)
        {
            foreach (var kind in station)
            {
                var entry = new RunEvent("", $"第 {i} 站 · {kind} · {written.Count}", kind);
                written.Add(entry);
                RunHistory.Append(retained, entry);
                ++revision;
                Check(retained.Count == Math.Min(200, written.Count) &&
                      retained.TakeLast(60).SequenceEqual(written.TakeLast(60)), "every new event retains the latest 60");
            }
            if (i != 120) continue;
            var stopped = new List<RunEvent>(retained);
            RunHistory.Append(stopped, new("", "采集异常，已停止", EventKind.Issue));
            var failure = new RunReportCache();
            failure.Update(1, stopped, 0, [], [], [], visits, []);
            Check(failure.Timeline.Last().Visible(1) && failure.History[^3].Visible(2) && !failure.History[^3].Visible(0) &&
                  failure.CopyText().EndsWith(string.Join(Environment.NewLine,
                      written.TakeLast(59).Select(e => e.Raw).Append("采集异常，已停止"))),
                  "station 120 failure retains preceding actions in the full log and export");
        }
        Refresh();
        var beforeFinish = cache.History;
        Check(beforeFinish.Count(row => row.Gain) == 157 && beforeFinish.Select(row => row.Entry.Sequence).SequenceEqual(
                  retained.Select(e => e.Sequence).Order()), "150 stations retain older gains and chronological order");
        Append("已达到目标", EventKind.Normal);
        Refresh();
        Check(cache.History[^2] == beforeFinish[^1] && cache.History[^1].Visible(0) &&
              cache.CopyText().EndsWith("已达到目标"), "normal completion is recorded even when full");
        Console.WriteLine("PASS: report caching, filters, recent 60, 150-station priority retention and archives.");
    }
}
