using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Services;
using GatheringLogHelper.Core;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private readonly GatheringEntry[][] cells = [[],[],[]];
    private readonly int[][] eras = [[],[],[]];
    private readonly bool[][] tomeBlocked = [[],[],[]];
    private readonly HashSet<uint> onRoute = [];
    private IReadOnlyList<Route>? cellPlans, cellUpcoming;
    private Route? cellCurrent;
    private int Total => miner+botanist+sharedCount;
    private string TotalPercent => run.Entries.Count == 0 ? "—" : $"{100f*Total/run.Entries.Count:0.0}%";
    private Vector4 FieldColor(int index) => index switch {0=>LeftColor,1=>RightColor,_=>Rgb(0x9db0b8)};
    private int FieldCount(int index) => index switch {0=>miner,1=>botanist,_=>sharedCount};
    private static int Era(GatheringEntry e) => e.Nodes.Count==0 ? 0 : e.Nodes.Min(n=>n.Expansion);
    internal static bool NeedsTomeShade(GatheringEntry e) =>
        !e.Gathered && e.Nodes.Count > 0 && e.Nodes.All(n => !n.FolkloreUnlocked);

    internal static string CellTomeTip(GatheringEntry e)
    {
        if (!e.Gathered && !e.DeliveryReady && e.Delivery is { } client)
            return $"\n{e.DeliveryReason} · {client.Name}" + (client.QuestName.Length > 0 ? $"\n任务「{client.QuestName}」" : "");
        if (!NeedsTomeShade(e)) return "";
        var books = e.Nodes.Select(TomeText).Distinct();
        var reason = e.Nodes.Any(n => n.FolkloreStatus == FolkloreState.Unknown)
            ? "传承录状态未确认的采集点暂不安排，请刷新笔记。"
            : "解锁对应职业的传承录后即可纳入路线。";
        return "\n" + string.Join("\n", books) + "\n" + reason;
    }

    private void BuildFields()
    {
        for(int i=0;i<3;i++)
        {
            cells[i]=run.Entries.Where(e=>(e.Shared?2:e.Job==GatheringJob.Miner?0:1)==i)
                .OrderBy(Era).ThenBy(e=>e.Level).ThenBy(e=>e.ItemId).ToArray();
            eras[i]=cells[i].Select(e=>Math.Clamp(Era(e),0,5)).ToArray();
            tomeBlocked[i]=cells[i].Select(e => NeedsTomeShade(e) || !e.Gathered && !e.DeliveryReady).ToArray();
        }
    }

    private void UpdateRouteItems()
    {
        if(ReferenceEquals(cellPlans,run.Plans) && ReferenceEquals(cellUpcoming,run.Upcoming)
            && ReferenceEquals(cellCurrent,run.Current)) return;
        cellPlans=run.Plans;
        cellUpcoming=run.Upcoming;
        cellCurrent=run.Current;
        onRoute.Clear();
        void Add(Route r)
        {
            foreach(var e in r.Targets)onRoute.Add(e.ItemId);
        }
        foreach(var r in cellPlans) Add(r);
        foreach(var r in cellUpcoming) Add(r);
        if(cellCurrent!=null) Add(cellCurrent);
    }

    private void TotalLine(Vector2 at,float width)
    {
        float scale=width/Math.Max(1,run.Entries.Count);
        for(int i=0;i<3;i++)
        {
            float w=scale*cells[i].Length;
            if(w<=0)continue;
            DrawList.AddRectFilled(at,at+new Vector2(w,3*U),Col(Border));
            DrawList.AddRectFilled(at,at+new Vector2(scale*FieldCount(i),3*U),Col(FieldColor(i)));
            at.X+=w;
        }
    }

    // One hit region per profession. Item IDs stay in the same cell when the character gains a registration.
    private float ProgressField(Preferences p, Vector2 top, float width, bool tiny=false)
    {
        UpdateRouteItems();
        if(run.Entries.Count==0)
        {
            if(!tiny)Label(top,"正在读取采集笔记…",Muted);
            return tiny?0:38*U;
        }
        bool slim=!tiny && ImGui.GetContentRegionAvail().Y<460*U;
        int rows=tiny?8:slim?5:width>=760*U?7:9;
        int Cols(int i)=>(cells[i].Length+rows-1)/rows;
        float gap=(tiny?5:18)*U;
        float pitch=Math.Min((tiny?4:10)*U,(width-2*gap)/Math.Max(1,Cols(0)+Cols(1)+Cols(2)));
        float block=Math.Max(1,pitch-(tiny?.7f:1)*U);
        gap=Math.Max(gap,(width-pitch*(Cols(0)+Cols(1)+Cols(2)))/2);
        float left=top.X;
        Span<uint> doneColors=stackalloc uint[6];
        for(int i=0;i<3;i++)
        {
            var entries=cells[i];
            var color=FieldColor(i);
            var origin=new Vector2(left,top.Y);
            float w=pitch*Cols(i);
            left+=w+gap;
            if(w<=0)continue;
            if(slim)
            {
                string shortName=i==0?"采矿工":i==1?"园艺工":"共享";
                string total=$"{FieldCount(i)} / {entries.Length}";
                if(i!=2)Label(origin,shortName,color,15);
                EndLabel(origin+new Vector2(w,0),total,i==2?color:Text,15);
                ImGui.SetCursorScreenPos(origin);
                if(ImGui.InvisibleButton("##shortJob"+i,new Vector2(w,20*U)))
                {
                    if(i==2){book=new(){Job=3,Status=2};page=1;}
                    else page=2;
                }
                Tip(shortName+" · "+total);
                origin.Y+=22*U;
            }
            else if(!tiny)
            {
                int n=FieldCount(i);
                var job=i==0?GatheringJob.Miner:GatheringJob.Botanist;
                var end=origin+new Vector2(w,0);
                if(i==2)Glyph(origin+V(9,9),FA.Link,color,13);
                else JobGlyph(origin+V(9,9),job,color);
                Label(origin+V(23,1),i==2?"共享":JobName(job),Text,15);
                if(i!=2)
                {
                    EndLabel(end+V(0,2),$"{100f*n/entries.Length:0.0}%  ·  剩余 {entries.Length-n} 种",Muted,14);
                    int target=Aim(p,job);
                    if(target>n)
                    {
                        string diff=$"{target-n}";
                        EndLabel(end+V(0,29),diff,color,20);
                        EndLabel(end+new Vector2(-Measure(diff,20),0)+V(-6,34),$"距 {target} 种还差",Muted,14);
                    }
                }
                Label(origin+V(0,22),n.ToString(),Text,28);
                Label(origin+V(5,34)+new Vector2(Measure(n.ToString(),28),0),$"/ {entries.Length}",Dim,15);
                ImGui.SetCursorScreenPos(origin);
                if(ImGui.InvisibleButton("##fieldJob"+i,new Vector2(w,53*U)))
                {
                    if(i==2){book=new(){Job=3,Status=2};page=1;}
                    else page=2;
                }
                Tip(i==2?"共享素材不计入职业成就，默认只在同点顺路采集。\n点击查看共享笔记，可加入自选清单单独采集。":"只统计职业专属素材，点击查看成就");
                origin.Y+=58*U;
            }
            var dl=DrawList;
            for(int v=0;v<6;v++)doneColors[v]=Col(Vector4.Lerp(Bg,color,.46f+.54f*v/5));
            var empty=Col(Rgb(0x2b312d));
            var unavailable=Col(Rgb(0x595959));
            var pending=Col(Vector4.Lerp(Bg,color,tiny?.30f:.17f));
            uint outline=Col(color),fresh=Col(Vector4.Lerp(color,Text,.38f));
            for(int j=0;j<entries.Length;j++)
            {
                var item=entries[j];
                bool added=run.NewlyRegistered(item.ItemId);
                bool queued=!added && !item.Gathered && !tomeBlocked[i][j] && onRoute.Contains(item.ItemId);
                var a=origin+new Vector2(j/rows,j%rows)*pitch;
                var b=a+new Vector2(block);
                var shade=added?fresh:item.Gathered?doneColors[eras[i][j]]:tomeBlocked[i][j]?unavailable:queued?pending:empty;
                dl.AddRectFilled(a,b,shade);
                if(!tiny && queued)dl.AddRect(a,b,outline);
            }
            ImGui.SetCursorScreenPos(origin);
            bool hit=ImGui.InvisibleButton("##cells"+i,new Vector2(w,pitch*rows));
            if(!ImGui.IsItemHovered())continue;
            var mouse=(ImGui.GetMousePos()-origin)/pitch;
            int k=(int)mouse.X*rows+(int)mouse.Y;
            if((uint)k>=entries.Length)continue;
            var e=entries[k];
            bool isNew=run.NewlyRegistered(e.ItemId);
            string state=isNew?"本次新增":e.Gathered?"已登记":
                !tomeBlocked[i][k] && onRoute.Contains(e.ItemId)?"未登记 · 已在路线中":"未登记";
            var cell=origin+new Vector2(k/rows,k%rows)*pitch;
            dl.AddRect(cell-V(1,1),cell+new Vector2(block)+V(1,1),Col(Text));
            Tip($"{e.Name}  ·  Lv. {e.Level}\n{state}  ·  点击查看笔记{(isNew?"":CellTomeTip(e))}");
            if(hit)
            {
                if(tiny)Open();
                book=new(){Status=2,Selected=e.ItemId,Search=e.ItemId.ToString()};
                page=1;
            }
        }
        return pitch*rows+(tiny?0:slim?31*U:71*U);
    }
}
