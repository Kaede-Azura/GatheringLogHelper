namespace GatheringLogHelper.Services;

internal enum RepairMode { Disabled, Notify, Automatic }
internal enum RepairAction { None, Warn, Stop, Repair }

internal sealed record RepairPiece(int Slot, uint ItemId, string Name, int Condition, int Grade)
{
    // The client stores 300 units per percent. Self-repair adds 100 percentage points.
    public const int Full = 30000;
    public bool Damaged => Condition < Full;
}

internal sealed record RepairStatus(ulong Character, IReadOnlyList<RepairPiece> Pieces,
    IReadOnlyDictionary<int, int> Materials, string? BlockReason)
{
    public int Minimum => Pieces.Count == 0 ? 0 : Pieces.Min(p => p.Condition) / 300;
    public string MaterialSummary => Materials.Any(pair => pair.Value > 0)
        ? string.Join("、", Materials.Where(pair => pair.Value > 0).OrderByDescending(pair => pair.Key)
            .Select(pair => $"{pair.Key} 级 × {pair.Value}"))
        : "未持有";

    // Do not depend on the repair window's selection for either the targets or the cost.
    internal bool Matches(RepairStatus other, bool repaired)
    {
        if (Character == 0 || Character != other.Character || Pieces.Count != other.Pieces.Count) return false;
        for (int i = 0; i < Pieces.Count; ++i)
        {
            var piece = Pieces[i];
            if (repaired && piece.Damaged) piece = piece with { Condition = piece.Condition + RepairPiece.Full };
            if (other.Pieces[i] != piece) return false;
        }
        return true;
    }
}

internal readonly record struct RepairDecision(RepairAction Action, string Message);

internal readonly record struct RepairPolicy(RepairMode Mode, int Threshold, bool StopOnFailure)
{
    internal static RepairPolicy For(Preferences p) => new(p.Repair switch
    {
        RepairMode.Disabled => RepairMode.Disabled,
        RepairMode.Automatic => RepairMode.Automatic,
        _ => RepairMode.Notify
    }, Math.Clamp(p.RepairThreshold, 10, 90), p.StopOnRepairFailure);

    internal RepairDecision Evaluate(RepairStatus? status, string? failure = null)
    {
        if (Mode == RepairMode.Disabled) return default;
        var automatic = Mode == RepairMode.Automatic;
        if (status == null || status.Pieces.Count == 0)
            return new(automatic && StopOnFailure ? RepairAction.Stop : RepairAction.Warn, "暂时无法读取装备耐久，未修理");
        int percent = status.Minimum;
        if (percent >= Threshold) return default;
        var message = $"装备最低耐久 {percent}%";
        if (automatic && failure == null && status.BlockReason == null)
            return new(RepairAction.Repair, message);
        message += automatic ? $" · {failure ?? status.BlockReason}" : " · 请及时修理";
        return new(percent <= 5 || automatic && StopOnFailure ? RepairAction.Stop : RepairAction.Warn, message);
    }
}
