using GatheringLogHelper.Core;
using GatheringLogHelper.Services;
using Newtonsoft.Json;

namespace GatheringLogHelper.Tests;

internal static class GearsetTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"Gearsets: {label}");
            count++;
        }
        const GatheringJob miner = GatheringJob.Miner, bot = GatheringJob.Botanist;
        var low = new GearsetInfo(1, miner, "同名", 630, false);
        var high = new GearsetInfo(100, miner, "同名", 745, false);
        var plant = new GearsetInfo(8, bot, "园艺", 729, false);
        var missing = new GearsetInfo(21, bot, "损坏", 800, true);
        var book = new GearsetBook(1, [low, plant, missing, high]);
        Check(GearsetBook.Empty.Issue(miner,0) == null && GearsetBook.Empty.Issue(bot,8) != null, "GBR default independent of book");
        Check(book.Find(miner,100)==high && book.Find(miner,1)==low && book.Find(bot,8)==plant,
            "one-based slots, gaps and duplicate names");
        Check(book.Find(miner,8)==null && book.Find(bot,100)==null && book.Issue(bot,21)!=null &&
            book.Find(bot,21)==null && book.Issue(miner,3)!=null, "deleted, wrong job or missing weapon");
        Check(book.Find(miner,-1)==low && book.Find(bot,-1)==plant &&
            (book with {Current=8}).Find(miner,-1)==high, "auto prefers current, then highest usable item level");
        Check(!book.Wearing(high,16) && !book.Wearing(low,17) && book.Wearing(low,16), "same job is not necessarily same outfit");
        var change = new GearsetChange(high, 100, 345);
        var equipped = book with {Current=100};
        Check(!change.Confirmed(book,16,2000) && !change.Confirmed(equipped,17,2000) &&
            !change.Confirmed(equipped,16,1100) && change.Confirmed(equipped,16,2000) &&
            !change.Confirmed(equipped with { Entries=[low] },16,2200), "wait for matching slot and job");
        Check(change.TimedOut(6600) && !change.TimedOut(6599), "bounded wait");
        var prefs = new Configuration();
        prefs.For(1).MinerGearset = 100;
        prefs.For(1).BotanistGearset = -1;
        var saved = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(prefs))!;
        Check(saved.For(1).Gearsets == new GearsetChoices(100,-1) && saved.For(2).Gearsets==default &&
            JsonConvert.DeserializeObject<Preferences>("{}")!.Gearsets==default, "per-character and legacy");
        var node = new GatheringNode(9,8,miner,0,90,3,"T","N",NodeKind.Regular,[]);
        var item = new GatheringEntry(99,98,"测试",90,false,false,false,[node],3500);
        var world = new World(0,3,miner,100,100,3000,500);
        Check(!world.CanPlan(item,node) && (world with {ChangingEquipment=true}).CanPlan(item,node) &&
            (world with {Perception=3500}).CanPlan(item,node), "reevaluate perception after same-job change");
        Check(!(world with {Job=bot,OtherJobPerception=3100}).CanPlan(item,node) &&
            !(world with {ChangingEquipment=true}).CanPlan(item,node with { FolkloreUnlocked=false }),
            "do not alternate inadequate sets or skip books");
        Console.WriteLine($"PASS: {count} gearset checks.");
    }
}
