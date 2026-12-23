using GatheringLogHelper.Services;
using Lumina.Excel.Sheets;
using static GatheringLogHelper.Services.EquipmentInspector;

namespace GatheringLogHelper.Tests;

internal static class RepairInspectionTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Equipment inspection: {message}");
    }

    internal static void Run()
    {
        Check(MaterialId(-1) == 0 && MaterialId(0) == 0 && MaterialId(9) == 0 &&
              MaterialGrade(0) == 0 && MaterialGrade(10335) == 0 && MaterialGrade(33916) == 8,
            "reject unknown grades and dark matter clusters");

        RepairPiece[] pieces =
        [
            new(0, 1601, "风化短剑", 0, 1),
            new(2, 42718, "新生王国御敌兜帽", 29999, 8),
            new(11, 42564, "划时代御敌指环", 30000, 8),
            new(12, 42564, "划时代御敌指环", 59999, 8)
        ];
        var available = new Dictionary<int, int> { [1] = 1, [7] = 5, [8] = 1 };
        var exact = Required(pieces, available);
        Check(exact is { Count: 2 } && exact[5594] == 1 && exact[33916] == 1 &&
              available[1] == 1 && available[8] == 1, "all worn pieces below 100%, no inventory mutation");
        available[1] = 0;
        var substitute = Required(pieces, available);
        Check(substitute is { Count: 2 } && substitute[17837] == 1 && substitute[33916] == 1,
            "lowest sufficient substitute, reserve the only grade 8 for grade 8 gear");
        available[7] = 0;
        Check(Required(pieces, available) == null, "cannot charge the same material twice");
        available[8] = 2;
        var combined = Required(pieces, available);
        Check(combined is { Count: 1 } && combined[33916] == 2, "aggregate by actual material ID");
        available[7] = 10;
        available[8] = 0;
        Check(Required(pieces, available) == null && Required(pieces[2..], available) is { Count: 0 } &&
              Required([pieces[0] with { Grade = 0 }], available) == null,
            "lower grades cannot repair higher grades or unknown requirements");
    }

    internal static void RunCatalog(Lumina.GameData data)
    {
        var items = data.Excel.GetSheet<Item>();
        var resources = data.Excel.GetSheet<ItemRepairResource>();
        foreach (var resource in resources.Where(r => r.RowId != 0))
        {
            var grade = (int)resource.RowId;
            Check(resource.Item.RowId == MaterialId(grade) && MaterialGrade(resource.Item.RowId) == grade &&
                  resource.Item.Value.Name.ExtractText() == $"{grade}级暗物质",
                $"CN repair material grade {grade}");
        }

        InventorySnapshot bags = new(72, [new(0, 0, 33916, 1, 0), new(3, 3, 33916, 2, 0), new(3, 4, 10335, 9, 0)]);
        var pick = items.GetRow(43271);
        var hammer = items.GetRow(43282);
        var ring = items.GetRow(42564);
        (int Slot, Item Row, int Condition)[] equipped =
        [
            (0, pick, 5700), (1, hammer, 0), (11, ring, 29999), (12, ring, 30000),
            (13, items.GetRow(4542), 0)
        ];
        var ok = Inspect(bags, equipped, _ => 90);
        Check(ok is { Character: 72, BlockReason: null, Pieces.Count: 4, Minimum: 0 } &&
              ok.Pieces.Select(p => p.Slot).SequenceEqual([0, 1, 11, 12]) &&
              ok.Materials.Count == 8 && ok.Materials[8] == 3 && ok.Materials.Values.Sum() == 3,
            "main hand, offhand, broken gear and both rings included; soul stone and clusters ignored");
        var low = Inspect(bags, equipped, job => (short)(job.RowId == 11 ? 89 : 90));
        Check(low?.BlockReason?.Contains("雕金匠 90 级") == true, "required craft checked separately for every worn piece");
        var poor = Inspect(new(72, [new(0, 0, 33916, 2, 0)]), equipped, _ => 90);
        Check(poor?.BlockReason?.Contains("8 级") == true, "budget the nearly intact ring as well");
        var full = Inspect(new(72, []), [(0, pick, 30000), (1, hammer, 59999)], _ => 0);
        Check(full is { BlockReason: null, Minimum: 100 }, "fully repaired gear requires no levels or materials");

        var lowLevel = items.GetRow(1601);
        Check(Inspect(bags, [(0, lowLevel, 1000)], _ => 0)?.BlockReason?.Contains("锻铁匠 1 级") == true &&
              Inspect(bags, [(0, lowLevel, 1000)], _ => 1) is { BlockReason: null },
            "level one gear still requires the repair job to be unlocked");
        var first = items.GetRow(25218);
        var second = items.GetRow(34080);
        Check(first.LevelEquip == 80 && second.LevelEquip == 80 &&
              Inspect(bags, [(0, first, 1000)], _ => 70)?.Pieces.Single().Grade == 7 &&
              Inspect(bags, [(0, second, 1000)], _ => 70)?.Pieces.Single().Grade == 8,
            "read ItemRepairResource, not a level-to-grade approximation");
        Check(Inspect(bags with { ContentId = 0 }, equipped, _ => 100) == null &&
              Inspect(bags, [], _ => 100) == null && Inspect(bags, equipped[1..], _ => 100) == null &&
              Inspect(bags, [(0, pick, 10), (1, ring, 0)], _ => 100) == null &&
              Inspect(bags, [(0, pick, 65535)], _ => 100) == null &&
              Inspect(new(72, [new(0, 0, 33916, 5, 1)]), equipped, _ => 100) == null,
            "reject missing identity, incomplete equipment, wrong slot, invalid condition and invalid stacks");
    }
}
