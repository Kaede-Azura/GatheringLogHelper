using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

// After the player's own discard, never reuse the old bag layout. Wait for
// the same character and an unchanged snapshot with no pending operations.
internal sealed class BagStability(ulong character)
{
    internal string? Question { get; set; }
    private InventorySnapshot? last;
    private long stableSince;
    private long? closedAt;

    internal bool TimedOut(long now) => closedAt is { } start && now - start >= 8000;

    internal bool Ready(long now, bool dialog, InventorySnapshot? current)
    {
        if (dialog)
        {
            closedAt = null;
            last = null;
            return false;
        }
        Question = null;
        closedAt ??= now;
        if (current == null || current.ContentId != character || character == 0 || TimedOut(now))
        {
            last = null;
            return false;
        }
        if (last == null || !last.Matches(current))
        {
            last = current;
            stableSince = now;
        }
        return now - stableSince >= 750;
    }
}

/// <summary>Use a monotonic clock. Requesting pause is different from actually reaching a safe point.</summary>
internal sealed class SessionClock
{
    private long? runningSince, requested, paused, loadingSince;
    private long accumulated;

    public bool Paused => paused.HasValue;
    public bool PauseRequested => requested.HasValue;
    // Only the wait for a safe pause excludes zone loads. Preserve time spent
    // waiting before each transfer, even if no ticks arrive during the load.
    public bool TimedOut(long now, bool loading = false)
    {
        if (requested is not { } start) return false;
        if (loading)
        {
            loadingSince ??= now;
            return false;
        }
        if (loadingSince is { } since)
        {
            start += now - since;
            requested = start;
            loadingSince = null;
        }
        return now - start >= 30_000;
    }

    public TimeSpan Elapsed(long now) => TimeSpan.FromMilliseconds(accumulated +
        (runningSince is { } start ? now - start : 0));

    public void Start(long now)
    {
        accumulated = 0;
        runningSince = now;
        requested = paused = loadingSince = null;
    }

    public void Request(long now)
    {
        if (runningSince.HasValue) requested ??= now;
    }

    public void Hold(long now)
    {
        if (runningSince is not { } start || !PauseRequested) return;
        accumulated += now - start;
        runningSince = requested = loadingSince = null;
        paused = now;
    }

    public long Resume(long now)
    {
        if (paused is not { } start) return 0;
        runningSince = now;
        paused = null;
        return now - start;
    }

    public void Stop(long now)
    {
        if (runningSince is { } start) accumulated += now - start;
        runningSince = requested = paused = loadingSince = null;
    }

    public static bool Unchanged(Frame saved, Frame current) =>
        !current.Quick && current.Integrity == saved.Integrity && current.Max == saved.Max &&
        current.Masterpiece == saved.Masterpiece && current.Value == saved.Value &&
        current.MaxValue == saved.MaxValue && current.Scrutiny == saved.Scrutiny &&
        current.Touched == saved.Touched && current.Slots.SequenceEqual(saved.Slots);
}

/// <summary>Only dispatch routes from a fresh plan. Manual ordering never bypasses eligibility or a closed window.</summary>
internal sealed class RouteQueue
{
    private readonly HashSet<uint> ignored = [];
    internal bool IsSkipped(uint id) => ignored.Contains(id);
    public uint Prioritized { get; private set; }
    public List<Route> Open { get; private set; } = [];
    public List<Route> Upcoming { get; private set; } = [];
    public List<Route> Skipped { get; private set; } = [];
    public List<Route> NeedsTransfer { get; } = [];

    public void Update(List<Route> open, List<Route> upcoming, uint? blockedDestination = null)
    {
        Skipped = open.Concat(upcoming).Where(r => ignored.Contains(r.Node.BaseId)).ToList();
        open.RemoveAll(r => ignored.Contains(r.Node.BaseId));
        upcoming.RemoveAll(r => ignored.Contains(r.Node.BaseId));
        // Temporary travel restrictions must never become manual skips or consume a retry.
        NeedsTransfer.Clear();
        if (blockedDestination is { } territory)
        {
            bool Blocked(Route r)
            {
                if (r.Node.TerritoryId != territory) return false;
                NeedsTransfer.Add(r);
                return true;
            }
            open.RemoveAll(Blocked);
            upcoming.RemoveAll(Blocked);
        }
        Open = open;
        Upcoming = upcoming;
        if (Prioritized == 0) return;
        if (!TryPrioritize(Prioritized) && !Upcoming.Any(r => r.Node.BaseId == Prioritized))
            Prioritized = 0;
    }

    public void Skip(uint id)
    {
        if (id == 0 || !Open.Concat(Upcoming).Any(r => r.Node.BaseId == id)) return;
        Ignore(id);
    }

    // A rescan during the trip may already have removed the dispatched route.
    public void SkipDispatched(Route route) => Ignore(route.Node.BaseId);

    private void Ignore(uint id)
    {
        ignored.Add(id);
        if (Prioritized == id) Prioritized = 0;
    }

    public void Restore(uint id) => ignored.Remove(id);

    public bool TryPrioritize(uint id)
    {
        if (id == 0 || ignored.Contains(id)) return false;
        int index = Open.FindIndex(r => r.Node.BaseId == id);
        if (index < 0) return false;
        // An ImGui menu can issue this while the previous list is being enumerated.
        if (index > 0) Open = [Open[index], .. Open.Take(index), .. Open.Skip(index + 1)];
        Prioritized = id;
        return true;
    }

    public void Dispatched(uint id)
    {
        if (Prioritized == id) Prioritized = 0;
    }

    public Route? Select(uint testBaseId) => testBaseId == 0 ? Open.FirstOrDefault()
        : Open.FirstOrDefault(r => r.Node.BaseId == testBaseId);

    internal bool NeedsServerTime(List<GatheringNode>? awaitingClock, uint? blockedDestination, uint testBaseId) =>
        awaitingClock is { Count: > 0 } && Select(testBaseId) == null &&
        awaitingClock.Exists(n => (testBaseId == 0 || testBaseId == n.BaseId) &&
            !ignored.Contains(n.BaseId) && n.TerritoryId != blockedDestination);
}
