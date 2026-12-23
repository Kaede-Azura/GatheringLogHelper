using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace GatheringLogHelper.Services;

internal sealed record GatheringAchievement(uint Id, GatheringJob Job, string Name, int Target, bool? Complete)
{
    public int Points { get; init; }
}

/// <summary>Read the game's completion list when available. Never request or simulate progress.</summary>
internal sealed class AchievementService(IDataManager data, IUnlockState unlocks)
{
    private (Achievement Row, GatheringAchievement Info)[]? tiers;

    public IReadOnlyList<GatheringAchievement> Scan(IReadOnlyList<GatheringAchievement> previous)
    {
        tiers ??= ReadTiers(data.Excel);
        var loaded = unlocks.IsAchievementListLoaded;
        if (previous.Count == 0) previous = tiers.Select(t => t.Info).ToArray();
        return RefreshSnapshot(previous, i => loaded ? unlocks.IsAchievementComplete(tiers[i].Row) : null);
    }

    internal static IReadOnlyList<GatheringAchievement> RefreshSnapshot(IReadOnlyList<GatheringAchievement> previous,
        Func<int, bool?> readCompletion)
    {
        GatheringAchievement[]? changed = null;
        for (int i = 0; i < previous.Count; ++i)
        {
            var complete = readCompletion(i);
            if (previous[i].Complete == complete) continue;
            changed ??= previous.ToArray();
            changed[i] = previous[i] with { Complete = complete };
        }
        return changed ?? previous;
    }

    internal static (Achievement Row, GatheringAchievement Info)[] ReadTiers(ExcelModule excel)
    {
        // Key 200/201 represents the two job-specific gathering log counters.
        // The achievement text and thresholds come from the installed game.
        return excel.GetSheet<Achievement>()
            .Where(a => a.Type == 1 && a.Key.RowId is 200 or 201 && a.Data[0].RowId > 0)
            .Select(a => (Row: a, Info: new GatheringAchievement(a.RowId,
                a.Key.RowId == 200 ? GatheringJob.Miner : GatheringJob.Botanist,
                a.Name.ExtractText(), checked((int)a.Data[0].RowId), null) { Points = a.Points }))
            .OrderBy(t => t.Info.Job).ThenBy(t => t.Info.Target).ToArray();
    }
}
