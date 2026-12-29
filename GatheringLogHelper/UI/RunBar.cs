using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Core;
using GatheringLogHelper.Services;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private string GoalTitle(Preferences p) => p.Goal switch
    {
        GoalMode.Milestone => $"{JobName(p.GoalJob)} · {Aim(p,p.GoalJob)} 种",
        GoalMode.Filtered => p.Target>0 ? $"按条件采集 · 达到 {p.Target} 种" : "按条件采集",
        GoalMode.All => "全部缺失",
        GoalMode.Custom => $"自选清单 · {p.Custom.Count} 种",
        _ => "两职业下一成就"
    };

    private void SetGoal(Preferences p, GoalMode goal, GatheringJob job=GatheringJob.Miner, int target=0, bool draft=false)
    {
        if (run.Active) return;
        p.Goal=goal;
        p.GoalJob=job;
        p.GoalTarget=target;
        if(!draft) GoalChanged();
    }

    private void GoalChanged()
    {
        resetRouteScroll=true;
        expanded.Clear();
        Changed();
    }

    private bool chooseFilter;
    private int customMask;
    private int customCount=-1;
    private IReadOnlyList<GatheringEntry>? maskEntries;
    private HashSet<uint>? maskCustom;
    private float GoalSquares(Vector2 right,int mask)
    {
        int used=0;
        for(int i=2;i>=0;i--)
        {
            if((mask&(1<<i))==0)continue;
            var point=right-V(used+7,3.5f);
            DrawList.AddRectFilled(point,point+V(7,7),Col(FieldColor(i)));
            used+=10;
        }
        return used*U;
    }
    private void CacheCustomMask(Preferences p)
    {
        if(ReferenceEquals(maskEntries,run.Entries) && ReferenceEquals(maskCustom,p.Custom) &&
            customCount==p.Custom.Count)return;
        maskEntries=run.Entries;
        maskCustom=p.Custom;
        customCount=p.Custom.Count;
        customMask=0;
        if(customCount==0)return;
        foreach(var e in run.Entries)
        {
            if(!p.Custom.Contains(e.ItemId))continue;
            customMask|=e.Shared?4:e.Job==GatheringJob.Miner?1:2;
            if(customMask==7)break;
        }
    }
    private void GoalCards(Preferences p,Vector2 at,float width)
    {
        float slot=(width-48*U)/4;
        DrawList.AddRectFilled(at,at+new Vector2(width,84*U),Col(Card));
        void Choice(int i,string title,string detail,bool selected,Action click)
        {
            var pos=at+V(12+8*i,12)+new Vector2(slot*i,0);
            var size=new Vector2(slot,60*U);
            ImGui.SetCursorScreenPos(pos);
            if(ImGui.InvisibleButton("##goal"+i,size))click();
            if(selected || ImGui.IsItemHovered())
                DrawList.AddRectFilled(pos,pos+size,Col(selected?Rgb(0x323a35):Hover),4*U);
            int mask=i switch {0=>3,1=>1,2=>2,_ when p.Goal==GoalMode.Filtered=>p.Job==1?1:p.Job==2?2:7,
                _ when p.Custom.Count>0 && p.Goal!=GoalMode.All=>customMask,_=>7};
            var offset=GoalSquares(pos+new Vector2(slot-10*U,18*U),mask);
            Label(pos+V(10,10),title,selected?Text:Muted,slot<175*U?14:16,slot-23*U-offset);
            Label(pos+V(10,34),detail,Muted,14,slot-18*U);
            Tip(title+"  ·  "+detail);
        }
        static string Left(int left)=>left<=0?"已达成":$"还差 {left} 种";
        Choice(0,"两职业下一成就",Left(Math.Max(0,nextMiner-miner)+Math.Max(0,nextBotanist-botanist)),
            p.Goal==GoalMode.BothNext,()=>SetGoal(p,GoalMode.BothNext));
        void JobChoice(int i,GatheringJob job,int current)
        {
            int aim=Aim(p,job);
            Choice(i,JobName(job)+(aim>0?$" {aim} 种":""),Left(aim-current),
                p.Goal==GoalMode.Milestone && p.GoalJob==job,()=>
                {
                    if(aim>current) SetGoal(p,GoalMode.Milestone,job,aim);
                    else page=2;
                });
        }
        JobChoice(1,GatheringJob.Miner,miner);
        JobChoice(2,GatheringJob.Botanist,botanist);
        if(p.Goal==GoalMode.Filtered)
            Choice(3,"按条件采集",$"还需 {run.Remaining} 种",true,()=>chooseFilter=true);
        else if(p.Goal==GoalMode.Custom || p.Custom.Count>0 && p.Goal!=GoalMode.All)
            Choice(3,"自选清单",$"共 {p.Custom.Count} 种",p.Goal==GoalMode.Custom,()=>SetGoal(p,GoalMode.Custom));
        else
            Choice(3,"全部缺失",$"缺失 {run.Entries.Count-miner-botanist-sharedCount} 种",p.Goal==GoalMode.All,()=>SetGoal(p,GoalMode.All));
    }

    private void GoalMenu(Preferences p)
    {
        if(!ImGui.BeginPopup("##goal-menu"))return;
        try
        {
            ImGui.TextColored(Muted,"采集目标");
            ImGui.Separator();
            GoalChoices(p, draft: false);
        }
        finally { ImGui.EndPopup(); }
    }

    private void GoalChoices(Preferences p, bool draft)
    {
        void Choice(string label, GoalMode mode, GatheringJob job=GatheringJob.Miner, int target=0)
        {
            bool selected=p.Goal==mode && (mode!=GoalMode.Milestone || p.GoalJob==job && Aim(p,job)==target);
            bool enabled=mode!=GoalMode.Custom || p.Custom.Count>0;
            if(ImGui.MenuItem(label,selected,enabled)) SetGoal(p,mode,job,target,draft);
            if(!enabled) Tip("在「笔记」中将素材加入自选清单后即可选择。");
        }
        Choice("两职业下一成就",GoalMode.BothNext);
        if(nextMiner>0)Choice($"采矿工 {nextMiner} 种",GoalMode.Milestone,GatheringJob.Miner,nextMiner);
        if(nextBotanist>0)Choice($"园艺工 {nextBotanist} 种",GoalMode.Milestone,GatheringJob.Botanist,nextBotanist);
        Choice("全部缺失",GoalMode.All);
        Choice($"自选清单 · {p.Custom.Count} 种",GoalMode.Custom);
        ImGui.Separator();
        ImGui.TextColored(Muted,p.Goal==GoalMode.Filtered?"按条件采集 · 当前目标":"按条件采集");
        bool dirty=Select("职业",ref p.Job,["采矿 + 园艺","采矿工","园艺工"],170*U);
        dirty|=Select("版本",ref p.Expansion,["全部版本","2.0 重生之境","3.0 苍穹之禁城","4.0 红莲之狂潮","5.0 暗影之逆焰","6.0 晓月之终途","7.0 金曦之遗辉"],170*U);
        dirty|=Select("采集点",ref p.Kind,["所有采集点","常驻点","限时点"],170*U);
        dirty|=Select("范围",ref p.Scope,["全部物品","普通素材","隐藏素材","收藏品","仅升华"],170*U);
        dirty|=ImGui.Checkbox("仅职业专属",ref p.Exclusive);
        Tip("勾选后不采共享素材。未勾选时只在同一采集点顺路采集共享素材。");
        ImGui.SetNextItemWidth(106*U);
        dirty|=ImGui.InputInt("累计目标（0 为全部）",ref p.Target);
        p.Target=Math.Clamp(p.Target,0,9999);
        if(Button("应用条件",true,245*U))
        {
            SetGoal(p,GoalMode.Filtered,draft:draft);
            ImGui.CloseCurrentPopup();
        }
        else if(dirty && !draft) GoalChanged();
    }

    private string RunTime => $"{(int)run.Elapsed.TotalHours:00}:{run.Elapsed.Minutes:00}:{run.Elapsed.Seconds:00}";
    private float RunFraction => (float)run.GoalAdded/Math.Max(1,run.Remaining+run.GoalAdded);
    private void Controls(Vector2 right, bool small)
    {
        if(!run.Active)
        {
            var block=StartBlock;
            ImGui.BeginDisabled(block!=null);
            try
            {
                if(small)
                {
                    ImGui.SetCursorScreenPos(right-V(29,14));
                    if(IconButton("##go",block==null?FA.Play:FA.Lock,block??"开始采集",28,block==null?Accent:Dim))RequestStart();
                    return;
                }
                var at=right-V(131,18);
                var size=V(131,36);
                ImGui.SetCursorScreenPos(at);
                if(ImGui.InvisibleButton("##start",size))RequestStart();
                if(block==null)PaintPrimary(at,size,ImGui.IsItemHovered());
                else DrawList.AddRectFilled(at,at+size,Col(Hover),4*U);
                Glyph(at+V(25,18),block==null?FA.Play:FA.Lock,block==null?Panel:Muted,14);
                Label(at+V(42,9),"开始采集",block==null?Panel:Muted,17);
                Tip(block??"按当前目标开始采集");
            }
            finally { ImGui.EndDisabled(); }
            return;
        }
        bool Control(string id,FA icon,string name,int offset,Vector4 color)
        {
            var size=small?V(28,28):V(87,35);
            var at=right-new Vector2((size.X+6*U)*offset+size.X,size.Y/2);
            ImGui.SetCursorScreenPos(at);
            if(small)return IconButton(id,icon,name,28,color);
            bool click=ImGui.InvisibleButton(id,size);
            DrawList.AddRectFilled(at,at+size,Col(ImGui.IsItemHovered()?Border:offset==1?Tint:Hover),6*U);
            Glyph(at+V(19,17),icon,color,14);
            Label(at+V(35,9),name,color,16);
            return click;
        }
        ImGui.BeginDisabled(run.PauseRequested);
        try
        {
            if(Control("##pause",run.Paused?FA.Play:FA.Pause,run.Paused?"继续":run.PauseRequested?"等待":"暂停",1,Accent))
            {
                if(run.Paused)ResumeRequested=true;
                else PauseRequested=true;
            }
        }
        finally {ImGui.EndDisabled();}
        if(Control("##stop",FA.Stop,"停止",0,Text))StopRequested=true;
    }

    private void Dock(Preferences p,Vector2 pos,float width)
    {
        CountJobs();
        var right=pos+new Vector2(width,0);
        DrawList.AddRectFilled(pos,right+V(0,59),Col(Panel));
        DrawList.AddLine(pos,right,Col(Border));
        if(run.Active)Rule(pos,width*RunFraction,2*U);
        var status=Activity();
        var root=pos+V(16,12);
        if(run.Active && page!=0) Glyph(root+V(17,17),status.Icon,Accent);
        else
        {
            int mask=p.Goal switch
            {
                GoalMode.BothNext=>3, GoalMode.Milestone=>p.GoalJob==GatheringJob.Miner?1:2,
                GoalMode.Filtered=>p.Job==1?1:p.Job==2?2:7, GoalMode.Custom=>customMask,_=>7
            };
            GoalSquares(root+V(30,17),mask);
        }
        var label=root+V(46,-2);
        string title=GoalTitle(p);
        string detail=$"{run.Plans.Count} 站可采  ·  {run.Upcoming.Count} 站待开放  ·  {run.Remaining} 种";
        if(!run.Active)
        {
            ImGui.SetCursorScreenPos(pos+V(12,6));
            if(ImGui.InvisibleButton("##change-goal",V(303,46)) || chooseFilter){ chooseFilter=false; ImGui.OpenPopup("##goal-menu"); }
            Tip(StartBlock??"更改采集目标或按条件筛选");
            Glyph(label+new Vector2(Measure(title)+15*U,9*U),FA.ChevronDown,Dim,11);
            GoalMenu(p);
        }
        else
        {
            if(page!=0) title=CurrentTitle(p);
            detail=run.OneNode ? run.Mode==DiscardMode.Full ? "单点测试 · 舍弃本次所得" : "单点测试 · 清理仅预览" : status.Name;
            var progress=p.Goal is GoalMode.BothNext or GoalMode.Milestone?"专属":"新增";
            EndLabel(right-V(218,-10),$"{progress}  {run.GoalAdded} / {run.Remaining+run.GoalAdded}",Text,16);
            EndLabel(right-V(218,-32),RunTime,Dim,14);
        }
        var effective=run.Active?run.Mode:mode;
        bool showMode=!run.OneNode && effective is (DiscardMode.Safe or DiscardMode.Full);
        float max=width-(run.Active?405:showMode?426:348)*U;
        Label(label,title,Text,17,max);
        var blocked=run.Active?run.RepairNotice:StartBlock;
        Label(label+V(0,22),blocked??detail,blocked!=null?Warn:Muted,14,max);
        if(showMode)
        {
            var end=right-V(run.Active?350:282,-22);
            if(width>=805*U || !run.Active) EndLabel(end,effective==DiscardMode.Full?"完整舍弃":"谨慎舍弃",Warn,15);
        }
        if(!run.Active) CleanupButton(right+V(-267,11));
        Controls(right+V(-16,29),false);
    }

    private (string Name, FA Icon) Activity(bool compact=false)
    {
        if(run.Equipping!=null)return (compact?"切换套装":"正在切换套装",FA.SyncAlt);
        if(run.Paused)return ("已暂停",FA.Pause);
        if(run.SkipRequested)return (compact?"跳过本站":"正在跳过本站",FA.StepForward);
        if(run.WaitingForBags)return (compact?"等待背包":"正在等待背包操作完成",FA.BoxOpen);
        if(run.PauseRequested)return (compact?"等待暂停":"正在等待当前步骤完成后暂停",FA.Pause);
        if(run.ReturningHome)return (compact?"返回原服":"正在返回原服",FA.Route);
        if(run.WaitingForServerTime)return (compact?"等待同步":"等待服务器时间同步",FA.Clock);
        if(run.Waiting && run.Upcoming.Count>0)return (compact?"等待开放":"等待限时点开放",FA.Clock);
        if(run.Waiting)return (compact?"等待重试":"正在等待重试",FA.Clock);
        if(run.State==Phase.AtNode)
        {
            if(run.Node?.Closing!=null)return (compact?"核对时限":"正在确认限时采集点是否结束",FA.Clock);
            if(run.Node?.Pending?.Action.Step==Step.Leave)return (compact?"正在离开":"正在离开采集点",FA.SignOutAlt);
            if(run.Node?.Targets.GetValueOrDefault(run.ActionItemId)?.Hidden==true || run.Node?.Pending?.Action.Step==Step.Reveal)
                return (compact?"隐藏采集":"正在采集隐藏素材",FA.Eye);
            if(run.LiveFrame is { Masterpiece: >0 } f)
            {
                if(run.Current?.Sublime?.Source.ItemId==f.Masterpiece && f.Value==f.MaxValue && f.MaxValue==1000)
                    return (compact?"尝试升华":"正在尝试升华",FA.Gem);
                if(f.Value>0 && run.Node?.Pending?.Action.Step==Step.Collect)
                    return (compact?"正在收取":"正在采集收藏品",FA.Star);
                return (compact?"正在提纯":"正在提纯收藏品",FA.Star);
            }
            return ("正在采集",FA.Hammer);
        }
        return run.State switch
        {
            Phase.Planning=>(compact?"规划路线":"正在规划路线",FA.Map),
            Phase.Navigating when run.Transiting=>("正在传送",FA.Route),
            Phase.Navigating when run.Distance!=null=>("正在移动",FA.Route),
            Phase.Navigating=>(compact?"正在赶路":"正在前往采集点",FA.Route),
            Phase.Settling=>(compact?"核对背包":"正在核对背包",FA.CheckCircle),
            Phase.Cleanup=>(compact?"清理背包":"正在清理背包",FA.BoxOpen),
            Phase.Repairing=>(compact?"修理装备":"正在修理装备",FA.Wrench),
            _ => (run.LastResult.Length==0?"待机":"已停止",FA.FlagCheckered)
        };
    }
    private Route? DisplayRoute => run.DisplayRoute;

    private void SkipStationButton(Vector2 at, Route route)
    {
        bool enabled = run.CanSkipStation && !run.SkipRequested;
        string tip = enabled ? $"跳过该点 · {route.Node.Place}\n可在概览的「已跳过」中恢复。"
            : run.SkipRequested ? "正在等待跳过本站"
            : run.OneNode ? "单点测试时不能跳过"
            : "仅在前往采集点或等待开放时可跳过，开始采集后不可跳过。";
        ImGui.SetCursorScreenPos(at);
        ImGui.BeginDisabled(!enabled);
        if (IconButton($"##skip-current-{route.Node.BaseId}", FA.StepForward, tip, 28, enabled ? Text : Dim))
            run.RequestSkip(route);
        ImGui.EndDisabled();
    }

    private (string Text, Vector4 Color) StationTime(Route route)
    {
        if (route.Node.Kind == NodeKind.Regular) return ("常驻", Muted);
        if (run.ServerMilliseconds is not long serverTime) return ("待同步", Dim);
        var (opening, seconds) = route.Countdown(serverTime, run.Waiting);
        if (seconds == 0) return ("已结束", Bad);
        return ($"{(opening ? "待" : "余")} {seconds / 60:00}:{seconds % 60:00}",
            opening ? Rgb(0x88c4ef) : seconds <= 30 ? Bad : Warn);
    }
    private GatheringEntry? DisplayItem
    {
        get
        {
            if (run.State!=Phase.AtNode||run.Current==null)return null;
            var id=run.ActionItemId>0?run.ActionItemId:run.LiveFrame?.Masterpiece??0;
            return run.Node?.Targets.GetValueOrDefault(id) ?? run.Current.Anchor;
        }
    }
    private string CurrentTitle(Preferences p) => DisplayItem?.Name ?? DisplayRoute?.Node.Place ?? GoalTitle(p);
    private void CurrentStation(Preferences p,Vector2 pos,float width)
    {
        var route=DisplayRoute;
        var item=DisplayItem;
        var status=Activity();
        var edge=pos+new Vector2(width,0);
        DrawList.AddRectFilled(pos,edge+V(0,138),Col(Vector4.Lerp(Bg,Accent,.105f)),4*U);
        DrawList.AddRect(pos,edge+V(0,138),Col(Border),8*U);
        var badge=pos+V(15,26);
        if(item!=null)ItemAt(badge,item,49*U);
        else
        {
            DrawList.AddRectFilled(badge,badge+V(49,49),Col(Tint),8*U);
            Glyph(badge+V(24,24),status.Icon,Accent,21);
        }
        var text=pos+V(78,13);
        float space=width-344*U;
        var attempts=run.Node?.Planner.RollCount??0;
        string attempt=attempts>0 && !run.PauseRequested && run.Node?.Closing==null ? $"  ·  第 {attempts} 次尝试" : "";
        Label(text,status.Name+attempt,run.Paused||run.PauseRequested?Warn:Accent,15,space);
        Label(text+V(0,22),CurrentTitle(p),Text,22,space-(route!=null?34*U:0));
        if(route!=null)
        {
            SkipStationButton(text+new Vector2(space-28*U,19*U),route);
            JobGlyph(text+V(8,62),route.Node.Job,JobColor(route.Node.Job));
            Label(text+V(23,54),route.Node.Territory+(item==null?"":" · "+route.Node.Place),Muted,15,space-23*U);
        }
        else Label(text+V(0,53),$"待登记 {run.Remaining} 种",Muted,15,space);
        var meter=edge+V(-243,11);
        float w=225*U;
        if(run.Waiting && route!=null)
        {
            var time=StationTime(route);
            EndLabel(edge+V(-19,20),time.Text,time.Color,26);
            int et=run.EtMinute;
            if(et>=0)EndLabel(edge+V(-19,58),$"ET {Clock(et+route.OpensFrom(et))} 开放",Muted,15);
        }
        else if(run.State==Phase.Navigating && !run.Transiting && run.Distance is { } distance)
        {
            EndLabel(edge+V(-19,20),$"{distance:0} 米",Text,26);
            EndLabel(edge+V(-19,58),"距离采集点",Muted,15);
        }
        else
        {
            void Meter(string title,int value,int cap,float offset,bool gray)
            {
                var point=meter+V(0,offset);
                Label(point,title,Muted,14);
                EndLabel(point+new Vector2(w,0),$"{value} / {cap}",Text,15);
                Gauge(point+V(0,19),(float)value/Math.Max(1,cap),w,5*U,gray);
            }
            var f=run.LiveFrame;
            bool rating=f is {Masterpiece:>0,MaxValue:>0};
            if(rating)Meter("收藏价值",f!.Value,f.MaxValue,0,false);
            if(run.MaxGp>0)Meter("GP",run.Gp,run.MaxGp,rating?31:f!=null?14:26,true);
            if(f is { Max: >0 and <=20 })
            {
                var at=meter+V(0,rating?63:51);
                Label(at,"耐久",Muted,14);
                float stride=Math.Min(19*U,142*U/f.Max);
                for(int i=0;i<f.Max;i++)
                {
                    var pip=at+new Vector2(w-(f.Max-i)*stride,4*U);
                    DrawList.AddRectFilled(pip,pip+new Vector2(stride-2*U,8*U),Col(i<f.Integrity?Text:Border),2*U);
                }
            }
        }
        DrawList.AddLine(pos+V(0,99),edge+V(0,99),Col(Border));
        float used=14*U;
        if(route!=null)
        {
            foreach(var entry in route.Targets.Take(6).Reverse())
            {
                used+=29*U;
                var spot=edge+new Vector2(-used,107*U);
                ItemAt(spot,entry,22*U);
                bool got=run.Node?.Done.Contains(entry.ItemId)==true;
                if(got)Glyph(spot+V(19,18),FA.Check,Text,13);
                else if(item?.ItemId==entry.ItemId)DrawList.AddRect(spot-V(2,2),spot+V(24,24),Col(Accent),4*U);
                ImGui.SetCursorScreenPos(spot);
                ImGui.Dummy(V(22,22));
                Tip(entry.Name+(got?" · 已登记":""));
            }
        }
        string detail=run.ActionText.Length>0?"当前操作   "+run.ActionText:run.Status;
        float detailWidth=width-used-32*U;
        var detailAt=pos+V(16,111);
        Label(detailAt,detail,Muted,15,detailWidth);
        ImGui.SetCursorScreenPos(detailAt);
        ImGui.Dummy(new Vector2(detailWidth,18*U));
        Tip(detail);
    }

    private void MiniSummary(Vector2 at, float width, string status, string value, bool warning)
    {
        var end=at+V(width-12,36);
        string progress=$"{Total} / {run.Entries.Count}";
        string percent=TotalPercent;
        EndLabel(end,percent,Text);
        end.X-=Measure(percent)+10*U;
        EndLabel(end,progress,Muted);
        end.X-=Measure(progress)+12*U;
        if(warning && run.Active)
        {
            Glyph(end+V(-8,8),FA.ExclamationTriangle,Warn,14);
            end.X-=24*U;
        }
        var left=at+V(12,36);
        Label(left,status,run.Paused||run.PauseRequested?Warn:Muted,17,end.X-left.X);
        left.X+=Measure(status)+9*U;
        if(run.Active || !warning) Label(left,value,Accent,17,end.X-left.X);
    }

    private void Mini(Preferences p)
    {
        CountJobs();
        bool compact=p.OneLine;
        const float width=354;
        var size=V(width,compact?65:110);
        ImGui.SetNextWindowSize(size);
        ImGui.SetNextWindowBgAlpha(p.MiniOpacity / 100f);
        bool show=ImGui.Begin("GLH###GLHMini",ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if(!show)return;
            CrystalWarning();
            var at=ImGui.GetWindowPos();
            if(ImGui.IsWindowAppearing())
            {
                // Both styles share a saved position, possibly against a viewport edge.
                var viewport=ImGui.GetWindowViewport();
                if(!viewport.IsNull)
                {
                    var min=viewport.WorkPos;
                    var pos=Vector2.Clamp(at,min,Vector2.Max(min,min+viewport.WorkSize-size));
                    if(pos!=at)ImGui.SetWindowPos(at=pos);
                }
            }
            var status=Activity(compact);
            float y=compact?18:31;
            var route=DisplayRoute;
            float right=width-(route==null?119:148);
            Drag(at,V(right+3,compact?33:74),"##move");
            if(DisplayItem is { } entry) ItemAt(at+V(10,compact?7:12),entry,(compact?22:37)*U);
            else Glyph(at+V(compact?21:29,y),status.Icon,Accent,compact?17:22);
            bool rating=run.LiveFrame is {Masterpiece:>0};
            string value=rating?run.LiveFrame!.Value.ToString():
                run.Active?$"+{run.Added}":$"还需 {run.Remaining} 种";
            var blocked=run.Active?run.RepairNotice:TestResultText??StartBlock;
            string title=CurrentTitle(p);
            var (tag, ink)=route!=null?StationTime(route):("",Dim);
            float labelX=compact?40:57;
            float tagRight=right-(route?.Node.Kind==NodeKind.Regular?16:0);
            float titleWidth=(tagRight-labelX)*U-(tag.Length>0?Measure(tag)+8*U:0);
            bool locked=compact && !run.Active && blocked!=null;
            Label(at+V(labelX,10),locked?blocked!:title,locked?Warn:Text,17,titleWidth);
            EndLabel(at+V(tagRight,10),tag,ink);
            if(compact)
            {
                void Details()
                {
                    if(!ImGui.IsItemHovered())return;
                    string detail=rating?"收藏价值 "+value:run.Active?$"本次新增 {run.Added} 种":value;
                    Tip(title+(route==null?"":" · "+tag)+$"\n{Activity().Name} · {detail}\n总进度   {Total} / {run.Entries.Count}   {TotalPercent}"+
                        (blocked==null?"":"\n"+blocked));
                }
                Details();
                Drag(at+V(0,33),V(width,29),"##move-summary");
                Details();
                MiniSummary(at,width,status.Name,value,blocked!=null);
                TotalLine(at+V(0,62),size.X);
            }
            else
            {
                var detail=blocked??(run.Waiting?status.Name:status.Name+" · "+(rating?"收藏价值 ":"")+value);
                if(ImGui.IsItemHovered())Tip(route==null?detail:$"{title} · {tag}\n{detail}");
                Label(at+V(57,33),detail,blocked!=null?Warn:Muted,14,(right-57)*U);
                Label(at+V(12,57),$"总进度   {Total} / {run.Entries.Count}",Muted,14);
                EndLabel(at+V(342,57),TotalPercent,Text,14);
                ProgressField(p,at+V(12,78),330*U,true);
            }
            if(route!=null)SkipStationButton(at+V(width-142,y-14),route);
            Controls(at+V(width-46,y),true);
            ImGui.SetCursorScreenPos(at+V(width-39,y-14));
            if(IconButton("##expand",FA.ExpandAlt,"展开主窗口"))Open();
        }
        finally { ImGui.End(); }
    }
}
