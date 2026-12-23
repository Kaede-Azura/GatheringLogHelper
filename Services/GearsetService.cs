using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using static FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule;

namespace GatheringLogHelper.Services;

// Preferences and UI use the game's 1-based numbers, including holes in the list.
internal readonly record struct GearsetChoices(int Miner, int Botanist)
{
    public const int FollowGbr = 0, Auto = -1;
    public int For(GatheringJob job) => job == GatheringJob.Miner ? Miner : Botanist;
}

internal sealed record GearsetInfo(int Number, GatheringJob Job, string Name, int ItemLevel, bool MissingWeapon)
{
    public string Label => $"{Number:00} · {Name} · {(MissingWeapon ? "缺少主手" : $"装等 {ItemLevel}")}";
}

internal sealed record GearsetBook(int Current, IReadOnlyList<GearsetInfo> Entries, bool Available = true)
{
    public static readonly GearsetBook Empty = new(0, [], false);

    public GearsetInfo? Find(GatheringJob job, int number)
    {
        if (!Available || number == 0 || job is not (GatheringJob.Miner or GatheringJob.Botanist)) return null;
        var options = Entries.Where(e => e.Job == job && !e.MissingWeapon && e.Number is >= 1 and <= 100);
        return number == GearsetChoices.Auto
            ? options.OrderByDescending(e => e.Number == Current).ThenByDescending(e => e.ItemLevel)
                .ThenBy(e => e.Number).FirstOrDefault()
            : options.FirstOrDefault(e => e.Number == number);
    }

    public string? Issue(GatheringJob job, int number)
    {
        if (number == GearsetChoices.FollowGbr || Find(job, number) != null) return null;
        string name = job == GatheringJob.Miner ? "采矿工" : "园艺工";
        if (!Available) return "装备套装列表尚未就绪";
        if (number == GearsetChoices.Auto) return $"没有可用的{name}套装";
        if (Entries.Any(e => e.Job == job && e.Number == number && e.MissingWeapon))
            return $"{name} {number} 号套装缺少主手";
        return $"{name} {number} 号套装已失效，请重新选择";
    }

    public bool Wearing(GearsetInfo gear, uint job) =>
        Current == gear.Number && job == (uint)gear.Job && Find(gear.Job, gear.Number) == gear;
}

internal sealed record GearsetChange(GearsetInfo Target, long Started, uint RouteId)
{
    public bool TimedOut(long now) => now - Started >= 6500;
    public bool Confirmed(GearsetBook book, uint job, long now) =>
        now - Started >= 1200 && book.Wearing(Target, job);
}

internal static unsafe class GearsetService
{
    private static RaptureGearsetModule* Module(ulong character)
    {
        var module = RaptureGearsetModule.Instance();
        return character == 0 || module == null ||
            module->CharacterContentId != 0 && module->CharacterContentId != character ? null : module;
    }

    private static GearsetInfo? Read(RaptureGearsetModule* module, int index)
    {
        if ((uint)index >= module->Entries.Length) return null;
        ref var entry = ref module->Entries[index];
        if ((entry.Flags & GearsetFlag.Exists) == 0 || entry.ClassJob is not (16 or 17) ||
            entry.Id != index || !module->IsValidGearset(index)) return null;
        return new(index + 1, (GatheringJob)entry.ClassJob, entry.NameString, entry.ItemLevel,
            (entry.Flags & GearsetFlag.MainHandMissing) != 0 || entry.Items[0].ItemId == 0);
    }

    // Only called on the framework thread. The UI never reads live pointers.
    public static GearsetBook Capture(ulong character)
    {
        var module = Module(character);
        if (module == null) return GearsetBook.Empty;
        List<GearsetInfo> entries = [];
        for (int i = 0; i < module->Entries.Length; ++i)
            if (Read(module, i) is { } entry) entries.Add(entry);
        return new(module->CurrentGearsetIndex + 1, entries);
    }

    public static bool Equip(ulong character, GearsetInfo gear)
    {
        var module = Module(character);
        int index = gear.Number - 1;
        return module != null && !gear.MissingWeapon && Read(module, index) == gear &&
            module->EquipGearset(index, 0) == 0;
    }
}
