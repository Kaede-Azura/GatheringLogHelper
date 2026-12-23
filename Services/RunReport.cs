using GatheringLogHelper.Core;

namespace GatheringLogHelper.Services;

// Classify at the source. The display text, item name and technical details can
// change independently of the filters and the icon used by the records page.
internal enum EventKind { Normal, Issue, Added, Detail }

internal sealed record RunEvent(string Stamp, string Message, EventKind Kind = EventKind.Normal,
    string? Detail = null, uint ItemId = 0)
{
    // Both logs are written on the framework thread. Seconds alone cannot
    // order records from the same tick or across midnight.
    private static long nextSequence;
    internal long Sequence { get; } = Interlocked.Increment(ref nextSequence);

    public static RunEvent Create(string message, EventKind kind = EventKind.Normal, string? detail = null,
        uint itemId = 0) => new(DateTime.Now.ToString("HH:mm:ss"), message, kind, detail, itemId);

    public string Raw
    {
        get
        {
            string text = Stamp.Length == 0 ? Message : $"{Stamp}  {Message}";
            if (ItemId != 0) text += $"  #{ItemId}";
            return string.IsNullOrEmpty(Detail) ? text : $"{text}  ·  {Detail}";
        }
    }
}

internal static class RunHistory
{
    internal const int Capacity = 200;
    private const int Recent = 60;

    // Keep the latest actions intact for troubleshooting. Only the older
    // portion competes on priority, with the oldest entry breaking ties.
    internal static void Append(List<RunEvent> history, RunEvent entry)
    {
        if (history.Count == Capacity)
        {
            const int older = Capacity - Recent;
            int oldest = history.FindIndex(0, older, static e => e.Kind == EventKind.Detail);
            if (oldest < 0)
                oldest = history.FindIndex(0, older, static e => e.Kind == EventKind.Normal);
            history.RemoveAt(Math.Max(oldest, 0));
        }
        history.Add(entry);
    }
}

// In-memory snapshots are scoped to the logged-in character. Copy the bounded logs before
// another run clears them. The item counts reflect confirmed removals and protected units.
internal sealed record RunReport(DateTime? StartedAt, TimeSpan Elapsed, int Added, int Hidden, int Sublime,
    int Discarded, int Protected, string Result, string Cleanup, RunEvent[] History, RunEvent[] BagEvents,
    string[] Registrations, string[] Skips)
{
    internal static RunReport Snapshot(RunController run) => new(
        run.StartedAt, run.Elapsed, run.Added, run.HiddenAdded, run.SublimeAdded,
        run.Discarded, run.ProtectedCount, run.Active ? run.Status : run.LastResult, run.Cleanup,
        run.History.ToArray(), run.CleanupHistory.ToArray(), run.Registrations.ToArray(),
        SkipLines(run.Skipped, run.Visits));

    internal static string[] SkipLines(IReadOnlyList<Route> skipped, Visits visits) =>
        skipped.Select(r => $"已跳过 · {r.Node.Territory} · {r.Node.Place} · {r.Anchor.Name}")
            .Concat(visits.Reasons.Values).Distinct().ToArray();
}

// These fields depend on log content only. The UI reads changing counters, status and time directly.
internal sealed class RunReportCache
{
    internal ReportLine[] History { get; private set; } = [];
    internal ReportLine[] BagEvents { get; private set; } = [];
    private ReportLine[]? timeline;
    internal ReportLine[] Timeline => timeline ??= History.Concat(BagEvents).OrderBy(l => l.Entry.Sequence).ToArray();
    internal string[] Skips { get; private set; } = [];
    internal string RegistrationText { get; private set; } = "";
    private long historyVersion, cleanupVersion;
    private string[] names = [];
    private (string Territory, string Place, string Anchor)[] skippedNames = [];
    private KeyValuePair<uint, string>[] reasons = [];

    internal RunReportCache() { }

