using System.Diagnostics;
using GatheringLogHelper.Core;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

// Optional offline microbenchmarks. Reuse CatalogTests' CN data and keep fixture creation,
// game reads and ImGui rendering outside the measured loops. Timings are not pass/fail gates.
internal static class PerformanceTests
{
    internal static void Run(GatheringEntry[] rows)
    {
        Console.WriteLine("Offline managed work only, median of 7 paired batches (256 operations each).");
        Scan(rows);
        Reports(rows);
    }

    private static void Scan(GatheringEntry[] rows)
    {
        // Both implementations read the same simulated character flags and tome state.
        var flags = new bool[rows.Max(e => e.GatheringItemId) + 1];
        for (int i = 0; i < rows.Length; i++) flags[rows[i].GatheringItemId] = i % 4 != 0;
        var books = rows.SelectMany(e => e.Nodes).Where(n => n.FolkloreItemId != 0)
            .Select(n => (n.FolkloreItemId, n.Job)).Distinct()
            .ToDictionary(k => k, k => k.FolkloreItemId % 2 == 0 ? FolkloreState.Unlocked : FolkloreState.Locked);
        Func<uint, bool> gathered = id => flags[id];
        Func<GatheringNode, FolkloreState> tome = node => books[(node.FolkloreItemId, node.Job)];
        var current = GatheringLogService.RefreshSnapshot(rows, gathered, tome);
        var original = current;
        Verify(Rebuild(rows, gathered, tome), current);
        current = GatheringLogService.RefreshSnapshot(current, gathered, tome);
        if (!ReferenceEquals(current, original))
            throw new InvalidOperationException("Unchanged log did not reuse its snapshot.");

        uint id = rows[0].GatheringItemId;
        flags[id] = true;
        current = GatheringLogService.RefreshSnapshot(current, gathered, tome);
        if (original[0].Gathered || !current[0].Gathered)
            throw new InvalidOperationException("A new registration was missed or mutated the prior snapshot.");
        flags[id] = false;
        current = GatheringLogService.RefreshSnapshot(current, gathered, tome);
        Verify(Rebuild(rows, gathered, tome), current);

        Compare($"Unchanged log ({rows.Length} entries, {flags.Count(b => b)} registered, {books.Count} tome keys)",
            () => Rebuild(rows, gathered, tome).Length,
            () => (current = GatheringLogService.RefreshSnapshot(current, gathered, tome)).Count);
    }

    private static void Verify(GatheringEntry[] expected, IReadOnlyList<GatheringEntry> actual)
    {
        if (expected.Length != actual.Count) throw new InvalidOperationException("Log size changed.");
        for (int i = 0; i < expected.Length; i++)
        {
            var a = expected[i];
            var b = actual[i];
            if (a.ItemId != b.ItemId || a.Gathered != b.Gathered || !a.Nodes.SequenceEqual(b.Nodes))
                throw new InvalidOperationException($"Log mismatch at {a.Name}.");
        }
    }

    // Pre-cache Scan (0.2.0.8), with the two external queries replaced by the same delegates.
    private static GatheringEntry[] Rebuild(GatheringEntry[] rows, Func<uint, bool> gathered,
        Func<GatheringNode, FolkloreState> tome)
    {
        var books = new Dictionary<(uint, GatheringJob), FolkloreState>();
        var result = new GatheringEntry[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            var entry = rows[i];
            GatheringNode[]? updated = null;
            for (int j = 0; j < entry.Nodes.Count; j++)
            {
                var node = entry.Nodes[j];
                if (node.FolkloreItemId == 0) continue;
                var key = (node.FolkloreItemId, node.Job);
                if (!books.TryGetValue(key, out var state)) books[key] = state = tome(node);
                if (state == node.FolkloreStatus) continue;
                updated ??= entry.Nodes.ToArray();
                updated[j] = node with { FolkloreStatus = state };
            }
            if (updated != null) entry = entry with { Nodes = updated };
            result[i] = gathered(entry.GatheringItemId) ? entry with { Gathered = true } : entry;
        }
        return result;
    }

    // Only the legacy baseline inferred event types from the message.
    private static readonly string[] ProblemTerms =
        ["跳过", "超时", "异常", "失败", "未通过", "未确认", "未核实", "不符", "无法", "不可用", "已满", "失效", "已改变", "外部", "不允许"];

