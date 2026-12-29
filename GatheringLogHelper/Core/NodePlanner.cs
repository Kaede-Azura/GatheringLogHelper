namespace GatheringLogHelper.Core;

internal readonly record struct Slot(uint Id, bool Hidden, bool Collectable, bool Crystal, int Chance,
    bool Blocked = false, bool Map = false, int Yield = 1)
{
    public bool ConfirmedEnabled { get; init; }
    public bool HasRequirement { get; init; }
    public bool Selectable => Id != 0 && !Map && !Blocked && (Chance is > 0 and <= 100 || Chance == -1 && ConfirmedEnabled);
}
internal sealed record Frame(int Integrity, int Max, Slot[] Slots, bool Touched, bool Quick,
    uint Masterpiece = 0, int Value = 0, int MaxValue = 0, int Scour = 0,
    int Meticulous = 0, int BrazenMin = 0, bool Scrutiny = false);
internal enum Step
{
    Leave, Reveal, Wise, Restore, Boost5, Boost15, Boost50,
    Gather, Open, Refine, Collect, Back, Refresh, Wait, Scrutiny, Scour, Brazen, Roll
}
internal readonly record struct Decision(Step Step, uint Id = 0, string Reason = "");

internal sealed class NodePlanner
{
    internal const int RevealCost = 200;
    public readonly HashSet<uint> Attempted = [];
    public readonly HashSet<uint> Boosted = [];
    public readonly HashSet<uint> Refined = [];
    public bool Revealed, Refreshed, Revisit;
    public uint Opened;
    public bool HasActed { get; private set; }
    public int Required { get; private set; }
    public SublimeGoal? Goal { get; init; }
    public bool RepeatSublime { get; init; } = true;
    public int RollCount { get; private set; }
    private bool gotPrime, gotSublime;
    internal bool BothRollsReceived => gotPrime && gotSublime;

    // One sublime drop can unlock two notebook entries. Only physical,
    // individually verified drops in this visit count as two results.
    internal void ConfirmRoll(uint itemId)
    {
        if (Goal == null) return;
        if (itemId == Goal.Source.ItemId) gotPrime = true;
        if (itemId == Goal.Result.ItemId) gotSublime = true;
    }

    private bool closedPrime;
    private bool baseOnly;
    private int unbuffedMeticulous;

    private bool Hunting(uint id, ISet<uint> needed) => Goal is { } g && id == g.Source.ItemId
        && needed.Contains(g.Result.ItemId) && !closedPrime && !baseOnly;

    internal bool TriedCollectable(Services.GatheringEntry entry)
    {
        var id = entry.Sublime ? Goal?.Source.ItemId : entry.ItemId;
        return id.HasValue && (Attempted.Contains(id.Value) ||
            id == Goal?.Source.ItemId && (closedPrime || RollCount > 0));
    }

