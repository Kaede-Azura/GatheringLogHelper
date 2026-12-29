using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GatheringLogHelper.Core;
using GatheringLogHelper.Services;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow(RunController run, Action save,
    ITextureProvider? textures = null, IDalamudPluginInterface? host = null, IGameGui? gui = null)
{
    private static readonly (string Name, FA Icon)[] Pages =
    [
        ("概览", FA.Th), ("笔记", FA.BookOpen), ("成就", FA.Flag),
        ("记录", FA.History), ("设置", FA.SlidersH)
    ];
    private static readonly string Version = typeof(MainWindow).Assembly.GetName().Version!.ToString();
    private readonly ISharedImmediateTexture? logo = textures?.GetFromManifestResource(typeof(MainWindow).Assembly,"GLH.TitleIcon");
    private string? StartBlock => StartIssue(0);
    private string? StartIssue(uint id) => run.Startup.Reason ?? run.TransferIssue(id) ?? run.RouteBlock ?? run.GearsetIssue(id) ?? (run.Remaining<=0 ? "所选范围内没有待采目标，请调整目标或筛选条件" :
        run.Plans.Count+run.Upcoming.Count==0 ? "没有可去的采集点，请检查筛选条件、等级、鉴别力或解锁状态" : null);
    private void RequestStart(Route? test = null, bool discardTestYield = false)
    {
        if (permissionProfile is not { } p || guideRequested || run.Active || cleanupStep != CleanupStep.Closed || StartRequested != null ||
            EquipRequested != null || StopRequested || run.Character == 0) return;
        if (guide != null ? test == null || !guide.CanTest(p, run.Character) : !p.GuideCompleted) return;
        if (test == null ? discardTestYield || StartBlock != null : run.TestIssue(test) != null) return;
        // Only the explicitly labelled test button grants disposal for this station.
        // Never persist it on the character or take it from a continuous-run grant.
        var mode = discardTestYield ? DiscardMode.Full : p.DiscardForRun(test != null);
        StartRequested = new(p, run.Character, mode, test, guide);
    }

    internal sealed record StartRequest(Preferences Profile, ulong Character, DiscardMode Mode,
        Route? Test, FirstRunGuide? Guide)
    {
        // null until checked, empty when clear or explicitly confirmed for this request.
        internal string? CrystalNotice { get; private set; }
        internal bool CanStart(Func<string[]?> checkCrystals)
        {
            CrystalNotice ??= checkCrystals() switch
            {
                null => "暂时无法读取水晶栏。",
                [] => "",
                var full => $"以下水晶持有量 ≥ {InventoryService.CrystalWarningThreshold}（上限 9999）\n" +
                    string.Join('\n', full.Chunk(4).Select(line => string.Join("、", line)))
            };
            return CrystalNotice.Length == 0;
        }
        internal void ConfirmCrystals() => CrystalNotice = "";
    }
    private StartRequest? StartRequested;

    // Consume on the framework thread. A closed guide or a different character
    // must invalidate the click even if the dependency check succeeds.
    public void StartPending(Preferences profile, ulong cid)
    {
        if (cleanupStep != CleanupStep.Closed || run.CleaningPreview)
        {
            ProcessCleanup(profile, cid);
            return;
        }
        if (StartRequested is not { } request) return;
        if (!Visible || cid != request.Character || cid != run.Character || !ReferenceEquals(profile, request.Profile) ||
            !ReferenceEquals(guide, request.Guide) || run.Active || run.Equipping != null || EquipRequested != null ||
            (request.Test == null && request.Mode != profile.DiscardForRun()) ||
            (guide == null ? !profile.GuideCompleted : request.Test == null || !guide.CanTest(profile, cid)))
        {
            StartRequested = null;
            return;
        }
        if (!request.CanStart(run.CheckCrystals)) return;
        Reset(keepGuide: guide != null);
        run.Start(profile, request.Mode, request.Test, guide?.Draft);
        if (run.Active && profile.AutoMini && guide == null) Minimize();
    }

    private void CrystalWarning()
    {
        const string title = "水晶容量提醒###glh-crystal-warning";
        var request = StartRequested;
        if (request?.CrystalNotice is { Length: > 0 } && !ImGui.IsPopupOpen(title))
            ImGui.OpenPopup(title);
        if (!ImGui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
            return;
        try
        {
            if (request?.CrystalNotice is not { Length: > 0 } notice)
            {
                ImGui.CloseCurrentPopup();
                return;
            }
            ImGui.TextColored(Warn, notice);
            ImGui.TextUnformatted("水晶已满可能影响笔记登记或采集点刷新。");
            ImGui.Spacing();
            if (Button("取消", false, 130 * U) || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                StartRequested = null;
                ImGui.CloseCurrentPopup();
                return;
            }
            if (ImGui.IsWindowAppearing()) ImGui.SetItemDefaultFocus();
            ImGui.SameLine();
            if (Button("继续采集", true, 150 * U))
            {
                request.ConfirmCrystals();
                ImGui.CloseCurrentPopup();
            }
        }
        finally { ImGui.EndPopup(); }
    }

    private int page;
    private bool folded;
    private Vector2 restoreSize;
    private bool mini;
    public bool Visible;
    public bool MainVisible => Visible && !mini && !folded;
    public bool StopRequested;
    public bool PauseRequested;
    public bool ResumeRequested;
    public GearsetInfo? EquipRequested;

    public void ResetCharacter()
    {
        Reset();
        run.ClearTestResult();
        describedTest = null;
        testDestination = "";
        ResetRecords();
        permissionProfile = null;
        book=new();
        selectedTier.Clear();
        expanded.Clear();
        resetRouteScroll=true;
        folded=false;
        page=0;
        mini=false;
    }

    public void Reset(bool keepGuide = false)
    {
        StopRequested = PauseRequested = ResumeRequested = false;
        StartRequested = null;
        ResetCleanup();
        EquipRequested = null;
        if (!keepGuide) ResetGuide();
        ResetPermissions();
    }

    public void Open(bool settings=false)
    {
        Visible = true;
        mini = false;
        folded=false;
        if (settings) page=4;
    }
    public void Minimize()
    {
        if ((guide != null && !run.OneNode) || guideRequested) { Open(); return; }
        ResetCleanup();
        if(!run.Active)ResetPermissions();
        Visible=true;
        mini=true;
    }
    public void Toggle()
    {
        if (mini || !Visible) Open();
        else if (run.Active) Minimize();
        else { Visible=false; Reset(); }
    }
    private void Changed() { save(); run.Invalidate(); }

    public void Draw(Preferences? p)
    {
        if (!ReferenceEquals(permissionProfile, p))
        {
            ResetPermissions();
            permissionProfile = p;
        }
        PrepareGuide(p);
        pair=Math.Clamp(guide?.Draft.JobColors ?? p?.JobColors ?? 0,0,Pairs.Length-1);
        using var style = new Palette(this);
        if (p!=null && run.Character!=0 && mini)
        {
            Mini(p);
            return;
        }
        CountJobs();
        if(p!=null)CacheCustomMask(p);
        if (folded) ImGui.SetNextWindowSize(new Vector2(restoreSize.X,33*U));
        else
        {
            if(restoreSize.X>0) { ImGui.SetNextWindowSize(restoreSize); restoreSize=default; }
            else ImGui.SetNextWindowSize(V(960,648), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSizeConstraints(V(724,480),new Vector2(float.MaxValue));
        }
        bool draw=ImGui.Begin(Plugin.Title + "###GLH2", ImGuiWindowFlags.NoTitleBar |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (!draw) return;
            CrystalWarning();
            var origin=ImGui.GetWindowPos();
            var area=ImGui.GetWindowSize();
            var wasFolded=folded;
            Top(origin,area.X);
            if(wasFolded || folded || !Visible)return;
            if (p==null || run.Character==0)
            {
                Middle(origin+area*.5f,"登录角色后读取采集笔记",Muted,18);
                return;
            }
            if (guide != null)
            {
                DrawGuide(guide, p, origin, area);
                return;
            }
            float w=64*U, h=area.Y-92*U;
            Sidebar(origin+V(0,33),w,h);
            ImGui.SetCursorScreenPos(origin+V(82,46));
            bool show=ImGui.BeginChild("page-"+page, new Vector2(area.X-100*U,h-19*U),false,ImGuiWindowFlags.None);
            try
            {
                if (show)
                    switch(page)
                    {
                        case 0: Overview(p); break;
                        case 1: Notebook(p); break;
                        case 2: Achievements(p); break;
                        case 3: History(p); break;
                        case 4: Settings(p); break;
                    }
            }
            finally { ImGui.EndChild(); }
            Dock(p,origin+new Vector2(0,area.Y-59*U),area.X);
        }
        finally { ImGui.End(); }
    }

    private static void Drag(Vector2 origin, Vector2 size, string id)
    {
        ImGui.SetCursorScreenPos(origin);
        ImGui.InvisibleButton(id,size);
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            ImGui.SetWindowPos(ImGui.GetWindowPos()+ImGui.GetIO().MouseDelta);
    }

    private void Top(Vector2 origin,float width)
    {
        DrawList.AddRectFilled(origin,origin+new Vector2(width,30*U),Col(Panel));
        if(logo!=null && logo.TryGetWrap(out var wrap,out _))
            DrawList.AddImage(wrap.Handle,origin+V(8,3),origin+V(32,27));
        else Glyph(origin+V(20,15),FA.Leaf,RightColor,16);
        Label(origin+V(35,7),Plugin.Title,Text,15);
        Label(origin+V(43,8)+new Vector2(Measure(Plugin.Title,15),0),Version,Dim,14);
        TotalLine(origin+V(0,30),width);
        float buttons = guide == null ? 92 : 62;
        Drag(origin,new Vector2(width-(buttons+4)*U,30*U),"##title");
        ImGui.SetCursorScreenPos(origin+new Vector2(width-buttons*U,U));
        if (guide == null)
        {
            if(IconButton("##mini",FA.CompressAlt,"切换到小窗")) Minimize();
            ImGui.SameLine(0,2*U);
        }
        if(IconButton("##fold",folded?FA.CaretLeft:FA.CaretDown,folded?"展开窗口":"折叠窗口"))
        {
            if(!folded)restoreSize=ImGui.GetWindowSize();
            folded=!folded;
        }
        ImGui.SameLine(0,2*U);
        if(IconButton("##close",FA.Times,run.Active?"切换到小窗，采集仍会继续":"关闭窗口")) Toggle();
    }

    private void Sidebar(Vector2 pos,float w,float h)
    {
        DrawList.AddRectFilled(pos,pos+new Vector2(w,h),Col(Panel));
        for(int i=0;i<Pages.Length;i++)
        {
            var at=pos+V(6,7+59*i);
            var box=new Vector2(w-6*U,57*U);
            ImGui.SetCursorScreenPos(at);
            if(ImGui.InvisibleButton("##nav"+i,box))page=i;
            bool selected=page==i;
            var ink=selected||ImGui.IsItemHovered()?Text:Dim;
            if(selected)
            {
                DrawList.AddRectFilled(at,at+box,Col(Bg),6*U);
                DrawList.AddRectFilled(at+V(30,0),at+box,Col(Bg));
            }
            Glyph(at+V(29,18),Pages[i].Icon,ink,16);
            Middle(at+V(29,40),Pages[i].Name,ink,14);
        }
        if(h<358*U)return;
        var end=pos+new Vector2(w/2,h);
        Middle(end-V(0,39),TotalPercent,Text,16);
        Middle(end-V(0,18),"总进度",Dim,13);
        ImGui.SetCursorScreenPos(end-V(30,53));
        ImGui.Dummy(V(60,52));
        Tip($"总进度  {Total} / {run.Entries.Count}\n含共享素材 {sharedCount} / {sharedTotal}");
    }
}