    private static void Reports(GatheringEntry[] rows)
    {
        var lines = rows.Select((e, i) => i % 17 == 0
            ? $"10:01:00  跳过 · {e.Name} · 超时" : $"10:01:00  采集 {e.Name} · 耐久 3/4").ToArray();
        var historyBefore = new Queue<string>(lines.Take(200));
        var events = lines.Select((line, i) => new RunEvent("", line, i % 17 == 0 ? EventKind.Issue : EventKind.Detail)).ToArray();
        var historyAfter = new Queue<RunEvent>(events.Take(200));
        int before = 200, after = 200;
        var bags = rows.Take(150).Select((e, i) => i % 13 == 0
            ? $"10:01:00  未提交 {e.Name} #{e.ItemId}" : $"10:01:00  清理计划 · 丢弃 {e.Name} #{e.ItemId} × 1").ToList();
        var bagEvents = bags.Select((line, i) => new RunEvent("", line, i % 13 == 0 ? EventKind.Issue : EventKind.Normal)).ToList();
        var names = rows.Take(40).Select(e => e.Name).ToList();
        var skipped = rows.Take(3).Select(e => new Route(e.Nodes[0], e, [e], 0, 0)).ToArray();
        var visits = new Visits();
        var cache = new RunReportCache();

        void Rotate(Queue<string> history, ref int revision)
        {
            history.Dequeue();
            history.Enqueue(lines[revision++ % lines.Length]);
        }

        // Reproduce the old live report snapshot and the "问题" filter before rendering.
        int Before(bool rotate)
        {
            if (rotate) Rotate(historyBefore, ref before);
            var report = new
            {
                History = historyBefore.ToArray(), BagEvents = bags.ToArray(), Registrations = names.ToArray(),
                Skips = skipped.Select(r => $"已跳过 · {r.Node.Territory} · {r.Node.Place} · {r.Anchor.Name}")
                    .Concat(visits.Reasons.Values).Distinct().ToArray()
            };
            int sum = 0;
            foreach (var line in report.BagEvents.Reverse().Where(line =>
                         ProblemTerms.Any(line.Contains) || line.Contains("未提交")))
                sum += line.Length;
            foreach (var line in report.History.Reverse())
                if (ProblemTerms.Any(line.Contains)) sum += line.Length;
            return sum;
        }

        int After(bool rotate)
        {
            if (rotate)
            {
                historyAfter.Dequeue();
                historyAfter.Enqueue(events[after++ % events.Length]);
            }
            cache.Update(after, historyAfter, 1, bagEvents, names, skipped, visits, rows);
            int sum = 0;
            var timeline = cache.Timeline;
            for (int i = timeline.Length - 1; i >= 0; --i)
                if (timeline[i].Visible(1)) sum += timeline[i].Raw.Length;
            return sum;
        }

        if (Before(false) != After(false) || Before(true) != After(true) || cache.History[^1].Raw != lines[200])
            throw new InvalidOperationException("Report filtering or fixed-length queue rotation mismatch.");
        Compare("Report problems (200 history + 150 bag, unchanged)", () => Before(false), () => After(false));
        Compare("Report problems (stress, replace one history line per read)", () => Before(true), () => After(true));
    }

    private readonly record struct Batch(double Us, double Bytes, int Checksum);

    private static Batch Measure(Func<int> operation)
    {
        const int count = 256;
        int checksum = 0;
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++) checksum = unchecked(checksum * 31 + operation());
        long ticks = Stopwatch.GetTimestamp() - start;
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        return new(ticks * 1e6 / Stopwatch.Frequency / count, bytes / (double)count, checksum);
    }

    private static void Compare(string label, Func<int> before, Func<int> after)
    {
        _ = Measure(before);
        _ = Measure(after);
        var first = new Batch[7];
        var second = new Batch[7];
        for (int i = 0; i < first.Length; i++)
        {
            if (i % 2 == 0) first[i] = Measure(before);
            second[i] = Measure(after);
            if (i % 2 != 0) first[i] = Measure(before);
            if (first[i].Checksum != second[i].Checksum)
                throw new InvalidOperationException($"Different workloads in {label}.");
        }
        static string Median(Batch[] batches) =>
            $"{batches.OrderBy(b => b.Us).ElementAt(3).Us:F2} us/op, " +
            $"{batches.OrderBy(b => b.Bytes).ElementAt(3).Bytes:F1} B/op";
        Console.WriteLine($"{label}  {Median(first)} -> {Median(second)}");
    }
}