    public Decision Decide(Frame f, ISet<uint> needed, bool missingHidden, bool regular, int gp,
        Func<Step, bool> available, bool allowRefresh, bool boost, int quota = int.MaxValue,
        int freeSlots = int.MaxValue)
    {
        // Exit after both drops, even with spare GP or integrity.
        if (BothRollsReceived)
            return new(f.Masterpiece != 0 ? Step.Back : Step.Leave, Reason: "本站已取得不定性原料和升华素材");
        // A successful roll can satisfy the route and the milestone at once. Only
        // the current, still-full prime window may continue past those targets.
        bool finishingPrime = RepeatSublime && RollCount > 0 && !closedPrime &&
            f.Masterpiece != 0 && f.Masterpiece == Opened && Opened == Goal?.Source.ItemId &&
            f.Value == 1000 && f.MaxValue == 1000;
        if (Revisit || Refreshed || quota <= 0 && !finishingPrime)
            return new(f.Masterpiece != 0 ? Step.Back : Step.Leave,
                Reason: Revisit ? "再次发现" : quota <= 0 ? "已达到目标数量" : "本站完成");
        if (f.Integrity <= 0) return new(Step.Wait);
        if (f.Masterpiece != 0)
        {
            uint id = f.Masterpiece;
            if (Opened != id || Attempted.Contains(id)) return new(Step.Back);
            if (finishingPrime || Hunting(id, needed))
                return AppraisePrime(f, gp, available, needed.Contains(id), freeSlots);
            if (!needed.Contains(id) || RollCount > 0 && id == Goal?.Source.ItemId) return new(Step.Back);
            if (Refined.Contains(id))
                return f.Value > 0 ? new(Step.Collect, id) : new(Step.Wait);
            if (f.Value != 0 || f.Integrity < 2)
                throw new PluginMessageException("收藏品初始价值或耐久与预期不符，已停止。请关闭采集窗口后重试。");
            return new(Step.Refine, id);
        }

        var choices = f.Slots.Where(s => s.Selectable &&
                s.Id != Goal?.Result.ItemId && (needed.Contains(s.Id) || Hunting(s.Id, needed)) &&
                !(s.Id == Goal?.Source.ItemId && (closedPrime || RollCount > 0)) && !Attempted.Contains(s.Id))
            .DistinctBy(s => s.Id).OrderBy(s => s.Collectable).ThenBy(s => Hunting(s.Id, needed))
            .ThenByDescending(s => s.Hidden)
            .Take(quota).ToArray();
        bool prime = choices.Any(s => Hunting(s.Id, needed));
        int reserve = prime ? Math.Min(2, gp / 200) * 200 : 0;
        // Three appraisals and a collection at typical high stats. Recalculate from the actual window.
        Required = choices.Sum(x => Hunting(x.Id, needed) ? 6 - reserve / 200 : x.Collectable ? 2 : 1);
        bool hiddenShown = f.Slots.Any(s => s.Id != 0 && (s.Hidden || s.Map));
        if (!Revealed && missingHidden && !hiddenShown && gp >= RevealCost && available(Step.Reveal))
            return new(Step.Reveal);

        if (choices.Length == 0)
        {
            // A single shard hit rotates ordinary points only. Never mine a secondary material as filler.
            if (regular && allowRefresh && missingHidden && !f.Touched && Attempted.Count == 0 &&
                !f.Slots.Any(s => needed.Contains(s.Id)))
            {
                var crystal = f.Slots.FirstOrDefault(s => s.Crystal && s.Id is >= 2 and <= 19 &&
                    s.Chance > 0 && !s.Hidden && !s.Blocked && !s.Map && !s.Collectable && !needed.Contains(s.Id));
                if (crystal.Id != 0) return new(Step.Refresh, crystal.Id);
            }
            return new(Step.Leave, Reason: "本站已无剩余目标");
        }

        var next = choices[0];
        var deficit = Math.Max(0, Required - f.Integrity);
        if (deficit > 0 && f.Integrity < f.Max)
        {
            if (available(Step.Wise)) return new(Step.Wise);
            // Two uses (one appraisal and one collection) take priority over
            // optional Scrutiny. Include any ordinary hits still ahead of them.
            int minimum = choices.Sum(s => s.Collectable ? 2 : 1);
            if (gp >= 300 && (f.Integrity < minimum || gp >= 300 + reserve) &&
                available(Step.Restore)) return new(Step.Restore);
        }
        if (next.Collectable && f.Integrity < 2)
            return new(Step.Leave, Reason: "剩余耐久不足以提纯并采集");
        if (boost && !next.Collectable && next.Chance is > 0 and < 100 && !Boosted.Contains(next.Id))
        {
            var (step, cost) = next.Chance switch
            {
                >= 95 => (Step.Boost5, 50),
                >= 85 => (Step.Boost15, 100),
                _ => (Step.Boost50, 250)
            };
            if (gp >= 300 * deficit + cost + reserve && available(step)) return new(step, next.Id);
        }
        return new(next.Collectable ? Step.Open : Step.Gather, next.Id);
    }

