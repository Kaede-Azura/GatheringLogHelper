using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

internal enum GoalMode { BothNext, Milestone, All, Filtered, Custom }

/// <summary>Freeze the chosen scope and both achievement thresholds for a run.</summary>
internal sealed class SessionGoal
{
    private readonly Filter scope;
    private readonly bool continueNext;
    private readonly bool milestones;
    private int minerLeft, botanistLeft;

    public Filter Filter { get; private set; }
    public int MinerTarget { get; private set; }
    public int BotanistTarget { get; private set; }
    public int Remaining { get; private set; }
    public bool IsAchievement => milestones;
    public bool OnlySharedLeft { get; private set; }

    public int Quota(GatheringJob job) => !milestones ? Remaining :
        job == GatheringJob.Miner ? minerLeft : botanistLeft;

    public SessionGoal(Preferences p, IReadOnlyList<GatheringEntry> entries,
        IReadOnlyList<GatheringAchievement> achievements)
    {
        milestones = p.Goal is GoalMode.BothNext or GoalMode.Milestone;
        continueNext = milestones && p.ContinueNext;
        Filter view = p.Goal switch
        {
            GoalMode.BothNext => new(Exclusive: true),
            GoalMode.Milestone when p.GoalJob is GatheringJob.Miner or GatheringJob.Botanist =>
                new(Job: p.GoalJob, Exclusive: true),
            GoalMode.All => new(),
            GoalMode.Filtered => p.Filter,
            GoalMode.Custom => new() { Selected = new HashSet<uint>(p.Custom) },
            _ => throw new PluginMessageException("当前采集目标无效，无法开始。请重新选择目标。")
        };
        Filter = scope = view with
        {
            Ignored = new HashSet<uint>(p.Ignored), NearbyFirst = p.NearbyFirst,
            SharedAlongside = milestones || p.Goal == GoalMode.All || p.Goal == GoalMode.Filtered && !p.Exclusive
        };
        if (milestones)
        {
            int Target(GatheringJob job)
            {
                if (scope.Job != null && scope.Job != job) return 0;
                if (p.Goal == GoalMode.Milestone && p.GoalTarget > 0)
                    return achievements.Any(t => t.Job == job && t.Target == p.GoalTarget)
                        ? p.GoalTarget : 0;
                return Next(job, entries, achievements, 0);
            }
            MinerTarget = Target(GatheringJob.Miner);
            BotanistTarget = Target(GatheringJob.Botanist);
        }
        Refresh(entries, achievements);
    }

    // Job counters exclude cross-job items. Ignoring an item affects future dispatches only.
    private static int Count(GatheringJob job, IReadOnlyList<GatheringEntry> entries) =>
        entries.Count(e => e.Gathered && !e.Shared && e.Job == job);

    private static int Next(GatheringJob job, IReadOnlyList<GatheringEntry> entries,
        IReadOnlyList<GatheringAchievement> tiers, int last)
    {
        var minimum = Math.Max(last, Count(job, entries));
        return tiers.Where(t => t.Job == job && t.Complete != true && t.Target > minimum)
            .Select(t => t.Target).DefaultIfEmpty(0).Min();
    }

    public void Refresh(IReadOnlyList<GatheringEntry> entries, IReadOnlyList<GatheringAchievement> tiers)
    {
        if (!milestones)
        {
            var items = entries.Where(scope.Accept).ToArray();
            var done = items.Count(e => e.Gathered);
            Remaining = scope.Target > 0 ? Math.Max(0, scope.Target - done) : items.Length - done;
            // Keep notebook totals and explicit cumulative targets intact when routing finishes early.
            OnlySharedLeft = scope.SharedAlongside && Remaining > 0 && done < items.Length &&
                items.All(e => e.Gathered || e.Shared);
            return;
        }

        int Left(GatheringJob job, int target) =>
            target == 0 || tiers.Any(t => t.Job == job && t.Target == target && t.Complete == true)
                ? 0 : Math.Max(0, target - Count(job, entries));
        minerLeft = Left(GatheringJob.Miner, MinerTarget);
        botanistLeft = Left(GatheringJob.Botanist, BotanistTarget);
        Remaining = minerLeft + botanistLeft;
        // A completed job must leave the queue even when the other still has a deficit.
        Filter = scope with { Job = minerLeft == 0 ? GatheringJob.Botanist :
            botanistLeft == 0 ? GatheringJob.Miner : null };
    }

    public bool Advance(IReadOnlyList<GatheringEntry> entries, IReadOnlyList<GatheringAchievement> tiers)
    {
        if (!continueNext || Remaining != 0) return false;
        // Strictly increasing thresholds prevent a late or missing achievement update from looping.
        var miner = MinerTarget == 0 ? 0 : Next(GatheringJob.Miner, entries, tiers, MinerTarget);
        var botanist = BotanistTarget == 0 ? 0 : Next(GatheringJob.Botanist, entries, tiers, BotanistTarget);
        if (miner == 0 && botanist == 0) return false;
        MinerTarget = miner;
        BotanistTarget = botanist;
        Refresh(entries, tiers);
        return Remaining > 0;
    }
}
