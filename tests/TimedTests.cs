using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using static GatheringLogHelper.Integration.GatheringWindowAdapter;

namespace GatheringLogHelper.Tests;

internal static class TimedTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string text)
        {
            if (!ok) throw new InvalidOperationException($"Timed: {text}");
            ++count;
        }

        var n = new GatheringNode(33967, 834, GatheringJob.Miner, 0, 90, 958, "加雷马", "钻井平台",
            NodeKind.Timed, [new(0, 120), new(720, 120)]) { Center = new(100, 100) };
        var regular = n with { Kind = NodeKind.Regular, Windows = [], BaseId = 1 };
        var water = new GatheringEntry(36215,658,"极硬水",90,false,false,false,[n]);
        var ore = new GatheringEntry(36216,647,"北洲苦灰石",90,false,false,false,[n],2990);
        var rock = new GatheringEntry(37279,695,"艾布拉纳赛黄晶原石",90,false,false,false,[n],3230);
        var prime = new GatheringEntry(37694,704,"不定性铁陨石",90,false,true,false,[n],3700)
            { SublimeVariantId = 705 };
        var variant = prime with { ItemId = 37695, GatheringItemId = 705, Sublime = true, SublimeVariantId = 0 };
        GatheringEntry[] all = [water, ore, rock, prime, variant];
        var world = new World(3,958,GatheringJob.Miner,100,100,4100,720) { Position = new(100, 110) };
        foreach (var (stat,size) in new[] { (2989,1), (2990,2), (3230,3), (3700,5) })
            Check(Routes.Plan(all,new(),world with { Perception=stat },new(),0).Single().Targets.Length == size,
                "actual thresholds at 834");
        Check(!PerceptionBlocked(true,3700,3700) && PerceptionBlocked(true,3700,3699) &&
            PerceptionBlocked(false,3700,3699) && PerceptionBlocked(true,null,4000), "requirement flag vs stat");
        Check(Chance(0x646362ff,0x01020364,3)==-1 && Chance(0x646362ff,0x01020364,7)==100 &&
            Chance(0x646362ff,0x01020364,4)==1 && Chance(0x646362ff,0x01020364,1)==99, "independent slot halves");
        Check(!(new Slot(36216,false,false,false,0) { ConfirmedEnabled=true }).Selectable,
            "known zero probability stays blocked");
        Check(new Preferences() is { CordialPercent:40, Cordial:CordialMode.Priority },
            "threshold default and priority order");
        var slots = all[..4].Select(e => new Slot(e.ItemId, false, e.Collectable, false, 100)
            { HasRequirement = e.RequiredPerception > 0 }).ToArray();
        var frame = new Frame(5,6,slots,true,false);
        var route = Routes.Plan(all,new(),world,new(),0).Single();
        var start = new InventorySnapshot(77, []);
        var v = new Visit(route,33967,start,10);
        HashSet<uint> needed = all.Select(t => t.ItemId).ToHashSet();
        needed.Remove(water.ItemId);
        v.Planner.Sent(new(Step.Gather,water.ItemId));
        v.Done.Add(water.ItemId);
        v.Receipts[water.ItemId] = 1;
        Decision Next(Frame f) => v.Planner.Decide(f,needed,false,false,800,_=>false,true,true,
            v.DecisionQuota(10,needed));
        Check(Next(frame)==new Decision(Step.Gather,ore.ItemId), "5/6 after water: next ordinary item");
        v.Planner.Sent(Next(frame));
        Check(Next(frame)==new Decision(Step.Gather,rock.ItemId), "last slot also available");
        v.Planner.Sent(Next(frame));
        Check(Next(frame)==new Decision(Step.Open,prime.ItemId), "prime after both ordinary materials");
        var unknown = frame with { Slots=[slots[3] with { Chance=-1 }] };
        Check(v.UnresolvedTarget(unknown,needed,9,4100)==prime &&
            v.UnresolvedTarget(unknown,needed,0,4100)==null, "unresolved target prevents exit unless quota reached");
        var delivery = prime with { Nodes = [regular], Delivery = new(70996, "缇索加", "解锁任务"), DeliveryUnlocked = true };
        var companion = ore with { Nodes = [regular] };
        var deliveryRows = new[] { delivery, companion };
        var absent = new Visit(new Route(regular, delivery, deliveryRows, int.MaxValue, 0), 1, start, 2);
        var visible = new Frame(3, 4, [slots[1]], true, false);
        Check(absent.CanDeferDelivery(delivery, visible, deliveryRows) &&
            !absent.CanDeferDelivery(companion, visible, deliveryRows) &&
            !absent.CanDeferDelivery(delivery, visible with { Slots = [] }, deliveryRows) &&
            !absent.CanDeferDelivery(delivery, visible with { Slots = [slots[1], slots[3] with { Blocked = true }] }, deliveryRows) &&
            !absent.CanDeferDelivery(delivery, visible, all),
            "only a missing delivery with a verified same-node slot may be deferred");
        absent.Planner.Sent(new(Step.Collect, delivery.ItemId));
        Check(!absent.CanDeferDelivery(delivery, visible, deliveryRows), "never bypass a submitted collection");
        var visitsForDelivery = new Visits();
        visitsForDelivery.DeferDelivery(delivery.ItemId);
        Check(visitsForDelivery.DeliveryBlock(deliveryRows, new()) == null &&
            visitsForDelivery.DeliveryBlock([delivery], new())?.Contains("暂不可采") == true &&
            new Visits().DeliveryBlock([delivery with { DeliveryUnlocked = false }], new())?.Contains("解锁") == true &&
            new Visits().DeliveryBlock([delivery with { DeliveryUnlocked = null }], new())?.Contains("未确认") == true &&
            new Visits().DeliveryBlock([delivery], new()) == null, "explain a delivery-only standstill without hiding other routes");
        Check(Routes.Plan(deliveryRows, new(), world, visitsForDelivery, 0).Single().Targets.SequenceEqual([companion]) &&
            Routes.Plan(deliveryRows, new(), world, new Visits(), 0).Single().Targets.Length == 2,
            "one-run item deferral leaves same-node items and next run intact");
        Check(Next(unknown with { Slots=[unknown.Slots[0] with { ConfirmedEnabled=true }] }) ==
            new Decision(Step.Open,prime.ItemId), "an enabled verified unknown slot gets no guessed boost");
        needed.ExceptWith([ore.ItemId,rock.ItemId]);
        v.Planner.Sent(Next(frame));
        v.Planner.Sent(new(Step.Roll,prime.ItemId));
        v.Planner.ConfirmRoll(variant.ItemId);
        v.Planner.Sent(new(Step.Roll,prime.ItemId));
        v.Planner.ConfirmRoll(prime.ItemId);
        v.ConfirmedRolls=2;
        v.Receipts[prime.ItemId]=v.Receipts[variant.ItemId]=1;
        v.Done.UnionWith([ore.ItemId,rock.ItemId,prime.ItemId,variant.ItemId]);
        needed.Clear();
        var capped = new Frame(2,6,[],true,false,prime.ItemId,1000,1000);
        var back = Next(capped);
        Check(back.Step == Step.Back && v.Planner.RollCount == 2,
            "after both drops return to the ordinary window with two uses remaining");
        v.Planner.Sent(back);
        foreach (int integrity in new[] { 1, 2, 6 })
            Check(Next(frame with { Integrity=integrity }).Step == Step.Leave,
                "a mixed node exits with ordinary items still selectable");
        var shortRoute = route with {Targets=[water,prime,variant]};
        var mixed = new Visit(shortRoute,33967,start,1);
        var oneHit = new Pending(new(Step.Gather,water.ItemId),frame,start,100,1);
        mixed.Pending=oneHit;
        mixed.Planner.Sent(oneHit.Action);
        mixed.Observe(new(77,[new(0,0,water.ItemId,1,0)]),id=>id==water.GatheringItemId);
        Check(!oneHit.Complete(frame,mixed,1000) && oneHit.Complete(frame with {Integrity=4},mixed,1200),
            "inventory + log cannot trigger opening while durability is stale");
        var missing = new HashSet<uint> { prime.ItemId,variant.ItemId };
        int quota = mixed.DecisionQuota(0,missing);
        Check(quota==2 && mixed.DecisionQuota(0,new HashSet<uint>())==0 &&
              new Visit(shortRoute with {Node=regular},33967,start,1).DecisionQuota(0,missing)==0,
            "only finish selected collectibles on the current mixed timed node");
        var next = mixed.Planner.Decide(frame with {Integrity=4},missing,false,false,400,
            _=>false,false,true,quota);
        Check(next==new Decision(Step.Open,prime.ItemId),
            "milestone reached by ordinary hit must not preempt prime slot");
        var onlyVariant=shortRoute with { Targets=[water,variant] };
        Check(new Visit(onlyVariant,33967,start,1).DecisionQuota(0,new HashSet<uint>{variant.ItemId})==1,
            "known prime with missing variant still gets a turn");
        // A single ordinary registration ends this visit even with a usable stack and four uses left.
        var stock = new InventorySnapshot(77,[new(0,0,water.ItemId,1,0)]);
        var plus = new InventorySnapshot(77,[new(0,0,water.ItemId,3,0)]);
        v = new Visit(route with { Anchor=water, Targets=[water,ore], Sublime=null },33967,stock,1);
        needed.Add(water.ItemId);
        var gather = Next(frame);
        Check(gather == new Decision(Step.Gather,water.ItemId), "ordinary target is gathered once");
        v.Planner.Sent(gather);
        v.Pending = new Pending(gather,frame,stock,100,2);
        var hit = frame with { Integrity=4 };
        v.Observe(stock,_=>true);
        Check(!v.Pending.Complete(hit,v,1300) && !v.AllVerified(_=>true),
            "preexisting stock and a log bit cannot confirm a new ordinary hit");
        v.Observe(plus,_=>true);
        Check(!v.Pending.Complete(frame,v,1300) && v.Pending.Complete(hit,v,1300) &&
            v.Done.Count==1 && v.Receipts[water.ItemId]==2, "account for only the new quantity and one registration");
        v.Pending = null;
        needed.Clear();
        Check(Next(hit).Step == Step.Leave && v.AllVerified(_=>true), "exit immediately with verified receipts");
        needed.Add(ore.ItemId);
        Check(Next(hit).Step == Step.Leave, "do not start another ordinary target after quota");
        var reset = frame with { Integrity=6 };
        v = new Visit(route,33967,start,10);
        v.Planner.Revisit = NodePlanner.ResetAfterLastHit(Step.Gather,1,reset);
        needed.UnionWith(all.Select(e => e.ItemId));
        Check(v.Planner.Revisit && Next(reset).Step == Step.Leave,
            "a revisit exits even with all ordinary and collectible targets available");

        var near = world with { Minute=105 };
        var far = near with { Territory=20,Job=GatheringJob.Botanist };
        List<Route> future = [];
        var single = Routes.Plan([water],new(),near,new(),0,future).Single();
        Check(single.Trip is { TooLate:false } && future.Count==0,"nearby short visit can fit");
        Check(Routes.Plan([water],new(),far,new(),0,future).Count==0 &&
              future is [{ Deferred:true, OpensIn:615 }] && future.Single().OpensFrom(106)==614,
              "cross-zone + job change deferred to next ET");
        const long day = 4_200_000;
        long epoch = 412345 * day;
        var server = new EorzeaClock();
        server.Update(100, 0);
        List<Route> unsynced = [];
        var regularOnly = water with { Nodes = [regular], ItemId = 445, GatheringItemId = 778 };
        Check(server.Minute == -1 && server.UnixMilliseconds == null &&
              Routes.Plan([water, regularOnly], new(), world with { Minute = server.Minute }, new(), 100, unsynced)
                  is [{ Node.Kind: NodeKind.Regular }] && unsynced.Count == 0,
              "until server sync, no timed window is inferred and regular nodes stay eligible");
        server.Update(200, long.MaxValue);
        Check(server.Minute == -1, "an invalid timestamp cannot overflow to a valid ET");
        const long futureDay = 600_000 * day;
        server.Update(300, futureDay / 1000 - 1);
        Check(server.Minute == 1439 && server.UnixMilliseconds == futureDay - 1000 &&
              single.Countdown(server.UnixMilliseconds.Value, true) == (true, 1),
              "post-2038 server seconds feed the same midnight countdown");
        server.Update(1_300, 0);
        Check(server.Minute == 0 && server.UnixMilliseconds == futureDay,
              "a brief missing sample advances from the last server time across midnight");
        server.Update(5_300, -1);
        Check(server.UnixMilliseconds == futureDay + 4000, "last valid sample covers a five-second gap");
        server.Update(5_301, 0);
        Check(server.UnixMilliseconds == null, "invalid samples cannot extend the sync grace period");

        var clockQueue = new RouteQueue();
        List<GatheringNode> pendingTime = [];
        bool AwaitServer(GatheringEntry[] entries, Filter? scope = null, uint? blocked = null, uint testBase = 0)
        {
            List<Route> next = [];
            var available = Routes.Plan(entries, scope ?? new(), world with { Minute = server.Minute },
                new(), 5_301, next, pendingTime);
            clockQueue.Update(available, next, blocked);
            return clockQueue.NeedsServerTime(pendingTime, blocked, testBase);
        }
        Check(AwaitServer([water]) && clockQueue.Open.Count == 0 && clockQueue.Upcoming.Count == 0 &&
              !AwaitServer([water, regularOnly]) && clockQueue.Select(0)?.Node == regular,
              "after sync loss wait for a timed target, but dispatch an available regular station first");
        Check(AwaitServer([water, regularOnly], testBase: n.BaseId) && !AwaitServer([water], testBase: regular.BaseId) &&
              !AwaitServer([water], blocked: n.TerritoryId), "respect single-station and transfer restrictions");
        clockQueue.SkipDispatched(single);
        Check(!AwaitServer([water]), "a manually skipped station never causes an indefinite sync wait");
        clockQueue.Restore(n.BaseId);
        Check(!AwaitServer([water with { Gathered = true }]) &&
              !AwaitServer([water with { Nodes = [n with { FolkloreUnlocked = false }] }]) &&
              !AwaitServer([water with { Nodes = [n with { Windows = [] }] }]) &&
              !AwaitServer([water], new(Kind: NodeKind.Regular)),
              "completed, locked, unscheduled and filtered targets do not wait for the clock");
        var sharedOnly = water with { Nodes = [n, n with { Job = GatheringJob.Botanist, BaseId = 2 }] };
        Check(!AwaitServer([sharedOnly], new() { SharedAlongside = true }) && AwaitServer([sharedOnly]),
              "shared materials wait only when independently targeted");
        Check(!AwaitServer([variant]) && AwaitServer([prime with { Gathered = true }, variant]),
              "a timed sublime variant still needs an eligible source");
        server.Update(5_502, futureDay / 1000 + 175);
        Check(server.Minute == 60 && server.UnixMilliseconds == futureDay + 175_000,
              "a fresh server sample immediately replaces the estimate");
        Check(!AwaitServer([water]) && pendingTime.Count == 0 && clockQueue.Select(0)?.Node == n,
              "fresh sync releases the wait and dispatches the open target");
        server.Update(5_700, futureDay / 1000 + 350);
        Check(!AwaitServer([water]) && clockQueue.Open.Count == 0 && clockQueue.Upcoming.Single().OpensIn == 600,
              "if the window closed before sync, use the next one");

        // Dispatch halfway through each real second. The event at 350s must
        // qualify as a natural close using the original monotonic travel estimate.
        const long closeAt = 350_000;
        var observed = new TimedClosure(closeAt);
        int recognized = 0;
        for (int second = 60; second < 235; ++second)
        {
            long dispatched = second * 1000L + 500;
            server.Update(dispatched, epoch / 1000 + second);
            var trip = Routes.Plan([water], new(), world with { Minute = server.Minute }, new(), dispatched).Single();
            server.Update(closeAt - 100, epoch / 1000 + 349);
            if (observed.Check(trip, closeAt, server.Minute, false, false) != ClosureState.Wait) continue;
            server.Update(closeAt + 100, epoch / 1000 + 350);
            if (observed.Check(trip, closeAt + 100, server.Minute, false, false) == ClosureState.Closed &&
                trip.Countdown(server.UnixMilliseconds!.Value, false) == (false, 0)) ++recognized;
        }
        Check(recognized == 175, $"server ET, arrival estimate and expiry agree at {recognized}/175 dispatch phases");
        Check(single.Countdown(epoch, false) == (false, 350) &&
            single.Countdown(epoch + 1000, false) == (false, 349) &&
            single.Countdown(epoch + 349_999, false) == (false, 1) &&
            single.Countdown(epoch + 350_000, false) == (false, 0),
            "live countdown uses exact seconds, rounds up and stops at closure");
        Check(single.Countdown(epoch + 350_000, true) == (true, 1750) &&
            single.Countdown(epoch + 2_099_999, true) == (true, 1) &&
            single.Countdown(epoch + 2_100_000, true) == (false, 350),
            "waiting switches from time until opening to time until closing");
        var deferred = future.Single();
        Check(deferred.Countdown(epoch + 306_250, true) == (true, 1794) &&
            deferred.Countdown(epoch + 2_100_000, true) == (false, 350) && deferred.OpensFrom(720) == 0,
            "deferred route skips only the window rejected by travel planning");
        Check((single with { Node = regular }).Countdown(epoch, false) == (false, 0) &&
            (single with { Node = n with { Windows = [] } }).Countdown(epoch, true) == (false, 0),
            "no fabricated timer for regular nodes or unknown windows");
        var other = water with { Nodes=[regular], ItemId=444, GatheringItemId=777 };
        Check(Routes.Plan([water,other],new(),far,new(),0,future).Single().Node==regular, "dispatch alternative");
        Check(Routes.Plan([water],new(),far with {Minute=720},new(),0,future).Single().Node==n,
            "next window dispatchable without a manual reset");
        Check(Routes.Plan([water],new(),world with {Minute=119},new(),0).Count==0, "final ET minute rejected");
        var midnight = n with { Windows=[new(1380,120),new(660,120)] };
        Check(Routes.NextOpening(midnight,59)==601 && Routes.NextOpening(midnight,1439)==661,
            "deferred across midnight");
        var overnight = single with { Node = midnight };
        Check(overnight.Countdown(epoch - 1, false) == (false, 176) &&
            overnight.Countdown(epoch, false) == (false, 175) &&
            overnight.Countdown(epoch + 175_000, false) == (false, 0) &&
            single.Countdown(epoch - 1, true) == (true, 1),
            "closing and opening timers wrap at ET midnight");
        var watch = new ArrivalWatch();
        Check(watch.Check(single,1500,false,true,false)==null &&
            watch.Check(single,6500,false,true,true)==null &&
            watch.Check(single,8000,false,true,false)==null &&
            watch.Check(single,14000,false,true,false)!=null, "arrival allows temporary loading then detects loss");
        Check(watch.Check(single,90000,true,true,false)==null && watch.Check(single,90000,false,false,false)!=null,
            "the arrival watch only cancels navigation, never an active interaction");

        // A 04:00–08:00 ephemeral point. The timestamp used for navigation is
        // deliberately earlier than the ET boundary. UI and server can lag.
        var wood = n with { Job=GatheringJob.Botanist, Windows=[new(240, 240)] };
        var plant = prime with { Nodes=[wood], SublimeVariantId=0 };
        var botanist = world with { Job=GatheringJob.Botanist, Minute=460 };
        var timed = Routes.Plan([plant],new(),botanist,new(),0).Single();
        long end = timed.Trip!.ClosesAt;
        Check(ActionId(Step.Collect, wood.Job)==815 && ActionId(Step.Collect,n.Job)==240,
            "botanist and miner collect actions");
        Check(!TimedClosure.NearEnd(timed,end-5000) && TimedClosure.NearEnd(timed,end-500) &&
            !TimedClosure.NearEnd(timed,end+12000) && !TimedClosure.NearEnd(timed with { Node=regular },end) &&
            !TimedClosure.NearEnd(timed with { Trip=null },end) &&
            !TimedClosure.NearEnd(timed with { OpensIn=60 },end), "only the dispatched timed window can expire");
        var expired = new Visit(timed,wood.PointId,start,1);
        int calls = 0;
        var rejected = DispatchResult.Use(0, () => { ++calls; return false; });
        Check(!RunController.AwaitExpiryOnRejection(expired, rejected, end-5000) &&
            !RunController.AwaitExpiryOnRejection(expired, DispatchResult.Submitted, end) &&
            !RunController.AwaitExpiryOnRejection(expired, new(false,562), end) &&
            !RunController.AwaitExpiryOnRejection(new Visit(timed with {Node=regular},1,start,1), rejected, end) &&
            expired.Closing==null, "a regular point, early rejection, blocked skill or accepted skill cannot enter recovery");
        Check(RunController.AwaitExpiryOnRejection(expired,rejected,end) &&
            expired.Closing is { UnconfirmedSkill:true }, "the rejected BTN collect enters observation");
        var closing = expired.Closing!;
        Check(closing.Check(timed,end,-1,false,false)==ClosureState.Wait &&
            closing.Check(timed,end,479,false,false)==ClosureState.Wait &&
            closing.Check(timed,end+1200,480,true,false)==ClosureState.Wait &&
            closing.Check(timed,end+2300,480,false,false)==ClosureState.Closed,
            "wait for both ET 08:00 and the interaction to end");
        Check(closing.Check(timed,end+2000,480,false,true)==ClosureState.Unsafe &&
            closing.Check(timed,end+TimedClosure.Timeout,480,true,false)==ClosureState.Unsafe &&
            closing.Check(timed,end+TimedClosure.Timeout,479,false,false)==ClosureState.Unsafe &&
            closing.Check(timed with { Node=regular },end,480,false,false)==ClosureState.Unsafe,
            "other prompt, open UI, clock mismatch and ordinary points retain stop guards");
        var across = timed with { Node=midnight };
        Check(closing.Check(across,end+500,59,false,false)==ClosureState.Wait &&
            closing.Check(across,end+1900,60,false,false)==ClosureState.Closed,
            "overnight closure follows actual ET");
        expired.Observe(start,_=>false);
        Check(calls==1 && expired.Receipts.Count==0 && expired.Done.Count==0 && expired.Pending==null &&
            expired.CleanupMode(DiscardMode.Safe,false)==DiscardMode.Preview &&
            expired.CleanupMode(DiscardMode.Full,false)==DiscardMode.Preview &&
            expired.CleanupMode(DiscardMode.Off,false)==DiscardMode.Off,
            "an unconfirmed collection creates no credit or discard authority");
        var nextVisit = new Visit(timed,wood.PointId,start,1);
        Check(nextVisit.CleanupMode(DiscardMode.Safe,false)==DiscardMode.Safe &&
            nextVisit.CleanupMode(DiscardMode.Full,true)==DiscardMode.Preview,
            "one interrupted node does not change subsequent permissions or the pause guard");
        var missed = new Visits();
        missed.Complete(expired,end+2500,1);
        missed.Complete(expired,end+2800,1);
        Check(!missed.CanVisit(wood.BaseId,end+3000) && missed.CanVisit(wood.BaseId,end+7000) &&
            Routes.Plan([plant],new(),botanist with { Minute=240 },missed,end+4_200_000).Count==1,
            "expiration never exhausts the failure allowance or blocks the next window");
        var hitPlant = new Decision(Step.Collect,plant.ItemId);
        nextVisit.Planner.Sent(hitPlant);
        nextVisit.Pending=new(hitPlant,new(2,4,[],true,false,plant.ItemId,150,1000),start,end-500,1);
        nextVisit.Closing=new(end);
        nextVisit.Observe(new(77,[new(0,0,plant.ItemId,1,8) { SpiritbondOrCollectability=150 }]),
            id=>id==plant.GatheringItemId);
        missed.Complete(nextVisit,end+8000,1);
        Check(nextVisit.AllVerified(id=>id==plant.GatheringItemId) && nextVisit.Done.SetEquals([plant.ItemId]) &&
            nextVisit.Receipts[plant.ItemId]==1 && !missed.Reasons.ContainsKey(wood.BaseId),
            "a previously sent collect can still settle from late inventory and log receipts");
        var visits = new Visits();
        visits.MissedWindow(single,14000,"lost");
        Check(!visits.CanVisit(n.BaseId,18000) && visits.CanVisit(n.BaseId,90000) &&
            visits.CanVisit(regular.BaseId,18000), "lost point only cools down this base in the current window");
        visits.Stuck(single,14000,5);
        Check(!visits.CanVisit(n.BaseId,18000) && visits.CanVisit(n.BaseId,90000) &&
            visits.CanVisit(regular.BaseId,18000), "stuck on timed route only blocks this window");
        visits.Stuck(single with { Node=regular, Trip=null },14000,5);
        Check(!visits.CanVisit(regular.BaseId,193999) && visits.CanVisit(regular.BaseId,194000),
            "stuck regular route cools down for three minutes");

        const string prompt = "确定要中止采集吗？\n※此采集地点将会消失。";
        const string label = "确定要中止";
        Check(MatchesLeaveBox(0, 51, label, label) && MatchesLeaveBox(51, 51, label, label) &&
            !MatchesLeaveBox(51, 52, label, label) && !MatchesLeaveBox(0, 0, label, label) &&
            !MatchesLeaveBox(51, 51, "舍弃收藏品", label) && !MatchesLeaveBox(0, 51, "", ""),
            "bind to the same gathering prompt and reject unrelated checkboxes");
        Check(InspectPrompt(prompt.Replace("\n",""),prompt,true,false,false,ExitStage.Requested,0)==LeavePrompt.Check &&
            InspectPrompt(prompt,prompt,true,true,true,ExitStage.Checked,100)==LeavePrompt.Confirm &&
            InspectPrompt(prompt,prompt,true,true,true,ExitStage.Confirmed,200)==LeavePrompt.Wait &&
            InspectPrompt(prompt,prompt,false,false,true,ExitStage.Requested,0)==LeavePrompt.Confirm &&
            InspectPrompt("确定要中止采集吗？",prompt,false,false,true,ExitStage.Requested,0)==LeavePrompt.Unknown,
            "only own exact prompt, wait for native button and never confirm twice");
        Check(InspectPrompt(prompt,prompt,true,true,false,ExitStage.Requested,0)==LeavePrompt.Check &&
            InspectPrompt(prompt,prompt,true,true,false,ExitStage.Checked,599)==LeavePrompt.Wait &&
            InspectPrompt(prompt,prompt,true,true,false,ExitStage.Checked,600)==LeavePrompt.Clear &&
            InspectPrompt(prompt,prompt,true,true,false,ExitStage.Cleared,750)==LeavePrompt.Wait &&
            InspectPrompt(prompt,prompt,true,false,false,ExitStage.Cleared,900)==LeavePrompt.Recheck &&
            InspectPrompt(prompt,prompt,true,true,false,ExitStage.Rechecked,1600)==LeavePrompt.Wait &&
            InspectPrompt(prompt,prompt,true,true,true,ExitStage.Rechecked,1800)==LeavePrompt.Confirm,
            "stuck checkbox gets a single off/on cycle across frames, then waits for enabled Yes");
        Check(InspectPrompt(prompt,prompt,true,false,true,ExitStage.Checked,850)==LeavePrompt.Wait &&
            InspectPrompt(prompt,prompt,true,false,true,ExitStage.Rechecked,1800)==LeavePrompt.Wait &&
            InspectPrompt(prompt,prompt,false,false,true,ExitStage.Checked,850)==LeavePrompt.Unknown &&
            InspectPrompt("舍弃收藏品",prompt,true,false,false,ExitStage.Cleared,900)==LeavePrompt.Unknown,
            "respect a manual uncheck or dialog replacement during recovery");
        Console.WriteLine($"PASS: {count} timed route, gathering window and exit checks.");
    }
}