    private Decision AppraisePrime(Frame f, int gp, Func<Step, bool> available, bool wantBase, int freeSlots)
    {
        uint id = f.Masterpiece;
        if (freeSlots <= 0) return new(Step.Back, Reason: "背包已满，停止升华");
        if (f.MaxValue != 1000 || f.Value < 0 || f.Value > f.MaxValue) return new(Step.Wait);
        if (RollCount > 0 && (!RepeatSublime || f.Value != f.MaxValue))
            return new(Step.Back, Reason: "本站升华尝试结束");

        int gap = f.MaxValue - f.Value;
        bool CanRestore() => f.Integrity < f.Max && gp >= 300 && available(Step.Restore);
        if (gap == 0)
        {
            Required = 1;
            // One roll may finish the pair. Only extend the last use, then
            // collect again before considering another free or paid restore.
            if (RepeatSublime && f.Integrity == 1 && f.Max > 1 && freeSlots > 1)
            {
                if (available(Step.Wise)) return new(Step.Wise);
                if (CanRestore()) return new(Step.Restore);
            }
            return new(Step.Roll, id);
        }
        if (f.Integrity < f.Max && available(Step.Wise)) return new(Step.Wise);
        if (f.Integrity == 1)
        {
            if (CanRestore()) return new(Step.Restore);
            // Only register the prime itself if it was also a requested, missing entry.
            if (wantBase && f.Value > 0) return new(Step.Collect, id, "仅登记不定性原料");
            return new(Step.Back, Reason: "耐久不足，未达到满值");
        }
        if (f.Scour is <= 0 or > 1000 || f.Meticulous is <= 0 or > 1000 ||
            f.BrazenMin is < 0 or > 1000) return new(Step.Wait);
        int best = Math.Max(f.Scour, Math.Max(f.Meticulous, f.BrazenMin));
        Required = 1 + (gap + best - 1) / best;
        if (f.Meticulous >= gap) return new(Step.Refine, id);
        if (f.Scour >= gap) return new(Step.Scour, id);
        if (f.BrazenMin >= gap) return new(Step.Brazen, id);
        if (f.Integrity == 2 && !CanRestore() && gp < 200 && !f.Scrutiny && wantBase && f.Value == 0)
        {
            baseOnly = true;
            return new(Step.Refine, id, "仅登记不定性原料");
        }
        if (!f.Scrutiny && gp >= 200 && available(Step.Scrutiny))
        {
            unbuffedMeticulous = Math.Min(f.Scour * 3 / 4, f.Meticulous);
            return new(Step.Scrutiny, id);
        }
        // If one more unbuffed Meticulous will still finish, take both chances to save integrity.
        // Re-evaluate after the buff is consumed, since an Intuition proc can change the preview.
        if (f.Scrutiny && f.Meticulous + unbuffedMeticulous >= gap)
            return new(Step.Refine, id);
        // Use the displayed lower bound, never the optimistic upper bound, for Brazen.
        return new(f.Meticulous == best ? Step.Refine : f.BrazenMin > f.Scour ? Step.Brazen : Step.Scour, id);
    }

    // Called only after an operation was dispatched. Receipt timeout must never replay an operation.
    public void Sent(Decision d)
    {
        HasActed = true;
        switch (d.Step)
        {
            case Step.Reveal: Revealed = true; break;
            case Step.Open: Opened = d.Id; break;
            case Step.Refine: Refined.Add(d.Id); break;
            case Step.Roll: RollCount++; break;
            case Step.Collect:
            case Step.Gather: Attempted.Add(d.Id); break;
            case Step.Refresh: Refreshed = true; break;
            case Step.Boost5:
            case Step.Boost15:
            case Step.Boost50: Boosted.Add(d.Id); break;
            case Step.Back:
                if (Opened == Goal?.Source.ItemId) closedPrime = true;
                Opened = 0;
                break;
        }
    }

    public static bool ResetAfterLastHit(Step last, int before, Frame current)
        => (last is Step.Gather or Step.Collect or Step.Roll or Step.Refresh) && before == 1 &&
           current.Integrity == current.Max && current.Max > 1;
}
