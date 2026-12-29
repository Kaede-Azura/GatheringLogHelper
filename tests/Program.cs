using System.IO.Compression;
using System.Text.Json;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using GatheringLogHelper.Tests;

if (args is ["--check-gbr", var directory, var api])
{
    GbrCompatibilityTests.Run(directory, api);
    return;
}

int count = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new Exception($"FAILED: {label}");
    count++;
}
static Slot S(uint id, bool hidden = false, bool collect = false, int chance = 100) =>
    new(id, hidden, collect, false, chance);
var crystal = new Slot(4, false, false, true, 100);
Slot[] slots = [S(104, collect:true), S(101), S(102), S(103), crystal];
var needed = new HashSet<uint> { 101, 102, 103, 104 };
var planner = new NodePlanner();
Decision Play(Frame f, bool missing = false, int gp = 700, bool wise = false, bool regular = true, int quota = 99)
{
    var d = planner.Decide(f, needed, missing, regular, gp, step => step != Step.Wise || wise, true, true, quota);
    planner.Sent(d);
    return d;
}
Frame Normal(int remaining = 4) => new(remaining, 4, slots, remaining < 4, false);

Check(Play(Normal()) == new Decision(Step.Gather,101), "full node: ordinary first");
Check(planner.Required == 5, "ABCD including one collectible costs five");
Check(Play(Normal(3)).Step == Step.Restore, "recover after spending one");
Check(Play(Normal()).Id == 102 && Play(Normal(3)).Id == 103, "no duplicate while log lags");
Check(Play(Normal(2)) == new Decision(Step.Open,104), "collectible last");
var masterpiece = new Frame(2,4,[],true,false,104,0);
Check(Play(masterpiece).Step == Step.Refine, "one refinement");
Check(Play(masterpiece).Step == Step.Wait, "no duplicate refinement");
Check(Play(masterpiece with { Value = 100 }).Step == Step.Collect, "free refine still collects once");
Check(Play(masterpiece with { Value = 100 }).Step == Step.Back, "do not collect twice");
Check(Play(Normal(1)).Step == Step.Leave, "unused integrity");
// Five ordinary targets at a four-use node. Recovery must never be selected at full integrity,
// even when the client reports both recovery actions available.
foreach (bool free in new[] { false, true })
{
    var five = new NodePlanner();
    var choices = new[] { S(201), S(202), S(203), S(204), S(205) };
    var left = choices.Select(s => s.Id).ToHashSet();
    var full = new Frame(4, 4, choices, false, false);
    int gp = 600;
    Decision Next(int current)
    {
        var input = full with { Integrity = current, Touched = five.Attempted.Count > 0 };
        var d = five.Decide(input, left, false, true, gp, step => step != Step.Wise || free, false, false);
        five.Sent(d);
        if (d.Step == Step.Gather) left.Remove(d.Id);
        if (d.Step == Step.Restore) gp -= 300;
        return d;
    }
    Check(Next(4) == new Decision(Step.Gather, 201) && five.Required == 5, "4/4: gather first, need five");
    Check(Next(3).Step == (free ? Step.Wise : Step.Restore) && five.Required == 4, "3/4: recover once");
    for (int i = 0; i < 4; i++)
        Check(Next(4 - i) == new Decision(Step.Gather, (uint)(202 + i)), "after recovery: one per remaining target");
    Check(left.Count == 0 && gp == (free ? 600 : 300), "five targets, a single free or paid recovery");
}
Console.WriteLine("PASS: 4/4 gather, 3/4 restore once (free or 300 GP), 4/4 gather remaining four.");
planner = new();
Check(Play(Normal(2), gp:0, wise:true).Step == Step.Wise, "prefer free restore");
planner = new();
Check(Play(Normal(2), quota:1).Step == Step.Gather && planner.Required == 1, "achievement quota");
needed = [104]; planner = new();
Check(Play(Normal(1),gp:100).Step == Step.Leave, "no last integrity refinement");
needed = [999]; planner = new();
Check(Play(Normal(),true).Step == Step.Reveal && Play(Normal(),true).Step == Step.Refresh,
    "one reveal then fallback crystal");
Check(Play(Normal(),true).Step == Step.Leave, "single fallback");
slots = [S(999,true),S(998,true),S(104,collect:true),crystal];
planner = new();
Check(Play(Normal(),true) == new Decision(Step.Gather,999), "already visible hidden");
Check(Play(Normal(3),true).Step == Step.Leave, "no extra shard after productive hit");
needed = [997]; planner = new();
Check(Play(Normal(),true,regular:false).Step == Step.Leave, "no shard on timed point");
Check(Play(Normal(),true).Step == Step.Refresh, "wrong hidden: rotate");
slots = [S(10099,true),S(10335,true)];
planner = new();
Check(Play(Normal(),true).Step == Step.Leave, "special crystals never filler");
planner = new();
slots = [S(997,chance:95),S(104,collect:true)];
Check(Play(Normal()).Step == Step.Boost5 && Play(Normal()).Step == Step.Gather, "boost at most once");
planner = new();
needed = [997,104];
Check(Play(Normal(2), gp:299).Step == Step.Gather, "insufficient GP: skip optional actions");
Check(NodePlanner.ResetAfterLastHit(Step.Gather,1,Normal()), "revisit");
Check(NodePlanner.ResetAfterLastHit(Step.Collect,1,Normal() with { Masterpiece=104,Touched=true }), "collectible revisit");
Check(!NodePlanner.ResetAfterLastHit(Step.Restore,1,Normal()), "restore is not revisit");
planner.Revisit = true;
Check(Play(Normal(), true).Step == Step.Leave, "never hit revisit");