    internal RunReportCache(RunReport report, IReadOnlyList<GatheringEntry> entries)
    {
        History = Parse(report.History, [], null);
        BagEvents = Parse(report.BagEvents, [], entries);
        RegistrationText = string.Join("、", report.Registrations);
        Skips = report.Skips;
    }

    internal void Update(long historyRevision, IReadOnlyCollection<RunEvent> history, long cleanupRevision,
        IReadOnlyList<RunEvent> bagEvents, IReadOnlyList<string> registrations,
        IReadOnlyList<Route> skipped, Visits visits, IReadOnlyList<GatheringEntry> entries)
    {
        if (historyVersion != historyRevision || history.Count != History.Length)
        {
            History = Parse(history, History, null);
            timeline = null;
            historyVersion = historyRevision;
        }
        if (cleanupVersion != cleanupRevision || bagEvents.Count != BagEvents.Length)
        {
            BagEvents = Parse(bagEvents, BagEvents, entries);
            timeline = null;
            cleanupVersion = cleanupRevision;
        }
        if (!SameNames(registrations))
        {
            names = registrations.ToArray();
            RegistrationText = string.Join("、", names);
        }
        if (!SameSkips(skipped, visits))
        {
            skippedNames = skipped.Select(r => (r.Node.Territory, r.Node.Place, r.Anchor.Name)).ToArray();
            reasons = visits.Reasons.ToArray();
            Skips = RunReport.SkipLines(skipped, visits);
        }
    }

    private bool SameNames(IReadOnlyList<string> current)
    {
        if (current.Count != names.Length) return false;
        for (int i = 0; i < names.Length; ++i)
            if (current[i] != names[i]) return false;
        return true;
    }

    private bool SameSkips(IReadOnlyList<Route> skipped, Visits visits)
    {
        if (skipped.Count != skippedNames.Length || reasons.Length != visits.Reasons.Count) return false;
        for (int i = 0; i < skippedNames.Length; ++i)
        {
            var r = skipped[i];
            if (skippedNames[i] != (r.Node.Territory, r.Node.Place, r.Anchor.Name)) return false;
        }
        foreach (var (id, reason) in reasons)
            if (!visits.Reasons.TryGetValue(id, out var current) || reason != current) return false;
        return true;
    }

    // Evictions can occur anywhere, but survivors are always in their original
    // order and new entries follow them. A single forward pass reuses parsed rows.
    private static ReportLine[] Parse(IReadOnlyCollection<RunEvent> source, ReportLine[] previous,
        IReadOnlyList<GatheringEntry>? items)
    {
        var lines = new ReportLine[source.Count];
        int i = 0, old = 0;
        foreach (var entry in source)
        {
            while (old < previous.Length && !ReferenceEquals(previous[old].Entry, entry)) ++old;
            lines[i++] = old < previous.Length ? previous[old++] : new ReportLine(entry, items);
        }
        return lines;
    }

    internal string CopyText() =>
        string.Join(Environment.NewLine, Timeline.Select(line => line.Raw));
}

internal sealed class ReportLine
{
    internal readonly RunEvent Entry;
    internal readonly string Raw;
    internal string Message => Entry.Message;
    internal string Stamp => Entry.Stamp;
    internal readonly GatheringEntry? Item;
    internal readonly bool Bag;
    internal bool Problem => Entry.Kind == EventKind.Issue;
    internal bool Gain => Entry.Kind == EventKind.Added;

    internal ReportLine(RunEvent entry, IReadOnlyList<GatheringEntry>? items)
    {
        Entry = entry;
        Raw = entry.Raw;
        Bag = items != null;
        if (items == null || entry.ItemId == 0) return;
        for (int i = 0; i < items.Count; ++i)
            if (items[i].ItemId == entry.ItemId) { Item = items[i]; break; }
    }

    internal bool Visible(int filter) => filter switch
    {
        0 => Entry.Kind != EventKind.Detail,
        1 => Problem,
        _ => true
    };
}
