using Dalamud.Game.ClientState.Conditions;
using GatheringLogHelper.Services;
using Lumina.Excel.Sheets;

namespace GatheringLogHelper.Tests;

internal static class CordialTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Cordial: {message}");
    }

    internal static void Run()
    {
        var light = new InventoryStack(0, 0, 16911, 2, 0);
        var lightHq = light with { Slot = 1, Flags = 1 };
        var normal = new InventoryStack(0, 2, 6141, 5, 0);
        var hq = normal with { Slot = 3, Flags = 1 };
        var high = new InventoryStack(1, 0, 12669, 1, 0);
        var all = new InventorySnapshot(72, [light, lightHq, normal, hq, high]);
        CordialService.Dose? Priority(params InventoryStack[] stacks) =>
            CordialService.Pick(CordialMode.Priority, 450, 800, 500, new(72, stacks));

        Check(CordialService.Labels.Length == Enum.GetValues<CordialMode>().Length, "mode labels");
        Check(new Preferences().Cordial == CordialMode.Priority && Priority() == null, "default priority and empty bags");
        Check(CordialService.CooldownReady(false, 0, 0) && CordialService.CooldownReady(false, 180, 180) &&
              !CordialService.CooldownReady(false, 179.9f, 180) && !CordialService.CooldownReady(true, 180, 180) &&
              !CordialService.CooldownReady(false, float.NaN, 180), "shared cooldown must be clear");
        Check(Priority(light, normal, hq, high) is { UseId: 12669, Gain: 400 }, "priority starts with high");
        Check(Priority(normal, lightHq, hq) is { UseId: 1006141, Gain: 350 }, "priority then HQ");
        Check(Priority(lightHq, normal) is { UseId: 6141, Gain: 300 }, "priority then normal");
        Check(Priority(lightHq, light) == null, "priority never falls through to light");
        Check(CordialService.Pick(CordialMode.Priority, 536, 960, 537, all) != null &&
            CordialService.Pick(CordialMode.Priority, 537, 960, 537, all) == null &&
            CordialService.Pick(CordialMode.Priority, 0, 960, 0, all) == null,
            "custom threshold is exclusive and zero disables use");
        Check(Priority(hq with { RawItemId = 1006141 }) is { UseId: 1006141 }, "no duplicate HQ offset");
        CheckPercentages(all);
        CheckTravel(all, Priority(hq)!.Value);
        CheckArrival(all);

        foreach (var (gap, id) in new (int Gap, uint Id)[]
        {
            (1, 16911), (150, 16911), (151, 1016911), (200, 1016911),
            (201, 6141), (300, 6141), (301, 1006141), (350, 1006141), (351, 12669), (600, 12669)
        })
            Check(CordialService.Pick(CordialMode.Auto, 800 - gap, 850, 800, all)?.UseId == id,
                $"automatic selection for {gap} GP deficit");
        Check(CordialService.Pick(CordialMode.Auto, 600, 750, 999, all)?.UseId == 16911, "cap at maximum GP");
        Check(CordialService.Pick(CordialMode.Auto, 0, 800, 800, new(72, [normal, light]))?.UseId == 6141,
            "largest available partial recovery");
        Check(CordialService.Pick(CordialMode.Light, 0, 800, 800, all)?.UseId == 1016911 &&
              CordialService.Pick(CordialMode.Standard, 0, 800, 800, all)?.UseId == 1006141 &&
              CordialService.Pick(CordialMode.High, 0, 800, 800, new(72, [normal, hq])) == null,
            "explicit item types never substitute another type");
        Check(CordialService.Pick(CordialMode.Off, 0, 800, 800, all) == null &&
              CordialService.Pick((CordialMode)99, 0, 800, 800, all) == null &&
              CordialService.Pick(CordialMode.Auto, 500, 800, 500, all) == null &&
              CordialService.Pick(CordialMode.Priority, 800, 800, 999, all) == null &&
              CordialService.Pick(CordialMode.Auto, -1, 800, 800, all) == null &&
              CordialService.Pick(CordialMode.Priority, 0, 800, 800, all with { ContentId = 0 }) == null,
            "disabled, invalid, unavailable character and sufficient GP");
        foreach (var invalid in new[]
        {
            new InventoryStack(0, 0, 6142, 1, 0), normal with { Quantity = 0 }, high with { Flags = 1 },
            normal with { Flags = 8 }, hq with { RawItemId = 1006142 }, normal with { RawItemId = 1006141 },
            normal with { Bag = 4 }, normal with { Slot = 35 }, normal with { SpiritbondOrCollectability = 100 }
        })
            Check(CordialService.Pick(CordialMode.Auto, 0, 800, 800, new(72, [invalid])) == null,
                $"unusable, unrelated or mismatched stack {invalid}");
    }

    private static void CheckPercentages(InventorySnapshot bags)
    {
        Check(CordialService.ThresholdGp(90, 1000) == 900 && CordialService.ThresholdGp(40, 1005) == 402 &&
            CordialService.ThresholdGp(50, 1005) == 503 && CordialService.ThresholdGp(40, 0) == 0 &&
            CordialService.ThresholdGp(-1, 900) == 0 && CordialService.ThresholdGp(150, 900) == 900,
            "live cap, rounding and invalid percentages");
        var stock = CordialService.InStock(bags);
        Check(CordialService.OverflowRisk(CordialMode.Priority, 90, 1000, stock) is
            { AtGp: 899, Dose.Gain: 400, Waste: 299, Estimated: false }, "90% and high cordial");
        Check(CordialService.OverflowRisk(CordialMode.Priority, 60, 1000, stock) == null &&
            CordialService.OverflowRisk(CordialMode.Priority, 0, 600, stock) == null &&
            CordialService.OverflowRisk(CordialMode.Off, 100, 600, stock) == null &&
            CordialService.OverflowRisk(CordialMode.High, 90, 0, []) == null, "no false warning for safe/disabled/unknown");
        Check(CordialService.OverflowRisk(CordialMode.Standard, 80, 1000, []) is
            { Dose.Gain: 350, Estimated: true }, "unavailable stock is labelled as estimate");
        Check(CordialService.OverflowRisk(CordialMode.Auto, 80, 1000, [stock[0], stock[^1]]) is
            { AtGp: 649, Waste: 49, Dose.Gain: 400 }, "automatic changes dose away from threshold");
        Check(CordialService.OverflowRisk(CordialMode.Priority, 70, 1000, [stock[2]]) == null &&
            CordialService.OverflowRisk(CordialMode.Priority, 70, 1000, [stock[1]]) is { Waste: 49 },
            "normal and high quality stock have different cap warnings");
        // Compare the UI estimate with every possible live choice for all five item/quality combinations.
        foreach (var mode in Enum.GetValues<CordialMode>())
        for (int mask = 1; mask < 32; ++mask)
        {
            var subset = new InventorySnapshot(72, bags.Stacks.Where((_, i) => (mask & 1 << i) != 0).ToArray());
            const int cap = 913;
            const int percent = 82;
            int threshold = CordialService.ThresholdGp(percent, cap);
            int? maximum = null;
            for (int gp = 0; gp <= cap; ++gp)
            {
                var selected = CordialService.Pick(mode, gp, cap, threshold, subset);
                if (selected == null) continue;
                Check(gp * 100 < percent * cap, "strict percentage comparison");
                maximum = Math.Max(maximum ?? 0, gp + selected.Value.Gain - cap);
            }
            var actual = CordialService.OverflowRisk(mode, percent, cap, CordialService.InStock(subset));
            Check(maximum.HasValue ? (actual?.Waste ?? 0) == maximum && actual?.Estimated != true :
                actual == null || actual.Value.Estimated, $"warning matches live use for {mode}, stock {mask}");
        }
        Console.WriteLine("PASS: GP percentage thresholds and overflow estimates for all 31 nonempty dose combinations.");
    }

    private static void CheckTravel(InventorySnapshot bags, CordialService.Dose hq)
    {
        ConditionFlag[] flying = [ConditionFlag.Mounted, ConditionFlag.InFlight, ConditionFlag.Stealthed];
        Check(flying.All(TravelCordial.Allowed) && TravelCordial.Allowed(ConditionFlag.NormalConditions),
            "ground, mount and flight allowed");
        foreach (var blocked in new[] { ConditionFlag.Gathering, ConditionFlag.ExecutingGatheringAction,
                     ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.Mounting,
                     ConditionFlag.MountOrOrnamentTransition, ConditionFlag.Casting, ConditionFlag.InCombat })
            Check(!TravelCordial.Allowed(blocked), $"not usable during {blocked}");

        var moving = new TravelCordial();
        bool Sample(long at, float x, bool mounted = false, bool walking = true, uint map = 399)
            => moving.StableTravel(at, map, new(x, 0, 0), mounted, walking);
        Check(!Sample(0, 1, walking: false) && !Sample(1000, 1) && !Sample(2000, 1),
            "navigation request and stationary pre-mount interval don't allow drinking");
        Check(!Sample(3000, 4) && !Sample(4000, 9, mounted: true) && Sample(5000, 18, mounted: true),
            "mounting interrupts the walking timer, wait for a stable mounted sample");
        Check(!Sample(6000, 19, mounted: true, map: 400) && !Sample(9000, 20, mounted: true, map: 400),
            "territory change or stale sample resets stability");
        moving.ResetTravel(); // The GBR task queue may be busy even before IsCasting.
        Check(!Sample(10000, 30, mounted: true, map: 400), "GBR busy invalidates the last mounted sample");
        Check(!Sample(11000, 30) && !Sample(12000, 33) && Sample(13000, 38),
            "moving on foot must be continuous over two pathing intervals");
        Check(!Sample(14000, 39, walking: false) && !Sample(15000, 40) && !Sample(16000, 42),
            "interrupted path cannot reuse a previous walking sample");
        moving.ShouldCheck(16100, false, true, false);
        Check(!Sample(17000, 48) && !Sample(18000, 1000), "pause and position jumps reset foot travel");

        var leg = new TravelCordial();
        Check(!leg.ShouldCheck(0, false, true, false) && !leg.ShouldCheck(100, false, false, true),
            "no use during requested pause or animation lock");
        Check(leg.ShouldCheck(200, false, false, false), "initial probe when ready");
        Check(CordialService.ReadyAt(200,179.5f,180)==700 && CordialService.ReadyAt(200,5,240)==235200 &&
              CordialService.ReadyAt(200,10,140)==130200 && CordialService.ReadyAt(100,float.NaN,180)==null &&
              CordialService.ReadyAt(100,180,180)==null,"remaining seconds of shared cooldown");
        leg.SleepUntil(700);
        Check(!leg.ShouldCheck(699,false,false,false) && leg.ShouldCheck(700,false,false,false),
            "wake at cooldown expiry even if shorter than temporary lock fallback");
        var cooling = new TravelCordial(180000);
        for (long t=0;t<180000;t+=100)
            Check(!cooling.ShouldCheck(t,false,false,false), "no probes during shared cooldown");
        Check(cooling.ShouldCheck(180000,false,false,false),"new navigation respects cached deadline");
        cooling.Skip();
        Check(!cooling.ShouldCheck(999999,false,false,false),"do not recheck sufficient GP or no stock");
        var landing = new TravelCordial(10000);
        Check(!landing.ShouldCheck(100,true,false,false) && !landing.ShouldCheck(11000,false,false,false),
            "gathering cancels wakeup even before cooldown expires");
        var use = new CordialService.Submission(hq, hq.Count(bags), true);
        leg.Submitted(700, use);
        Check(!leg.ShouldCheck(1200, false, false, false) && !leg.ShouldCheck(10000, false, false, false),
            "one submission even if client confirmation is delayed");
        var usedHq = bags with { Stacks = bags.Stacks.Select(s => hq.Matches(s) ? s with { Quantity = s.Quantity-1 } : s).ToArray() };
        var usedNormal = bags with { Stacks = bags.Stacks.Where(s=>s.ItemId!=6141 || s.Flags!=0).ToArray() };
        Check(leg.AwaitingDebit(800, () => bags) && leg.AwaitingDebit(900, () => usedNormal) &&
            !leg.AwaitingDebit(1000, () => usedHq) &&
            !leg.AwaitingDebit(2200, () => throw new Exception("stale debit check")),
            "briefly allow the exact quality item debit before the gathering snapshot");
        var rejected = new TravelCordial();
        rejected.Submitted(500, use with { Accepted=false });
        Check(!rejected.ShouldCheck(9000,false,false,false) && !rejected.AwaitingDebit(501,()=>bags),
            "unconfirmed submission never repeats or delays handoff");
        var arrival = new TravelCordial();
        Check(arrival.ShouldCheck(0,false,false,false) && !arrival.ShouldCheck(50,true,false,true) &&
            !arrival.ShouldCheck(3000,false,false,false), "interaction during probe interval permanently closes this leg");
        Console.WriteLine("PASS: cordial mount handoff, sustained walking, flight, cooldown and once-only submission.");
    }

    private static void CheckArrival(InventorySnapshot bags)
    {
        var leg = new TravelCordial();
        Check(!leg.NearPoint(0, 0, 0, true) && !leg.NearPoint(200, 1, float.NaN, true) &&
              !leg.NearPoint(400, 1, -1, true) && !leg.NearPoint(600, 1, 20.01f, true) &&
              leg.NearPoint(800, 1, 20, true), "only a real point within 20 metres qualifies");
        leg.ResetTravel();
        Check(!leg.NearPoint(1000, 1, 16, false) && !leg.NearPoint(1200, 1, 16, false) &&
              !leg.NearPoint(1400, 2, 12, false) && !leg.NearPoint(1600, 2, 13, false) &&
              leg.NearPoint(1800, 2, 11, false) && leg.NearPoint(2000, 2, 11, false),
            "wait for foot travel toward the same point, allow the second check after stopping");
        Check(!leg.ShouldCheck(2050, false, false, true) && !leg.NearPoint(2200, 2, 8, false) &&
              !leg.NearPoint(3000, 2, 5, false), "a busy or stale approach cannot authorize the next one");

        // 157 GP. A short walk, mounting, then just 800 ms on the mount before dismount.
        var hop = new TravelCordial();
        Check(hop.ShouldCheck(0, false, false, false) && !hop.NearPoint(0, 3, 25, false) &&
            !hop.ShouldCheck(800, false, false, true), "before mounting");
        Check(hop.ShouldCheck(2300, false, false, false) && hop.NearPoint(2300, 3, 19, true) &&
            !hop.ShouldCheck(2400, false, false, false) && hop.ShouldCheck(2500, false, false, false) &&
            hop.NearPoint(2500, 3, 16, true), "allow trade recheck on a very short mounted approach");
        int threshold = CordialService.ThresholdGp(60, 1005);
        var dose = CordialService.Pick(CordialMode.Priority, 157, 1005, threshold, bags);
        Check(threshold == 603 && dose is { Gain: 400 }, "low GP selects the high cordial");
        hop.Submitted(2500, new(dose!.Value, 1, true));
        Check(!hop.ShouldCheck(2800, false, false, false) && !hop.ShouldCheck(3500, false, false, false) &&
            hop.AwaitingDebit(3600, () => bags), "no second drink on dismount and preserve the debit guard");

        var far = new TravelCordial();
        for (int t = 0; t <= 2000; t += 200)
            Check(far.ShouldCheck(t, false, false, false) &&
                far.StableTravel(t, 399, new(t / 250f, 0, 0), false, true) == (t == 2000),
                "nearby probes must not shorten or postpone ordinary walking stability");
        Console.WriteLine("PASS: 20m cordial approach, 157 GP short hop, trade recheck and one-use guard.");
    }

    internal static void Catalog(Lumina.GameData data)
    {
        var items = data.Excel.GetSheet<Item>();
        foreach (var (id, name, gain, hqGain, seconds) in new (uint, string, int, int, int)[]
        {
            (16911, "轻型强心剂", 150, 200, 140),
            (6141, "强心剂", 300, 350, 240),
            (12669, "高级强心剂", 400, 0, 180)
        })
        {
            var row = items.GetRow(id);
            Check(row.Name.ExtractText() == name && row.Cooldowns == seconds && row.CanBeHq == (hqGain > 0),
                $"CN item {id}");
            foreach (bool hq in new[] { false, true })
            {
                var stack = new InventoryStack(0, 0, id, 1, (byte)(hq ? 1 : 0));
                var dose = CordialService.Pick(CordialMode.Auto, 0, 800, 800, new(72, [stack]));
                if (hq && hqGain == 0) Check(dose == null, "no HQ high cordial");
                else Check(dose is { } choice && choice.Gain == (hq ? hqGain : gain) && choice.Valid(row) &&
                           choice.Valid(row, mounted:true) &&
                           !choice.Valid(items.GetRow(6142)), $"CN item action, GP and shared cooldown for {name}");
            }
        }
    }
}