var regular = new GatheringNode(11,1,GatheringJob.Miner,0,50,22,"T","Z",NodeKind.Regular,[]);
var timed = regular with { PointId=12, BaseId=2, Kind=NodeKind.Timed, Windows=[new(1380, 120)] };
Check(Routes.Left(timed, 0) == 60 && Routes.Left(timed,59) == 1 &&
      Routes.Left(timed,60) == 0 && Routes.Left(timed,1380) == 120, "midnight half-open windows");
var world = new World(0,22,GatheringJob.Miner,100,100,5000,800);
var a = new GatheringEntry(101,51,"A",10,false,false,false,[regular]);
var b = a with { ItemId=102, GatheringItemId=52, Nodes=[regular, timed] };
var c = a with { ItemId=103, GatheringItemId=53, Nodes=[timed], Gathered=true };
var d1 = a with { ItemId=104, GatheringItemId=54, Nodes=[regular], Sublime=true };
var visited = new Visits();
var routes = Routes.Plan([a,b,c,d1],new(),world,visited,100);
Check(routes.Count == 2 && routes[0].Node == timed && routes[1].Targets.Length == 2, "timed and coalescing");
var one = routes[1];
Check(Routes.Plan([a with { Nodes=[regular with { FolkloreUnlocked=false }] }],new(),world,visited,0).Count == 0, "locked tome");
Check(Routes.Plan([b],new(Kind:NodeKind.Regular),world,visited,0).Single().Node == regular, "node filters");
Check(Routes.Plan([b],new(),world with { Miner = 1 },visited,0).Count == 0, "job level");
Check(Routes.Plan([a with { Collectable=true }],new(),world with { MinerCollect=false },visited,0).Count == 0,
    "locked collectable action");
Check(Routes.Plan([b],new(),world with { Minute = 120 },visited,0).Single().Node == regular, "closed windows");
var dark = b with { ItemId = 10335, Hidden = true, Nodes = [timed, timed with { BaseId = 340 }] };
Check(Routes.Plan([dark],new(),world,visited,0).First().Node.BaseId == 340, "prefer dark matter sole hidden");
var both = b with { Nodes = [regular, timed with { Job=GatheringJob.Botanist }] };
Check(!new Filter(Exclusive:true).Accept(both), "shared items don't count for job-specific achievements");
for (int i=0;i<5;++i) visited.Record(one,1000+i,11,0,"miss");
Check(!visited.CanVisit(1,1005) && visited.CanVisit(1,182000) && visited.Used(11,1005), "failure cooldown");
visited.Record(one,183000,11,1,"ok");
Check(visited.Reasons.Count == 0, "successful recovery");
InventorySnapshot old = new(1, [new(0,0,101,99,0)]);
InventorySnapshot plus = new(1, [new(0,0,101,101,0)]);
var sent = new Pending(new(Step.Gather,101),Normal(),old,100,2);
var v = new Visit(one,11,old,2) { Pending = sent };
v.Planner.Sent(sent.Action);
v.Observe(plus, _=>false);
Check(!v.AllVerified(_=>false), "inventory alone does not confirm");
v.Observe(plus, _=>true);
Check(v.AllVerified(_=>true) && v.Receipts[101]==2, "registered and exact gain");
Check(!sent.Complete(Normal(3),v,200) && sent.Complete(Normal(3),v,1200), "action debounce");
v.Observe(new(1,[new(0,0,101,101,0),new(0,1,102,1,0)]),_=>true);
Check(!v.AllVerified(_=>true), "unrelated item invalidates cleanup");
var encoded = ListExport.Encode([10099, 10335, 10099]);
using (var zip = new GZipStream(new MemoryStream(Convert.FromBase64String(encoded)),CompressionMode.Decompress))
{
    Check(zip.ReadByte()==6, "GBR list format");
    using var doc = JsonDocument.Parse(zip);
    var root = doc.RootElement;
    Check(root.GetProperty("ItemIds").GetArrayLength()==2 && root.GetProperty("Quantities").GetProperty("10335").GetInt32()==1 &&
        !root.GetProperty("Enabled").GetBoolean() && root.TryGetProperty("PrefferedLocations",out _), "export contents");
}
InventoryTests.Run();
SessionTests.Run();
SinglePointTestTests.Run();
SinglePointOutcomeTests.Run();
RegisteredTestTests.Run();
StartupTests.Run();
LifestreamIpcTests.Run();
HomeWorldReturnTests.Run();
NavexIpcTests.Run();
NavexBridgeTests.Run();
LandingTests.Run();
VnavLandingTests.Run();
DiagnosticLogTests.Run();
DispatchTests.Run();
CordialTests.Run();
HiddenRetryTests.Run();
FirstRunGuideTests.Run();
RepairInspectionTests.Run();
RepairWindowTests.Run();
RepairServiceTests.Run();
TimedTests.Run();
NavigationWatchTests.Run();
IdyllshireTransferWatchTests.Run();
ConfirmationTests.Run();
PermissionTests.Run();
FolkloreTests.Run();
ProgressFieldTests.Run();
GearsetTests.Run();
SublimeTests.Run();
RollTests.Run();
ReportTests.Run();
SnapshotTests.Run();
Console.WriteLine($"PASS: {count} planner, session and export checks + inventory and roll receipt suites.");
if(args.Length > 0) CatalogTests.Run(args[0]);
