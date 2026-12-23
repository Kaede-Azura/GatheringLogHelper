using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using GearSlot = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule.GearsetItemIndex;

namespace GatheringLogHelper.Services;

internal sealed class EquipmentInspector(IDataManager data, IPlayerState player, IFramework framework)
{
    // ItemRepairResource on the CN client. Level 80 gear can require either grade 7 or grade 8.
    private static ReadOnlySpan<uint> DarkMatter => [0, 5594, 5595, 5596, 5597, 5598, 10386, 17837, 33916];

    internal static uint MaterialId(int grade) => (uint)grade < DarkMatter.Length ? DarkMatter[grade] : 0;
    internal static int MaterialGrade(uint itemId) => Math.Max(0, DarkMatter.IndexOf(itemId));

    public unsafe RepairStatus? Read(InventorySnapshot bags)
    {
        if (!framework.IsInFrameworkUpdateThread || framework.IsFrameworkUnloading || !player.IsLoaded ||
            bags.ContentId == 0 || player.ContentId != bags.ContentId) return null;

        const InventoryType type = InventoryType.EquippedItems;
        var manager = InventoryManager.Instance();
        if (manager == null) return null;
        var container = manager->GetInventoryContainer(type);
        if (container == null || !container->IsLoaded || container->Type != type || container->Items == null) return null;

        // EquippedItems retains the empty belt slot (5). Legs start at 6, rings are 11/12,
        // and the soul stone is 13. Allow extra empty slots, never skip an unknown equipped item.
        var size = container->GetSize();
        if (size <= (int)GearSlot.SoulStone) return null;

        var items = data.GetExcelSheet<Item>();
        var equipped = new List<(int Slot, Item Row, int Condition)>(13);
        for (var slot = 0; slot < size; slot++)
        {
            var item = container->GetInventorySlot(slot);
            if (item == null || item->IsSymbolic) return null;
            if (item->ItemId == 0 && item->Quantity == 0) continue;
            if (item->Container != type || item->Slot != slot || item->Quantity != 1 ||
                !items.TryGetRow(ItemUtil.GetBaseId(item->ItemId).Item1, out var row)) return null;
            equipped.Add((slot, row, item->Condition));
        }

        var status = Inspect(bags, equipped, player.GetClassJobLevel);
        return player.IsLoaded && player.ContentId == bags.ContentId ? status : null;
    }

    internal static RepairStatus? Inspect(InventorySnapshot bags,
        IReadOnlyList<(int Slot, Item Row, int Condition)> equipped, Func<ClassJob, short> level)
    {
        if (bags.ContentId == 0 || equipped.Count == 0 || equipped[0].Slot != (int)GearSlot.MainHand) return null;
        var pieces = new List<RepairPiece>(equipped.Count);
        string? blocked = null;
        int previous = -1;
        foreach (var (slot, row, condition) in equipped)
        {
            if (slot <= previous || slot > (int)GearSlot.SoulStone ||
                row.EquipSlotCategory.ValueNullable is not { } slots || !Fits((GearSlot)slot, slots)) return null;
            previous = slot;
            if (slot == (int)GearSlot.SoulStone) continue;

            var grade = (int)row.ItemRepair.RowId;
            if (condition < 0 || condition > 2 * RepairPiece.Full || row.LevelEquip == 0 || MaterialId(grade) == 0 ||
                row.ItemRepair.ValueNullable is not { } resource || resource.Item.RowId != MaterialId(grade) ||
                row.ClassJobRepair.ValueNullable is not { RowId: >= 8 and <= 15 } job) return null;

            var name = row.Name.ExtractText();
            pieces.Add(new(slot, row.RowId, name, condition, grade));
            if (condition >= RepairPiece.Full) continue;
            var needed = Math.Max(1, row.LevelEquip - 10);
            var current = level(job);
            if (current < needed)
                blocked ??= $"修理「{name}」需要{job.Name.ExtractText()} {needed} 级，当前 {Math.Max(0, (int)current)} 级";
        }

        var materials = new Dictionary<int, int>(DarkMatter.Length - 1);
        for (var grade = 1; grade < DarkMatter.Length; grade++) materials.Add(grade, 0);
        foreach (var stack in bags.Stacks)
        {
            var grade = MaterialGrade(stack.ItemId);
            if (grade == 0) continue;
            if (!stack.IsPlain || stack.Quantity is <= 0 or > 999 ||
                stack.Bag is < 0 or >= 4 || stack.Slot is < 0 or >= 35) return null;
            materials[grade] += stack.Quantity;
        }

        if (blocked == null && Required(pieces, materials, out var missing) == null)
            blocked = $"暗物质不足，修理「{missing!.Name}」需要 {missing.Grade} 级或更高等级的暗物质";
        return new(bags.ContentId, pieces.AsReadOnly(), materials.AsReadOnly(), blocked);
    }

    // Repair All includes every worn piece below 100%, even those above the trigger threshold.
    // Use the lowest suitable grade for each piece so higher grades are only spent when necessary.
    internal static IReadOnlyDictionary<uint, int>? Required(IReadOnlyList<RepairPiece> pieces,
        IReadOnlyDictionary<int, int> materials) => Required(pieces, materials, out _);

    private static IReadOnlyDictionary<uint, int>? Required(IReadOnlyList<RepairPiece> pieces,
        IReadOnlyDictionary<int, int> materials, out RepairPiece? missing)
    {
        var used = new Dictionary<uint, int>();
        foreach (var piece in pieces)
        {
            if (!piece.Damaged) continue;
            var grade = piece.Grade;
            while (MaterialId(grade) != 0 && used.GetValueOrDefault(MaterialId(grade)) >= materials.GetValueOrDefault(grade))
                grade++;
            var id = MaterialId(grade);
            if (id == 0 || piece.Condition < 0)
            {
                missing = piece;
                return null;
            }
            used[id] = used.GetValueOrDefault(id) + 1;
        }
        missing = null;
        return used.AsReadOnly();
    }

    // Multi-slot equipment has -1 in covered slots. Only count the slot holding the actual item.
    private static bool Fits(GearSlot slot, EquipSlotCategory category) => slot switch
    {
        GearSlot.MainHand => category.MainHand == 1,
        GearSlot.OffHand => category.OffHand == 1,
        GearSlot.Head => category.Head == 1,
        GearSlot.Body => category.Body == 1,
        GearSlot.Hands => category.Gloves == 1,
        GearSlot.Legs => category.Legs == 1,
        GearSlot.Feet => category.Feet == 1,
        GearSlot.Ears => category.Ears == 1,
        GearSlot.Neck => category.Neck == 1,
        GearSlot.Wrists => category.Wrists == 1,
        GearSlot.RingRight => category.FingerR == 1,
        GearSlot.RingLeft => category.FingerL == 1,
        GearSlot.SoulStone => category.SoulCrystal == 1,
        _ => false
    };
}
