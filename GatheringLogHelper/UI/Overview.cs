using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private readonly HashSet<(uint Base, int Group)> expanded = [];
    private long refreshSpinUntil;
    private bool showDoneRoutes, showSkipped, showTransfers, resetRouteScroll;
    private IReadOnlyList<GatheringEntry>? counted;
    private IReadOnlyList<GatheringAchievement>? countedAchievements;
    private GatheringAchievement[] minerTiers = [], botanistTiers = [];
    private bool achievementsKnown;
    private int miner, botanist, sharedCount, sharedTotal, minerTotal, botanistTotal, nextMiner, nextBotanist;
    private void CountJobs()
    {
        // The game can publish the achievement list without a new gathering registration.
        bool logChanged = !ReferenceEquals(counted, run.Entries);
        bool tiersChanged = !ReferenceEquals(countedAchievements, run.Achievements);
        if (!logChanged && !tiersChanged) return;
        if (logChanged)
        {
            counted = run.Entries;
            BuildFields();
            minerTotal = cells[0].Length;
            botanistTotal = cells[1].Length;
            sharedTotal = cells[2].Length;
            miner = cells[0].Count(e => e.Gathered);
            botanist = cells[1].Count(e => e.Gathered);
            sharedCount = cells[2].Count(e => e.Gathered);
        }
        if (tiersChanged)
        {
            countedAchievements = run.Achievements;
            minerTiers = countedAchievements.Where(t => t.Job == GatheringJob.Miner).OrderBy(t => t.Target).ToArray();
            botanistTiers = countedAchievements.Where(t => t.Job == GatheringJob.Botanist).OrderBy(t => t.Target).ToArray();
            achievementsKnown = countedAchievements.Any(t => t.Complete.HasValue);
        }
        static int Next(GatheringAchievement[] tiers, int count)
        {
            foreach (var t in tiers)
                if (t.Complete != true && t.Target > count) return t.Target;
            return 0;
        }
        nextMiner = Next(minerTiers, miner);
        nextBotanist = Next(botanistTiers, botanist);
    }

    private int Aim(Preferences p, GatheringJob job)
    {
        int target=job==GatheringJob.Miner?run.MinerTarget:run.BotanistTarget;
        if(run.Active && target>0)return target;
        if(p.Goal==GoalMode.Milestone && p.GoalJob==job && p.GoalTarget>0)return p.GoalTarget;
        return job==GatheringJob.Miner?nextMiner:nextBotanist;
    }

    private static void JobGlyph(Vector2 c,GatheringJob job,Vector4 color)
    {
        float s=U*.85f;
        Vector2 P(float x,float y)=>c+new Vector2(x-12,y-12)*s;
        uint ink=Col(color);
        if(job==GatheringJob.Miner)
        {
            DrawList.AddLine(P(4,21),P(16,9),ink,2.6f*s);
            DrawList.AddBezierCubic(P(7,4),P(14,2),P(22,10),P(20,17),ink,2*s);
            DrawList.AddTriangleFilled(P(7,4),P(18,6),P(20,17),ink);
        }
        else
        {
            DrawList.AddBezierCubic(P(4,21),P(6,15),P(11,11),P(15,9),ink,2*s);
            DrawList.AddBezierCubic(P(7,14),P(5,7),P(11,3),P(21,4),ink,2*s);
            DrawList.AddBezierCubic(P(21,4),P(21,13),P(16,19),P(9,16),ink,2*s);
        }
    }

    private void Overview(Preferences p)
    {
        CountJobs();
        var top=ImGui.GetCursorScreenPos();
        float width=ImGui.GetContentRegionAvail().X;
        var now=top+new Vector2(0,ProgressField(p,top,width));
        if(run.Active) CurrentStation(p,now,width);
        else GoalCards(p,now,width);
        var head=now+V(0,run.Active?143:89);
        if(run.ShowNotice)
        {
            ImGui.SetCursorScreenPos(head);
            ImGui.Dummy(new Vector2(width,20*U));
            var notice = TestResultText ?? run.Status;
            Label(head+V(0,3),notice,Warn,15,width);
            Tip(notice);
            head+=V(0,23);
        }
        int n=run.Plans.Count+run.Upcoming.Count;
        var current=DisplayRoute?.Node.BaseId;
        if(current.HasValue)n-=run.Plans.Count(r=>r.Node.BaseId==current)+run.Upcoming.Count(r=>r.Node.BaseId==current);
        Label(head+V(0,12),run.Active?"后续路线":"采集路线",Text);
        Label(head+V(84,14),$"{n} 站可选  ·  还需 {run.Remaining} 种",Dim,15);
        var edge=head+new Vector2(width,0);
        var routes=head+V(0,42);
        var laneHeight=TimeLane(routes,width);
        if(laneHeight==0)EndLabel(edge+V(-41,12),EtMinute<0?"ET  待同步":"ET  "+Clock(EtMinute),Text,16);
        routes.Y+=laneHeight;
        ImGui.SetCursorScreenPos(edge+V(-28,6));
        var refreshTip=!run.Active?"重新检查前置插件、笔记和路线":
            run.Current==null?"刷新笔记并重新规划路线":"刷新笔记，采完本站后按新路线继续";
        const int spinMs = 500;
        float left = Math.Max(0, refreshSpinUntil - Environment.TickCount64) / (float)spinMs;
        if (IconButton("##replan", FA.SyncAlt, refreshTip, rotation: -MathF.Tau * left * left))
        {
            refreshSpinUntil = Environment.TickCount64 + spinMs;
            run.Refresh();
        }
        ImGui.SetCursorScreenPos(routes);
        bool shown=ImGui.BeginChild("##stations",new Vector2(0,Math.Max(44*U,ImGui.GetContentRegionAvail().Y)),false,ImGuiWindowFlags.None);
        try
        {
            if (!shown)return;
            if(resetRouteScroll){ImGui.SetScrollY(0);resetRouteScroll=false;}
            if(run.Finished.Count>0) FoldRoutes(run.Finished,"已完成",ref showDoneRoutes,1);
            if(run.NeedsTransfer.Count>0)
            {
                string state=StartupStatus.Describe(run.Startup.Lifestream);
                FoldRoutes(run.NeedsTransfer,$"需中转 · Lifestream {state} · 暂跳过",ref showTransfers,3);
            }
            int order=0;
            foreach(var r in run.Plans.Concat(run.Upcoming))
                if (r.Node.BaseId!=current) Station(r,0,order++);
            if(order==0 && run.NeedsTransfer.Count==0)
            {
                ImGui.Spacing();
                ImGui.TextColored(Muted,run.Remaining==0?"已达到目标，可选择其他采集范围。":
                    run.WaitingForServerTime?"服务器时间同步后将自动重新规划路线。":
                    run.Active?"等待规划下一站。":run.RouteBlock ?? "没有可去的采集点。请检查等级、鉴别力、传承录和老主顾。");
            }
            if(run.Skipped.Count>0) FoldRoutes(run.Skipped,"已跳过",ref showSkipped,2);
        }
        finally { ImGui.EndChild(); }
    }

    private void FoldRoutes(IReadOnlyList<Route> routes, string name, ref bool open,int group)
    {
        if(group==3) ImGui.PushStyleColor(ImGuiCol.Text,Warn);
        if(ImGui.Selectable($"{(open?"−":"+")}   {name} {routes.Count} 站")) open=!open;
        if(group==3)
        {
            ImGui.PopStyleColor();
            Tip(run.Startup.TransferHint);
        }
        if(!open)return;
        for(int i=0;i<routes.Count;i++) Station(routes[i],group,i);
    }
    private int EtMinute => run.EtMinute;
    private static string Timings(Route r) => string.Join(" / ",r.Node.Windows.Select(w=>
        $"{Clock(w.StartMinute)}–{Clock(w.StartMinute+w.DurationMinutes)}"));
    private void Station(Route r, int group, int order)
    {
        FocusLaneStation(r,group);
        var id=r.Node.BaseId;
        var key=(id,group);
        bool open=expanded.Contains(key);
        float w=ImGui.GetContentRegionAvail().X;
        var at=ImGui.GetCursorScreenPos();
        var size=new Vector2(w,36*U);
        if(!open&&!ImGui.IsRectVisible(size)){ImGui.Dummy(size);return;}
        ImGui.PushID($"route{group}-{id}-{(group==1?order:0)}");
        try
        {
            if(ImGui.InvisibleButton("##row",size))
            {
                if(open)expanded.Remove(key);
                else expanded.Add(key);
                open=!open;
            }
            var next=order==0 && group==0;
            bool hot=ImGui.IsItemHovered();
            if(open||hot)DrawList.AddRectFilled(at,at+size,Col(Hover),5*U);
            var center=at+V(11,18);
            DrawList.AddLine(center-V(0,21),center-V(0,8),Col(Border));
            DrawList.AddLine(center+V(0,8),center+V(0,21),Col(Border));
            int opens=r.OpensFrom(EtMinute);
            if(group!=0 || opens>0)Glyph(center,group==1?FA.Check:group==2?FA.Ban:group==3?FA.ExclamationCircle:FA.Clock,Dim,12);
            else if(next)DrawList.AddRectFilled(center-V(4,4),center+V(4,4),Col(JobColor(r.Node.Job)));
            else DrawList.AddRect(center-V(4,4),center+V(4,4),Col(Dim));
            JobGlyph(at+V(37,18),r.Node.Job,JobColor(r.Node.Job));
            float placeWidth=(w-228*U)*.51f;
            string place=$"{r.Node.Territory} · {r.Node.Place}";
            Label(at+V(54,9),place,group==0?Text:Dim,16,placeWidth-10*U);
            var itemPos=at+V(54,7)+new Vector2(placeWidth,0);
            var item=r.Sublime?.Result??r.Anchor;
            ItemAt(itemPos,item,22*U);
            Label(itemPos+V(29,3),item.Name+(r.Targets.Length>1?" 等":""),Muted,15,w-placeWidth-280*U);
            var edge=at+new Vector2(w,0);
            bool timed=r.Node.Kind==NodeKind.Timed;
            int left=timed && opens==0 && run.ServerMilliseconds is long ms ? r.Countdown(ms,false).Seconds : 0;
            string when=group==3?"需中转":group==2?"已跳过":group==1?"已完成":!timed?"常驻":opens>0?
                $"{Clock(EtMinute+opens)} {(r.Deferred?"再去":"开放")}":EtMinute<0?"待同步":$"余约 {left/60:00}:{left%60:00}";
            Label(edge+V(-185,10),when,timed && group==0 && opens==0?Text:Dim,14,98*U);
            if(r.Targets.Length>6) EndLabel(edge+V(-31,10),"×"+r.Targets.Length,Muted,15);
            else for(int i=0;i<r.Targets.Length;i++)
            {
                var spot=edge+V(-28-9*(r.Targets.Length-i),15);
                if(group==1 || r.Targets[i].Gathered)DrawList.AddRectFilled(spot,spot+V(6,6),Col(JobColor(r.Node.Job)));
                else DrawList.AddRect(spot,spot+V(6,6),Col(Dim));
            }
            Glyph(edge+V(-13,18),open?FA.ChevronDown:FA.ChevronRight,Dim,12);
            if(hot && !open)Tip(place+"  ·  "+JobName(r.Node.Job)+(timed?"\nET "+Timings(r):"")+"\n"+string.Join("、",r.Targets.Select(e=>e.Name)));
            if(ImGui.BeginPopupContextItem("##station-menu",ImGuiPopupFlags.MouseButtonRight))
            {
                try
                {
                    ImGui.TextColored(Muted,place);
                    ImGui.Separator();
                    if(group==0 && opens==0 && ImGui.MenuItem("移到下一站"))run.Prioritize(id);
                    if(group==0 && opens==0 && !run.Active)
                    {
                        if(ImGui.MenuItem("单点测试并舍弃",false,StartIssue(id)==null))RequestStart(r, discardTestYield:true);
                        Tip(StartIssue(id)??TestTip);
                        if(ImGui.MenuItem("单点测试（清理仅预览）",false,StartIssue(id)==null))RequestStart(r);
                        if(StartIssue(id) is { } reason)Tip(reason);
                    }
                    if(r.Node.MapPosition!=null && ImGui.MenuItem("在地图上标记"))OpenMap(r.Node);
                    if(group==0 && ImGui.MenuItem("跳过此站"))run.Skip(id);
                    if(group==2 && ImGui.MenuItem("恢复到路线"))run.Restore(id);
                }
                finally { ImGui.EndPopup(); }
            }
            if(!open)return;
            foreach(var entry in r.Targets)
            {
                ImGui.Indent(49*U);
                ItemIcon(entry,23*U); ImGui.SameLine();
                ImGui.TextUnformatted(entry.Name); ImGui.SameLine();
                string type=entry.Sublime?"升华":entry.Collectable?"收藏品":entry.Hidden?"隐藏":"普通";
                ImGui.TextColored(Dim,$"Lv. {entry.Level}  ·  {type}"+(r.IsExtra(entry)?"  ·  共享 · 顺路采集":"")+
                    (entry.RequiredPerception>0?$"  ·  鉴别力 {entry.RequiredPerception}":""));
                ImGui.Unindent(49*U);
            }
            ImGui.Indent(49*U);
            if (r.Node.MapPosition is { } map)
            {
                if(Button($"地图  {map.X:0.0}, {map.Y:0.0}"))OpenMap(r.Node);
                ImGui.SameLine();
            }
            if(group==0 && !run.Active && opens==0)
            {
                ImGui.BeginDisabled(StartIssue(id)!=null);
                try { if(Button("单点测试并舍弃"))RequestStart(r, discardTestYield:true); }
                finally { ImGui.EndDisabled(); }
                Tip(StartIssue(id)??TestTip);
                ImGui.SameLine();
            }
            if(group==0 && Button("跳过此站"))run.Skip(id);
            if(group==2 && Button("恢复到路线"))run.Restore(id);
            if(group==3)ImGui.TextColored(Warn,"手动进入龙堡内陆低地后可采");
            if(group==1)ImGui.Dummy(V(1,1));
            if(timed)ImGui.TextColored(Dim,"ET  "+Timings(r));
            if(group==0 && r.Trip is { } trip)
            {
                ImGui.PushStyleColor(ImGuiCol.Text,r.Deferred?Warn:Dim);
                ImGui.TextWrapped($"预计赶路 {trip.Travel} 秒 · 采集预留 {trip.Gathering} 秒"+
                    (r.Deferred?" · 赶不上本轮，等下一轮":""));
                ImGui.PopStyleColor();
            }
            ImGui.Unindent(49*U);
            ImGui.Separator();
        }
        finally { ImGui.PopID(); }
    }
}
