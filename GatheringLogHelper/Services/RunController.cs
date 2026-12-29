using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Player;
using Dalamud.Plugin.Services;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using ClassJob = Lumina.Excel.Sheets.ClassJob;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace GatheringLogHelper.Services;

internal sealed partial class RunController(IClientState client, IPlayerState player, ICondition condition, IDataManager data,
    IUnlockState unlocks, IObjectTable objects, ITargetManager targets, IPluginLog log, GatheringLogService notebook,
    AchievementService achievements, GatherBuddyBridge gbr, GatheringWindowAdapter window,
    InventoryService inventory, DiscardService discard, EquipmentInspector equipment, IRepairWindow repairWindow,
    IPartyList party)
{
    public Phase State { get; private set; }
    public StartupStatus Startup { get; private set; } = StartupStatus.Pending;
    public GearsetBook Gearsets { get; private set; } = GearsetBook.Empty;
    public GearsetChange? Equipping { get; private set; }
    public string? GearsetNotice { get; private set; }
    private GearsetChoices gearChoices;
    private readonly Dictionary<GearsetInfo, int> measured = [];
    private uint recheckRoute;
    private long nextProbe;
    public bool Active => State != Phase.Idle;
    private string? status, lastDiagnostic;
    public string Status { get => status ?? "待机"; private set => status = value; }
    internal DiagnosticLog? Diagnostics { get; private set; }

    internal void AttachLog(DiagnosticLog file)
    {
        Diagnostics = file;
        gbr.Trace = file.Write;
        file.Write($"[加载] {Plugin.Title} {typeof(Plugin).Assembly.GetName().Version} · {Plugin.Command} status");
    }

    // Only cached run state is read here, even during loading, a failed handoff or plugin unload.
    internal string WriteStatus()
    {
        var route = Current ?? TestRoute;
        string summary = $"{State} · {Startup.NavigationSummary} · {Status}";
        if (Diagnostics == null) return summary;
        Diagnostics.Write($"[诊断] {summary} · 阶段耗时 {(since == 0 || !Active ? 0 : Now - since)} ms" +
            $" · 区域 {liveTerritory} · 职业 {World?.Job} · GP {Gp}/{MaxGp} · 单点 {OneNode} · 暂停 {Paused} · 切区 {Transiting}" +
            $" · GBR {Startup.GbrCompatibility} · Lifestream {Startup.Lifestream}");
        if (route != null)
            Diagnostics.Write($"[诊断] 目标区域 {route.Node.TerritoryId} · 站点 #{route.Node.BaseId} {route.Node.Place}" +
                $" · 物品 #{route.Anchor.ItemId} {route.Anchor.Name} · 距离 {Distance?.ToString("0.0") ?? "未知"} · 采集点 #{Node?.PointId ?? lastPoint}" +
                $" · 已进点 {gatheringStarted || Node != null} · 等待核对 {State == Phase.Navigating && confirmingPointSince != null}" +
                $" · 寻路脱困 {navigationWatch.Attempts} 次 · 水晶改道 {transferWatch?.GroundRoutes ?? 0} 次 · 靠近水晶 {transferWatch?.Approaches ?? 0} 次" +
                $" · 中转失败 {transferWatch?.Failures ?? 0} 次");
        if (Node != null)
            Diagnostics.Write($"[诊断] 已操作 {Node.Planner.HasActed} · 待确认 {Node.Pending?.Action.Step} · {ActionText}" +
                $" · 耐久 {LiveFrame?.Integrity}/{LiveFrame?.Max} · 栏位 {LiveFrame?.Slots.Length ?? 0}" +
                $" · 已确认入包 {Node.Receipts.Values.Sum()} 件 · 满值采集 {Node.ConfirmedRolls} 次");
        return summary;
    }
    public bool ShowNotice => !Active && status != null;
    public string DebugInfo => string.Join(Environment.NewLine,
        new[] { Startup.DebugDetail, Startup.RecoveryIssue, lastDiagnostic }
            .Where(s => !string.IsNullOrEmpty(s)).Distinct());
    public IReadOnlyList<GatheringEntry> Entries { get; private set; } = [];
    public IReadOnlyList<GatheringAchievement> Achievements { get; private set; } = [];
    public List<Route> Plans => queue.Open;
    public IReadOnlyList<Route> Upcoming => queue.Upcoming;
    public IReadOnlyList<Route> Skipped => queue.Skipped;
    public IReadOnlyList<Route> NeedsTransfer => queue.NeedsTransfer;
    public IReadOnlyList<Route> Finished => finished;
    public uint Prioritized => queue.Prioritized;
    public string? RouteBlock { get; private set; }
    public Route? Current { get; private set; }
    public Route? DisplayRoute => Current ?? (Waiting ? Upcoming.FirstOrDefault() : null);
    private Route? skipRequest;
    private long skipDeadline;
    private bool gatheringStarted;
    public bool SkipRequested => skipRequest != null;
    public bool CanSkipStation => !OneNode && !Paused && !PauseRequested && !Transiting &&
        !WaitingForBags && Equipping == null && !gatheringStarted && Node == null &&
        (State == Phase.Navigating && Current != null || State == Phase.Planning && Waiting && Upcoming.Count > 0);
    public Visit? Node { get; private set; }
    public Visits Visits { get; private set; } = new();
    public World? World { get; private set; }
    private EorzeaClock serverClock = new();
    public long? ServerMilliseconds => serverClock.UnixMilliseconds;
    public int EtMinute => serverClock.Minute;
    public int Added => registrations.Count;
    public int GoalAdded { get; private set; }
    public bool NewlyRegistered(uint id) => registered.Contains(id);
    public int HiddenAdded { get; private set; }
    public int SublimeAdded { get; private set; }
    public IReadOnlyList<string> Registrations => registrations;
    public List<RunReport> Reports { get; } = [];
    public int Remaining => selection?.Remaining ?? 0;
    public int MinerTarget => selection?.MinerTarget ?? 0;
    public int BotanistTarget => selection?.BotanistTarget ?? 0;
    public int Gp { get; private set; }
    public int MaxGp { get; private set; }
    private uint gpJob;
    public int GatheringMaxGp => World?.Job is GatheringJob.Miner or GatheringJob.Botanist ? MaxGp : 0;
    public CordialService.Dose[] CordialStock { get; private set; } = [];
    public Frame? LiveFrame { get; private set; }
    public string ActionText { get; private set; } = "";
    public uint ActionItemId { get; private set; }
    public string LastResult { get; private set; } = "";
    public bool Waiting { get; private set; }
    private HomeWorldReturn? homeReturn;
    public bool ReturningHome => homeReturn != null;
    private bool needsServerTime;
    public bool WaitingForServerTime => Waiting && needsServerTime;
    private BagStability? bagWait;
    public bool WaitingForBags => bagWait != null;
    public bool Transiting { get; private set; }
    public float? Distance { get; private set; }
    public bool PauseRequested => clock.PauseRequested;
    public bool Paused => clock.Paused;
    public TimeSpan Elapsed => clock.Elapsed(Now);
    public DateTime? StartedAt { get; private set; }
    public DateTime? EndedAt { get; private set; }
    public DiscardMode Mode => cleanup;
    public Route? TestCandidate { get; private set; }
    public Route? TestRoute { get; private set; }
    public bool OneNode => TestRoute != null;
    public bool? TestSucceeded { get; private set; }
    public void ClearTestResult()
    {
        if (TestSucceeded.HasValue && !Active) status = null;
        TestSucceeded = null;
    }
    public ulong Character { get; private set; }
    public string Cleanup => discard.Status;
    public int Discarded => discard.TotalDiscarded;
    public int ProtectedCount => discard.TotalProtected;
    public IReadOnlyList<RunEvent> CleanupHistory => discard.Log;
    public bool CleaningPreview => !Active && discard.Busy;
    public List<RunEvent> History { get; } = new(RunHistory.Capacity);
    public long HistoryRevision { get; private set; }
    public long CleanupRevision => discard.LogRevision;
    private readonly List<string> registrations = [];
    private readonly HashSet<uint> registered = [];
    private readonly List<Route> finished = [];
    private SessionClock clock = new();
    private RouteQueue queue = new();
    private SessionGoal? selection;
    private bool resumeRequested;
    private uint TestBaseId => TestRoute?.Node.BaseId ?? 0;
    private DiscardMode cleanup;
    private DiscardMode requestedMode;
    private bool boost, refresh;
    private readonly CordialService cordials = new(data, inventory);
    private CordialMode cordialMode;
    private int cordialPercent;
    private TravelCordial travelCordial = new();
    private int limit, hiddenLimit;
    private long due, since, lastScan, lastAction, lastLive;
    private uint lastPoint;
    private ArrivalWatch arrival = new();
    private NavigationWatch navigationWatch = new();
    private long nextMovementSample;
    private IdyllshireTransferWatch? transferWatch;
    private long nextTransferSample, nextTransferLog;
    private uint liveTerritory;
    private readonly HashSet<uint> reportedLate = [];
    private bool reportedTransfer;
    private long lastAreaCheck;
    private bool nearbyPoint;
    private ulong objectId;
    private long seenAt;
    private long? confirmingPointSince;
    private const int LeavePromptTimeout = 3500;
    private static long Now => Environment.TickCount64;

    public bool Ready => client.IsLoggedIn && player.IsLoaded && player.ContentId != 0;
    private bool Loading => condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
    private string? BlockReason =>
        client.IsPvP ? "已进入 PvP 区域，采集已停止。离开后可重新开始。" :
        client.IsGPosing ? "已进入集体动作模式，采集已停止。退出后可重新开始。" :
        condition[ConditionFlag.InCombat] ? "已进入战斗，采集已停止。脱战后可重新开始。" :
        condition[ConditionFlag.LoggingOut] ? "正在退出游戏，采集已停止。重新登录后请刷新笔记再开始。" :
        condition[ConditionFlag.OccupiedInCutSceneEvent] ? "正在播放过场动画，采集已停止。动画结束后可重新开始。" :
        condition[ConditionFlag.BoundByDuty] ? "已进入任务，采集已停止。离开任务后可重新开始。" :
        condition[ConditionFlag.Unconscious] ? "角色已无法战斗，采集已停止。复活后可重新开始。" : null;
    private bool Invalid => BlockReason != null;

    private void Note(string text, EventKind kind = EventKind.Normal, string? detail = null)
    {
        Diagnostics?.Write($"[{State} {kind}] {text}");
        if (Diagnostics != null && detail?.StartsWith("栏位核对", StringComparison.Ordinal) == true)
            Diagnostics.Write($"[诊断] {detail}");
        Status = text;
        RunHistory.Append(History, RunEvent.Create(text, kind, detail));
        ++HistoryRevision;
    }

    private void ClearRun()
    {
        homeReturn = null;
        ClearRepair();
        RepairInfo = null;
        GearsetNotice = null;
        measured.Clear();
        recheckRoute = 0;
        clock = new();
        StartedAt = EndedAt = null;
        resumeRequested = Waiting = false;
        bagWait = null;
        GoalAdded = HiddenAdded = SublimeAdded = 0;
        registered.Clear();
        reportedLate.Clear();
        reportedTransfer = false;
        registrations.Clear();
        Visits = new();
        finished.Clear();
        History.Clear();
        lastDiagnostic = null;
        ++HistoryRevision;
        LastResult = "";
        LiveFrame = null;
        ActionItemId = 0;
        ActionText = "";
    }

    internal string[]? CheckCrystals() => inventory.NearlyFullCrystals(Character, Entries);

    public void Start(Preferences profile, DiscardMode mode, Route? test = null,
        Preferences? guideDraft = null)
    {
        if (Active || discard.Busy) return;
        bool oneNode = test != null;
        // A refused or interrupted start must not leave the previous success visible.
        TestSucceeded = oneNode ? false : null;
        if (Equipping != null) return;
        if (!Ready || Loading || Invalid || window.Visible || window.Gathering || window.Dialog)
            throw new PluginMessageException("当前无法开始。请回到野外并关闭采集窗口和确认框后再试。");
        if (inventory.Capture() is not { FreeSlots: > 0 })
            throw new PluginMessageException("背包已满或暂时无法读取，无法开始。请核对背包后重试。");
        if (Character != 0 && Character != player.ContentId)
            throw new PluginMessageException("角色已切换，无法开始。请刷新笔记后重试。");
        // Plan against the same dependency snapshot used to take control, before registering a list.
        bool CheckRoutes(StartupStatus live)
        {
            Startup = live;
            Scan(profile);
            if (test != null)
            {
                if (ResolveTest(test) is not { } selected)
                { Status = "测试地点或素材已变化，请核对后重新测试。"; return false; }
                if (TestIssue(selected) is { } problem) { Status = problem; return false; }
                test = selected;
                return true;
            }
            if (Remaining == 0) { Status = "所选范围内已无待采目标。"; return false; }
            if (RouteBlock != null) { Status = RouteBlock; return false; }
            if (TransferIssue(0) != null) return false; // The route and start bar show the live reason.
            if (GearsetIssue() is { } issue) { Status = issue; return false; }
            return true;
        }
        var navigation = oneNode && guideDraft != null ? guideDraft : profile;
        var landing = new LandingOptions(navigation.LandingDistance, navigation.PreferRandomLanding);
        Diagnostics?.Write($"[启动] {(oneNode ? "单点测试" : "自动采集")} · 导航 {navigation.Navigation} · {landing.Description}");
        Startup = gbr.TryStart(CheckRoutes, navigation.Navigation, landing);
        if (!gbr.IsActive)
        {
            if (Startup.Reason is { } reason) Status = reason;
            Diagnostics?.Write($"[启动失败] {Status}");
            return;
        }
        if (StartedAt != null && History.Count > 0)
        {
            Reports.Insert(0, RunReport.Snapshot(this));
            if (Reports.Count > 5) Reports.RemoveAt(5);
        }
        ClearRun();
        Diagnostics?.Write($"[就绪] {Startup.NavigationSummary} · GBR {Startup.GbrCompatibility} · Lifestream {Startup.Lifestream}");
        StartedAt = DateTime.Now;
        clock.Start(Now);
        // Going back from preferences to the check page may add protections, never remove saved ones.
        discard.StartRun(oneNode && guideDraft != null ? profile.Protected.Concat(guideDraft.Protected) : profile.Protected,
            Entries, protectMinions: oneNode);
        boost = profile.Boost;
        repairPolicy = RepairPolicy.For(profile);
        cordialMode = oneNode ? CordialMode.Off : profile.Cordial;
        cordialPercent = profile.LegacyCordialGp == null ? profile.CordialPercent : 0;
        refresh = profile.Refresh;
        limit = Math.Clamp(profile.MissLimit, 1, 20);
        hiddenLimit = Math.Clamp(profile.HiddenRetryLimit, Preferences.MinHiddenRetries, Preferences.MaxHiddenRetries);
        TestRoute = test;
        TestCandidate = null;
        requestedMode = mode;
        cleanup = mode;
        Note("已开始采集 · " + (cleanup switch
        {
            DiscardMode.Safe => "谨慎舍弃 · 保留原有库存，2.x–6.x 含收藏品和升华，7.x 仅舍弃符合条件的普通素材和低分收藏品",
            DiscardMode.Full when oneNode => "单点测试，仅舍弃本次所得，保留原有库存和受保护物品",
            DiscardMode.Full => "完整舍弃",
            DiscardMode.Preview => oneNode ? "单点测试，仅预览" : "仅预览",
            _ => "保留全部"
        }), detail: Startup.DebugDetail);
        Note(landing.Description, EventKind.Detail);
        if (Startup.RecoveryIssue is { } recoveryIssue)
            Note("内置脱困当前不可用，已改用 GBR 自带脱困。详细原因见调试日志。", EventKind.Issue, recoveryIssue);
        var missing = Entries.Where(e => !e.Gathered && selection!.Filter.AcceptAtNode(e)).ToArray();
        foreach (var group in missing.Where(e => !e.DeliveryReady).GroupBy(e => e.Delivery))
        {
            var client = group.Key!;
            Note($"已跳过 · {client.Name} · {group.First().DeliveryReason} · {group.Count()} 种", EventKind.Issue,
                $"解锁任务「{client.QuestName}」 · " + string.Join("、", group.Select(e => e.Name)));
        }
        var locked = missing.SelectMany(e => e.Nodes).Where(n => selection!.Filter.Accept(n) && !n.FolkloreUnlocked)
            .DistinctBy(n => n.FolkloreItemId).ToArray();
        foreach (var n in locked) Note($"已跳过 · {n.FolkloreBook} · {n.FolkloreReason}", EventKind.Issue);
        Change(Phase.Planning);
        if (Startup.HomeWorldAvailable && navigation.ReturnHomeBeforeGathering &&
            (player.HomeWorld.RowId == 0 || player.CurrentWorld.RowId != player.HomeWorld.RowId))
        {
            homeReturn = new(player.HomeWorld.RowId, Now);
            Note("正在检查原始服务器。");
        }
        ClearTestResult();
    }

    public void Stop(string message, EventKind kind = EventKind.Issue, string? detail = null,
        bool recordedInBag = false, bool testPassed = false)
    {
        if (Diagnostics != null && Active) WriteStatus();
        if (homeReturn is { Submitted: true } && gbr.ReadLifestreamBusy() != false)
            message += " 回服任务可能仍在执行，请在 Lifestream 中查看。";
        homeReturn = null;
        bool wasTest = OneNode;
        bool alreadyFinished = !Active && EndedAt.HasValue;
        if (Active)
            log.Information($"GLH 停止 · {State} · {Current?.Node.Place} · {ActionText} · {message}");
        ClearRepair();
        bagWait = null;
        Equipping = null;
        measured.Clear();
        recheckRoute = 0;
        if (discard.Busy) discard.Cancel("采集已停止，后续不再清理背包。", EventKind.Normal);
        if (kind == EventKind.Issue && Startup.GbrIssue != null && Startup.DebugDetail != null)
            detail = detail == null ? Startup.DebugDetail : $"{detail}\n{Startup.DebugDetail}";
        clock.Stop(Now);
        if (StartedAt != null && EndedAt == null) EndedAt = DateTime.Now;
        resumeRequested = false;
        Node = null;
        Current = null;
        Change(Phase.Idle);
        Startup = StartupStatus.Pending;
        nextProbe = 0;
        cleanup = DiscardMode.Off;
        TestRoute = TestCandidate = null;
        lastScan = 0;
        try { gbr.Stop(); }
        catch (Exception e)
        {
            log.Error(e, "Failed to release GatherBuddy session");
            kind = EventKind.Issue;
            recordedInBag = false;
            message += "  未能恢复 GBR 设置。请检查 GBR 的清单和自动采集开关。";
            detail = detail == null ? e.ToString() : $"{detail}\n{e}";
        }
        if (wasTest) TestSucceeded = testPassed && kind == EventKind.Normal;
        if (detail != null) lastDiagnostic = detail;
        // A failed start or an idle /glh stop must not rewrite the previous run.
        if (alreadyFinished || recordedInBag) Diagnostics?.Write($"[停止] {message}");
        if (alreadyFinished) { Status = message; return; }
        LastResult = message;
        if (recordedInBag) Status = message;
        else Note(message, kind, detail);
    }

    private void Change(Phase next, int delay = 0)
    {
        if (State != next) Diagnostics?.Write($"[阶段] {State} → {next}");
        State = next;
        transferWatch = null;
        nextTransferSample = nextTransferLog = 0;
        skipRequest = null;
        gatheringStarted = false;
        Waiting = false;
        Transiting = false;
        Distance = null;
        if (next != Phase.AtNode)
        {
            LiveFrame = null;
            ActionItemId = 0;
            ActionText = "";
        }
        since = Now;
        due = since + delay;
    }

    public void Invalidate()
    {
        lastScan = 0;
        if (Waiting) due = 0;
    }

    public void Refresh()
    {
        nextProbe = 0;
        Invalidate();
    }

    public CleanupReview ReviewCleanup(Preferences profile) => discard.Review(profile.Protected);

    private bool CanCleanPreview => !Active && Equipping == null && Ready && player.ContentId == Character &&
        !Loading && !Invalid && !window.Visible && !window.Gathering && !gbr.IsRunning;

    public string? StartCleanup(CleanupReview review, Preferences profile)
    {
        if (!CanCleanPreview || window.Dialog || window.Busy)
            return "当前无法清理背包，请稍后重新预览。";
        if (inventory.ManualDiscardBlock() is { } block) return $"{block}，请稍后重新预览。";
        return discard.BeginReviewed(review, profile.Protected) ? null : "背包或保护名单已变化，请重新预览。";
    }

    public void CancelCleanup()
    {
        if (CleaningPreview) discard.Cancel("已停止清理，请核对背包。", EventKind.Normal);
    }

    public string? TransferIssue(uint baseId)
    {
        if (NeedsTransfer.Count == 0) return null;
        bool unavailable = baseId == 0 ? Plans.Count == 0 && Upcoming.Count == 0 :
            NeedsTransfer.Any(r => r.Node.BaseId == baseId);
        return unavailable ? Startup.TransferHint : null;
    }

    public void Skip(uint baseId)
    {
        if (Current?.Node.BaseId == baseId || OneNode && TestBaseId == baseId) return;
        queue.Skip(baseId);
        Invalidate();
    }

    // A click only requests a skip. The framework must check the live interaction
    // again before cancelling navigation, even if GBR has not yet yielded the node.
    public void RequestSkip(Route displayed)
    {
        if (!CanSkipStation || SkipRequested || !ReferenceEquals(displayed, DisplayRoute)) return;
        skipRequest = displayed;
        skipDeadline = Now + 5000;
        if (Waiting) due = 0;
    }

    private bool TrySkipStation(long now)
    {
        if (skipRequest is not { } target) return false;
        if (!CanSkipStation || !ReferenceEquals(DisplayRoute, target) || window.Dialog ||
            window.Gathering || window.Visible)
        {
            skipRequest = null;
            return false;
        }
        if (now >= skipDeadline)
        {
            skipRequest = null;
            Note("角色或 GBR 仍在操作，未跳过本站。");
            return false;
        }
        if (Current != null)
        {
            if (!gbr.IsRunning) { skipRequest = null; return false; }
            if (!gbr.CanPark || window.Busy || TransferInProgress(target) || objects.LocalPlayer is not { IsCasting: false } ||
                travelCordial.AwaitingDebit(now, inventory.Capture)) return true;
            gbr.CancelNavigation();
            queue.SkipDispatched(target);
            Current = null;
        }
        else queue.Skip(target.Node.BaseId);
        Note($"手动跳过 · {target.Node.Place} · {target.Anchor.Name}");
        Change(Phase.Planning, 500);
        Invalidate();
        return true;
    }

    public void Restore(uint baseId)
    {
        queue.Restore(baseId);
        Invalidate();
    }

    public void Prioritize(uint baseId)
    {
        if (Current?.Node.BaseId != baseId && queue.TryPrioritize(baseId)) Invalidate();
    }

    public void RequestPause()
    {
        if (!Active || Paused || PauseRequested) return;
        clock.Request(Now);
        if (State == Phase.Planning) due = 0;
    }

    public void Resume()
    {
        if (Paused) resumeRequested = true;
    }

    private void Hold(long now)
    {
        clock.Hold(now);
        Waiting = false;
        ActionText = "";
        ActionItemId = 0;
        Note("已暂停，继续前会重新核对当前状态。");
    }

    // A paused visit has no pending action. Preserve the planner and its receipt history.
    private void CheckPause(long now)
    {
        if (window.Dialog && homeReturn?.Submitted != true)
        { Stop("暂停期间出现确认框，已停止。请手动处理后重新开始。"); return; }
        if (gbr.IsRunning)
        { Stop("暂停期间 GBR 自动采集已开启，已停止。请检查 GBR 后重新开始。"); return; }
        if (discard.Busy)
        { Stop("暂停期间背包清理尚未结束，已停止。请核对背包后重新开始。"); return; }
        if (Node is { } v)
        {
            if (v.Pending != null || !window.Visible || !window.Gathering || window.Busy ||
                targets.Target is { } target && (target.GameObjectId != v.ObjectId || target.BaseId != v.PointId) ||
                objects.SearchById(v.ObjectId) is not { ObjectKind: ObjectKind.GatheringPoint } live ||
                live.BaseId != v.PointId || LiveFrame == null || window.Snapshot(gbr.AutoGather, v.Targets) is not { } frame ||
                !SessionClock.Unchanged(LiveFrame, frame) || inventory.Capture() is not { } bags ||
                !v.Last.Matches(bags))
            { Stop("暂停期间采集点、窗口或背包发生变化，已停止。请重新开始。"); return; }
        }
        else if (window.Visible || window.Gathering)
        { Stop("暂停期间打开了其他采集窗口，已停止。请关闭窗口后重新开始。"); return; }
        if (!resumeRequested) return;
        resumeRequested = false;
        long duration = clock.Resume(now);
        homeReturn?.Resume(duration);
        since += duration;
        lastAction += duration;
        due = now;
        Note("已继续。");
    }

    // Only read the game API on the framework thread. A fresh scan can also
    // happen at startup, before the first periodic update.
    private unsafe void ReadServerClock(long now)
    {
        bool synced = ServerMilliseconds.HasValue;
        serverClock.Update(now, GameFramework.MemberFunctionPointers.GetServerTime == null
            ? 0 : GameFramework.GetServerTime());
        if (synced != ServerMilliseconds.HasValue) Invalidate();
    }

    internal bool ConvertCordial(Preferences profile)
    {
        // GBR may switch jobs with only the mini window open. The route snapshot
        // can still refer to the previous job until Plan() runs again.
        if (Loading || Equipping != null || !Ready || player.ContentId != Character ||
            gpJob is not (16 or 17) || gpJob != player.ClassJob.RowId ||
            !profile.ConvertCordial(MaxGp)) return false;
        if (Active) cordialPercent = profile.CordialPercent;
        return true;
    }

    private void ReadPlayer(long now)
    {
        ReadServerClock(now);
        liveTerritory = client.TerritoryType;
        var local = objects.LocalPlayer;
        Gp = (int)(local?.CurrentGp ?? 0);
        gpJob = player.ClassJob.RowId;
        MaxGp = gpJob is 16 or 17 ? (int)(local?.MaxGp ?? 0) : 0;
        lastLive = now;
        if (World != null)
            World = World with { Minute = EtMinute, Gp = Gp };
    }

    public string? GearsetIssue(uint baseId = 0)
    {
        if (Equipping != null) return "等待换装完成";
        var route = queue.Select(baseId) ?? (baseId == 0 ? Upcoming.FirstOrDefault() : null);
        if (route == null) return null;
        var job = route.Node.Job;
        return Gearsets.Issue(job, gearChoices.For(job));
    }

    public string? TestIssue(Route? route) => Startup.Reason ??
        (Equipping != null ? "等待换装完成" :
         Entries.Count == 0 ? "正在读取采集笔记" :
         route == null ? "暂无可测试的站点或已登记的常驻普通素材。" :
         Gearsets.Issue(route.Node.Job, gearChoices.For(route.Node.Job)));

    private Route? ResolveTest(Route target) => SinglePointTest.Resolve(target, Plans, Entries, World!,
        selection!.Filter.Ignored!, queue.IsSkipped, Startup.BlockedDestination(World!.Territory));

    private void GearsetFailure(string cause, string next)
    {
        Equipping = null;
        if (Active) Stop($"{cause}，采集已停止。{next}");
        else GearsetNotice = Status = $"{cause}。{next}";
    }

    // An explicit button and a route both use this same, once-only, framework-thread request.
    public void Equip(GearsetInfo gear, uint routeId = 0)
    {
        if (Equipping != null || CleaningPreview || Active != (routeId != 0)) return;
        if (!Active) ClearTestResult();
        GearsetNotice = null;
        if (!Ready || Character != player.ContentId || Invalid || Loading || window.Gathering ||
            window.Visible || window.Dialog || window.Busy || gbr.IsRunning ||
            !condition.OnlyAny(ConditionFlag.NormalConditions, ConditionFlag.Stealthed, ConditionFlag.Mounted,
                ConditionFlag.InFlight, ConditionFlag.Swimming, ConditionFlag.Diving, ConditionFlag.OnFreeTrial,
                ConditionFlag.WaitingForDuty, ConditionFlag.InDutyQueue, ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance))
        { GearsetFailure("当前无法换装", "请等角色空闲后重试。"); return; }
        Gearsets = GearsetService.Capture(Character);
        if (Gearsets.Find(gear.Job, gear.Number) != gear)
        { GearsetFailure("套装配置已变化", "请在设置中重新选择套装。"); return; }
        if (Gearsets.Wearing(gear, player.ClassJob.RowId)) return;
        if (!GearsetService.Equip(Character, gear))
        { GearsetFailure($"无法切换到 {gear.Number} 号套装", "请检查主手和装备后重试。"); return; }
        Equipping = new(gear, Now, routeId);
        string message = $"正在换装 · {gear.Label}";
        if (Active) Note(message);
        else Status = message;
        due = Now + 250;
    }

    private void CheckGearset(GearsetChange change, long now)
    {
        if (window.Dialog || window.Visible || window.Gathering || Invalid || Loading)
        { GearsetFailure("换装时角色状态发生变化", "请手动换装后重试。"); return; }
        if (change.TimedOut(now))
        { GearsetFailure($"未确认切换到 {change.Target.Number} 号套装", "请手动换装后重试。"); return; }
        due = now + 200;
        if (now - change.Started < 1200 || window.Busy) return;
        Gearsets = GearsetService.Capture(Character);
        if (!change.Confirmed(Gearsets, player.ClassJob.RowId, now)) return;
        Equipping = null;
        recheckRoute = change.RouteId;
        string message = $"已装备 · {change.Target.Label} · 鉴别力 {player.GetAttribute(PlayerAttribute.Perception)}";
        if (Active) Note(message);
        else GearsetNotice = Status = message;
        Refresh();
    }

    private void Scan(Preferences? profile = null)
    {
        Character = player.ContentId;
        Entries = notebook.Scan(unlocks, Entries);
        Achievements = achievements.Scan(Achievements);
        var classes = data.GetExcelSheet<ClassJob>();
        var job = player.ClassJob.RowId;
        if (profile != null) gearChoices = profile.Gearsets;
        Gearsets = GearsetService.Capture(Character);
        bool changing = false;
        int? otherStat = null;
        int perception = player.GetAttribute(PlayerAttribute.Perception);
        if (job is 16 or 17)
        {
            var current = (GatheringJob)job;
            var other = current == GatheringJob.Miner ? GatheringJob.Botanist : GatheringJob.Miner;
            if (Gearsets.Find(current, gearChoices.For(current)) is { } selected)
            {
                changing = !Gearsets.Wearing(selected, job);
                if (Active && !changing) measured[selected] = perception;
            }
            if (Active && Gearsets.Find(other, gearChoices.For(other)) is { } second &&
                measured.TryGetValue(second, out int previous)) otherStat = previous;
        }
        ReadPlayer(Now);
        World = new(EtMinute, client.TerritoryType,
            job is 16 or 17 ? (GatheringJob)job : null,
            player.GetClassJobLevel(classes.GetRow(16)), player.GetClassJobLevel(classes.GetRow(17)),
            perception, Gp)
        {
            ChangingEquipment = changing,
            OtherJobPerception = otherStat,
            Position = objects.LocalPlayer is { } local ? new(local.Position.X, local.Position.Z) : null,
            MinerCollect = CanCollect(GatheringJob.Miner),
            BotanistCollect = CanCollect(GatheringJob.Botanist)
        };
        if (profile != null) selection = new SessionGoal(profile, Entries, Achievements);
        else selection!.Refresh(Entries, Achievements);
        Replan();
        lastScan = Now;
    }

    private void Replan()
    {
        List<Route> upcoming = [];
        var visits = Active ? Visits : new Visits();
        var goal = selection!;
        long now = Now;
        var blockedDestination = Startup.BlockedDestination(World!.Territory);
        List<GatheringNode>? awaitingClock = World.Minute < 0 ? [] : null;
        List<Route> open = Remaining > 0 && !goal.OnlySharedLeft
            ? Routes.Plan(Entries, goal.Filter, World, visits, now, upcoming, awaitingClock) : [];
        RouteBlock = goal.OnlySharedLeft ? "仅剩共享素材，可用「自选清单」单独采集。" :
            Remaining > 0 && open.Count + upcoming.Count == 0 ? visits.DeliveryBlock(Entries, goal.Filter) : null;
        queue.Update(open, upcoming, blockedDestination);
        if (!Active)
            TestCandidate = SinglePointTest.Choose(Plans, Entries, World, goal.Filter.Ignored!, queue.IsSkipped, blockedDestination);
        needsServerTime = RouteBlock == null && queue.NeedsServerTime(awaitingClock, blockedDestination, TestBaseId);
        if (needsServerTime && !Active)
            RouteBlock = "服务器时间尚未同步，暂时无法规划限时采集点。";
    }

    private bool CanCollect(GatheringJob job)
    {
        var actions = data.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        bool Has(Step s)
        {
            var action = actions.GetRow(GatheringWindowAdapter.ActionId(s, job));
            return action.UnlockLink.RowId == 0 || unlocks.IsActionUnlocked(action);
        }
        return Has(Step.Refine) && Has(Step.Collect);
    }

    internal static bool ScanDue(long last, long now, bool mainVisible) =>
        last == 0 || mainVisible && now - last > 2200;

    public void Tick(bool visible, bool mainVisible, Preferences? profile, NavigationProvider? guideNavigation = null)
    {
        long now = Now;
        if (!Ready || Character != 0 && Character != player.ContentId)
        {
            if (Active || CleaningPreview) Stop("角色已切换或下线，已停止。重新登录后请刷新笔记再开始。");
            ClearTestResult();
            if (Character == 0 && StartedAt == null) return;
            Character = 0;
            Gearsets = GearsetBook.Empty;
            Equipping = null;
            gearChoices = default;
            lastLive = lastScan = nextProbe = 0;
            liveTerritory = 0;
            Startup = StartupStatus.Pending;
            Entries = []; Achievements = []; World = null; TestCandidate = null;
            serverClock = new();
            Gp = MaxGp = 0;
            gpJob = 0;
            CordialStock = [];
            queue = new();
            selection = null;
            RouteBlock = null;
            needsServerTime = false;
            ClearRun();
            Reports.Clear();
            discard.StartRun([]);
            status = null;
            return;
        }
        if (CleaningPreview)
        {
            if (!mainVisible || profile == null || !CanCleanPreview) CancelCleanup();
            else if (now >= due)
            {
                due = now + 100;
                discard.Tick(true, window.Dialog, currentProtection: profile.Protected);
            }
            return;
        }
        bool loading = Loading;
        if (clock.TimedOut(now, loading))
        { Stop("当前操作长时间未结束，已停止。请确认角色状态后重新开始。"); return; }
        Transiting = State == Phase.Navigating && loading;
        if (loading)
        {
            homeReturn?.Interrupt();
            if ((Active || visible) && now - lastLive >= 200)
            {
                ReadServerClock(now);
                lastLive = now;
            }
            skipRequest = null;
            nextProbe = 0; // Recheck on arrival, especially before the Idyllshire transfer.
            if (State == Phase.Navigating)
            {
                travelCordial.ResetTravel();
                navigationWatch.Observe(now, 0, default, false, false);
                transferWatch?.Interrupt();
            }
            if (Equipping != null) GearsetFailure("换装期间切换了区域", "到达后可重试。");
            Distance = null;
            if (State is Phase.AtNode or Phase.Settling or Phase.Cleanup or Phase.Repairing) Stop("操作时切换了区域，已停止。回到野外后可重新开始。");
            return;
        }
        if ((Active || visible) && now - lastLive >= 200) ReadPlayer(now);
        if (!Active)
        {
            if (Equipping is { } manual)
            {
                if (now >= due) CheckGearset(manual, now);
                return;
            }
            if (visible && profile != null)
            {
                if (now >= nextProbe)
                {
                    var live = gbr.Inspect(guideNavigation ?? profile.Navigation);
                    if (live.Lifestream != Startup.Lifestream) lastScan = 0;
                    Startup = live;
                    var bags = inventory.Capture();
                    if (bags != null) discard.ObserveBags(bags);
                    RepairInfo = bags == null ? null : equipment.Read(bags);
                    CordialStock = CordialService.InStock(bags);
                    nextProbe = now + 2500;
                }
                if (lastScan == 0 || now - lastScan > 2200 || World?.Territory != client.TerritoryType) Scan(profile);
            }
            else nextProbe = 0;
            return;
        }
        if (BlockReason is { } blocked) { Stop(blocked); return; }
        if (gbr.WatchingVnavLanding && State == Phase.Navigating && !gatheringStarted && !PauseRequested &&
            Current?.Node.TerritoryId == client.TerritoryType && !condition[ConditionFlag.Diving] &&
            !condition[ConditionFlag.Swimming] && !window.ScreenLoading && objects.LocalPlayer is { } local)
            gbr.CheckVnavLanding(local.Position);
        if (now < due) return;
        due = now + 100;
        if (State == Phase.Navigating && !gatheringStarted && (window.Gathering || window.Visible))
        {
            gatheringStarted = true;
            skipRequest = null;
        }
        if (State == Phase.Repairing)
        {
            gbr.CheckIdle();
            TickRepair(now);
            return;
        }
        // Navex plans the final walk itself. Leave transfers and underwater routes alone.
        gbr.CheckSession(allowNavexLanding: Current?.Node.TerritoryId == client.TerritoryType &&
            !condition[ConditionFlag.Diving] && !condition[ConditionFlag.Swimming]);
        if (Equipping is { } change) { CheckGearset(change, now); return; }
        if (Node is { } node && (player.ClassJob.RowId != (uint)node.Route.Node.Job ||
            client.TerritoryType != node.Route.Node.TerritoryId))
        { Stop("职业或所在区域已变化，已停止。请确认状态后重新开始。"); return; }
        if (WaitForBags(now)) return;
        if (TrySkipStation(now)) return;
        // Plan() always refreshes before dispatch. Hidden and mini views still
        // receive explicit updates such as a new registration or a gear change.
        if ((State != Phase.Planning || Paused) && ScanDue(lastScan, now, mainVisible))
            Scan();
        if (Paused)
        {
            CheckPause(now);
            return;
        }
        if (PauseRequested && State == Phase.Planning)
        { Hold(now); return; }
        switch (State)
        {
            case Phase.Planning: Plan(); break;
            case Phase.Navigating: Navigate(now); break;
            case Phase.AtNode: Act(Node!, now); break;
            case Phase.Settling: Settle(Node!, now); break;
            case Phase.Cleanup:
                if (window.Visible || window.Gathering || gbr.IsRunning)
                { Stop("清理背包时窗口或移动状态变化，已停止。请核对背包后重新开始。"); return; }
                // Confirm an in-flight change, never dispatch another discard or split on pause.
                if (PauseRequested && !discard.HasPending)
                {
                    discard.Cancel("已暂停，本站剩余物品将全部保留。", EventKind.Normal);
                    Finish();
                    break;
                }
                discard.Tick(Node!.AllVerified(notebook.IsGathered), window.Dialog, PauseRequested);
                if (!discard.Busy)
                {
                    if (discard.BagChangedBeforeSubmit)
                    {
                        BeginBagWait();
                        Finish();
                    }
                    else if (discard.Failed) StopAfterCleanupFailure();
                    else Finish(); // Any soft timeout is already recorded with its bag details.
                }
                break;
        }
    }

    // The exact reason is already an Issue in the bag log. Keep the summary
    // visible without adding a duplicate to the combined problem list.
    private void StopAfterCleanupFailure() => Stop(discard.Status, recordedInBag: true);

    private void BeginBagWait(string? question = null)
    {
        skipRequest = null;
        bagWait = new(Character) { Question = question };
        if (State is Phase.Cleanup or Phase.Settling)
        {
            if (discard.Busy) discard.Cancel("检测到手动舍弃，已取消本站剩余清理。", EventKind.Normal);
            if (Node != null) Node.CanClean = false;
            if (cleanup is DiscardMode.Safe or DiscardMode.Full)
            {
                cleanup = DiscardMode.Preview;
                Note("背包发生变化，已取消本站清理，本次后续改为仅预览。", EventKind.Issue);
            }
        }
    }

    private bool WaitForBags(long now)
    {
        // An outstanding GLH request belongs exclusively to DiscardService.
        // Leave gathering, gear changes and unknown prompts to their own guards.
        if (bagWait == null)
        {
            if (State == Phase.AtNode || discard.HasPending || !window.Dialog || window.Visible || window.Gathering ||
                inventory.ManualDiscardQuestion() is not { } question) return false;
            if (State == Phase.Navigating)
            {
                if (!gbr.IsRunning) { Stop("GBR 自动采集已关闭，采集已停止。请检查 GBR 后重新开始。"); return true; }
                if (TransferInProgress(Current!)) { Stop("中转期间出现舍弃确认框，已停止。请手动处理。"); return true; }
                gbr.CancelNavigation();
                Current = null;
                Change(Phase.Planning);
            }
            BeginBagWait(question);
            Note("检测到手动舍弃，等待你处理确认框，插件不会自动点击。");
            if (State == Phase.Cleanup) Finish();
            return true;
        }
        if (gbr.IsRunning || window.Visible || window.Gathering || discard.Busy)
        { Stop("等待背包操作时采集或清理状态发生变化，已停止。请核对背包后重试。"); return true; }
        bool dialog = window.Dialog;
        if (dialog)
        {
            bagWait.Question = inventory.ManualDiscardQuestion(bagWait.Question);
            if (bagWait.Question == null) { Stop("等待背包操作时出现其他确认框，已停止且未操作弹窗。请手动处理后重试。"); return true; }
        }
        if (PauseRequested && State == Phase.Planning) Hold(now);
        due = now + 250;
        string? detail = null;
        var block = dialog ? "等待确认" : window.Busy ? "角色动作未结束" : inventory.ManualDiscardBlock(out detail);
        var current = block == null ? inventory.Capture() : null;
        if (current != null) discard.ObserveBags(current);
        if (!bagWait.Ready(now, dialog, current))
        {
            if (bagWait.TimedOut(now))
                Stop($"舍弃后背包状态长时间未稳定（{block ?? (current == null ? "无法读取背包" : "物品持续变化")}），已停止。请核对背包后重新开始。", detail: detail);
            return true;
        }
        bagWait = null;
        if (State == Phase.Settling) since = Node!.StableSince = now;
        Invalidate();
        Note(Paused ? "背包已稳定，保持暂停。" : "背包已稳定，继续采集。");
        return true;
    }

    private (ulong ObjectId, float Distance) CordialPoint(GatheringNode node, System.Numerics.Vector3 position, long now)
    {
        if (client.TerritoryType != node.TerritoryId) return default;
        // Distance is cleared every navigation tick and set only for a matching live target.
        if (Distance is { } distance && targets.Target is { } selected && selected.GameObjectId == objectId)
            return selected.IsTargetable && !Visits.Used(selected.BaseId, now) ? (objectId, distance) : default;

        // GBR can select the object only at interaction time. Check actual points in this
        // group without changing the target identity used later for the gathering handoff.
        const float radius = TravelCordial.ArrivalRadius;
        float closest = radius * radius;
        ulong id = 0;
        foreach (var point in objects)
        {
            if (point.ObjectKind != ObjectKind.GatheringPoint || !point.IsTargetable) continue;
            float squared = System.Numerics.Vector3.DistanceSquared(position, point.Position);
            if (!(squared <= closest) || Visits.Used(point.BaseId, now) ||
                !GatheringDatabase.Matches(data.Excel, node, point.BaseId)) continue;
            closest = squared;
            id = point.GameObjectId;
        }
        return (id, MathF.Sqrt(closest));
    }

    private void CheckTravelCordial(Route route, long now, bool interacting, bool busy)
    {
        if (cordialMode == CordialMode.Off || cordialPercent <= 0 ||
            !travelCordial.ShouldCheck(now, gatheringStarted || interacting, PauseRequested, busy)) return;
        var flags = condition.AsReadOnlySet();
        if (player.ClassJob.RowId != (uint)route.Node.Job ||
            objects.LocalPlayer is not { IsCasting: false, MaxGp: > 0 } local ||
            flags.Count == 0 || !flags.All(TravelCordial.Allowed) || !gbr.CanPark)
        {
            travelCordial.ResetTravel();
            return;
        }
        bool flying = flags.Contains(ConditionFlag.InFlight);
        bool mounted = flying || flags.Contains(ConditionFlag.Mounted);
        int gp = (int)local.CurrentGp, maxGp = (int)local.MaxGp;
        int target = CordialService.ThresholdGp(cordialPercent, maxGp);
        if (gp >= target) { travelCordial.Skip(); return; }
        var point = CordialPoint(route.Node, local.Position, now);
        bool arriving = travelCordial.NearPoint(now, point.ObjectId, point.Distance, mounted);
        if (!arriving && !travelCordial.StableTravel(now, client.TerritoryType, local.Position, mounted,
                !mounted && gbr.Recovery?.PathActive(local.Position) == true)) return;
        if (cordials.TryUse(travelCordial, cordialMode, gp, maxGp, target, mounted) is not { } use) return;
        travelCordial.Submitted(now, use);
        var stage = arriving ? $"到站前 {point.Distance:0.0} 米" : flying ? "飞行中" : mounted ? "骑乘中" : "步行中";
        Note(use.Accepted ? $"{stage} · GP {gp} < {target}（{cordialPercent}%） · 正在使用{use.Name}" :
            $"{stage} · {use.Name}没有得到游戏回应，本段不再重试",
            use.Accepted ? EventKind.Normal : EventKind.Issue, $"UseAction({use.Dose.UseId}) = {use.Accepted}");
    }

    private void CheckHomeWorld(HomeWorldReturn trip)
    {
        var home = player.HomeWorld;
        var current = player.CurrentWorld;
        var world = home.ValueNullable;
        bool grouped = party.Length > 1 || party.IsAlliance ||
            condition[ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance];
        bool ready = objects.LocalPlayer is { IsTargetable: true, IsCasting: false } local &&
            local.HomeWorld.RowId == home.RowId && local.CurrentWorld.RowId == current.RowId &&
            !window.ScreenLoading && !window.Busy && !window.Dialog && !window.TransferMenu &&
            !window.Visible && !window.Gathering &&
            condition.OnlyAny(ConditionFlag.NormalConditions, ConditionFlag.Mounted, ConditionFlag.Stealthed,
                ConditionFlag.UsingFashionAccessory, ConditionFlag.OnFreeTrial);
        var step = trip.Observe(Now, home.RowId, current.RowId, world?.DataCenter.RowId ?? 0,
            current.ValueNullable?.DataCenter.RowId ?? 0, grouped, gbr.ReadLifestreamBusy(), ready);
        switch (step)
        {
            case HomeWorldStep.Request:
                gbr.CheckIdle();
                string name = world!.Value.Name.ToString();
                gbr.RequestHomeWorld(name);
                Note($"正在通过 Lifestream 返回原服 · {name}");
                break;
            case HomeWorldStep.Arrived:
                gbr.CheckIdle();
                homeReturn = null;
                Refresh();
                Note("已返回原服，正在重新规划路线。");
                break;
            case HomeWorldStep.Stop:
                Stop(trip.Error!);
                break;
            default:
                Status = trip.Submitted ? "正在等待 Lifestream 完成回服。" : "正在等待角色可回服。";
                break;
        }
    }

    private void Plan()
    {
        Waiting = false;
        // Lifestream owns its confirmation windows. Do not start a gear change,
        // repair or GBR navigation until we have confirmed arrival.
        if (homeReturn is { } returning) { CheckHomeWorld(returning); return; }
        if (window.Dialog) { Stop("规划路线时出现确认框，已停止。请手动处理后重新开始。"); return; }
        if (window.Visible || window.Gathering) { Stop("规划路线时已进入采集，已停止。请关闭采集窗口后重新开始。"); return; }
        Startup = gbr.InspectDependencies();
        nextProbe = Now + 2500;
        if (Startup.Reason is { } problemLoading) { Stop(problemLoading); return; }
        Scan();
        if (!OneNode && Remaining == 0)
        {
            if (!selection!.Advance(Entries, Achievements))
            { Stop($"已达到目标，本次新增 {Added} 种。", EventKind.Normal); return; }
            Note("已达到目标，继续下一档成就。");
            Replan();
        }
        if (!OneNode && NeedsTransfer.Count > 0 && !reportedTransfer && Plans.Count + Upcoming.Count > 0)
            Note($"暂跳过 {NeedsTransfer.Count} 站 · {Startup.TransferHint}", EventKind.Issue);
        reportedTransfer = NeedsTransfer.Count > 0;
        foreach (var late in Upcoming.Where(u => u.Deferred))
        {
            if (!reportedLate.Add(late.Node.BaseId)) continue;
            var trip = late.Trip!;
            Note($"已跳过 · {late.Node.Place} · 赶不上本轮（余约 {trip.SecondsLeft} 秒）", EventKind.Issue,
                $"赶路 {trip.Travel} 秒 + 采集 {trip.Gathering} 秒");
        }
        if (recheckRoute != 0)
        {
            if (!OneNode && queue.Prioritized == 0 && !queue.TryPrioritize(recheckRoute))
                Note("换装后原站不可采，已按当前鉴别力和剩余时间重新规划路线。");
            recheckRoute = 0;
        }
        var r = TestRoute is { } test ? ResolveTest(test) : queue.Select(0);
        if (r == null)
        {
            if (needsServerTime)
            {
                Waiting = true;
                Status = "正在等待服务器时间同步，恢复后将自动重新规划路线。";
                due = Now + 3000;
                return;
            }
            if (OneNode) { Stop(TransferIssue(TestBaseId) != null ? "单点测试结束，当前无法使用 Lifestream 中转。" : "测试地点或素材已不可用，单点测试结束。"); return; }
            if (RouteBlock != null) { Stop(RouteBlock, EventKind.Normal); return; }
            if (Upcoming.Count != 0 || Visits.Cooling(Now))
            {
                if (CheckRepair()) return;
                Waiting = true;
                Status = Upcoming.Count != 0 ? "正在等待限时采集点开放，可随时停止。" : "正在等待重试，可随时停止。";
                due = Now + 3000;
                return;
            }
            if (Skipped.Count > 0 && NeedsTransfer.Count == 0)
            { Stop("剩余站点均已跳过，可在「已跳过」中恢复。", EventKind.Normal); return; }
            Stop(NeedsTransfer.Count > 0 ? "本次运行结束，剩余可选站点需要 Lifestream 中转。" :
                "没有可去的采集点。请检查等级、鉴别力、传承录和老主顾，或恢复已跳过的站点。");
            return;
        }
        if (inventory.Capture() is not { FreeSlots: > 0 } bags) { Stop("背包已满或暂时无法读取，采集已停止。请核对背包后重新开始。"); return; }
        discard.ObserveBags(bags);
        CordialStock = CordialService.InStock(bags);
        var choice = gearChoices.For(r.Node.Job);
        if (Gearsets.Issue(r.Node.Job, choice) is { } problem)
        { Stop($"{problem}，采集已停止。请在设置中检查套装后重试。"); return; }
        if (Gearsets.Find(r.Node.Job, choice) is { } gear && !Gearsets.Wearing(gear, player.ClassJob.RowId))
        {
            Equip(gear, r.Node.BaseId);
            return;
        }
        checkAfterJobChange = player.ClassJob.RowId != (uint)r.Node.Job && repairPolicy.Mode != RepairMode.Disabled;
        if (!checkAfterJobChange && CheckRepair(bags)) return;
        Current = r;
        travelCordial = cordials.BeginLeg(Character);
        reportedLate.Remove(r.Node.BaseId);
        arrival = new();
        navigationWatch = new();
        nextMovementSample = 0;
        lastPoint = 0;
        objectId = 0;
        confirmingPointSince = null;
        lastAreaCheck = 0;
        nearbyPoint = false;
        Diagnostics?.Write($"[导航] 区域 {r.Node.TerritoryId} · 站点 #{r.Node.BaseId} · 物品 #{r.Anchor.ItemId}");
        gbr.Navigate(r.Anchor.ItemId, 1, r.Node.BaseId);
        queue.Dispatched(r.Node.BaseId);
        Note($"前往采集点 · {r.Node.Territory} / {r.Node.Place} · {r.Anchor.Name}");
        Change(Phase.Navigating);
    }

    // Stopping GBR cannot cancel a queued Lifestream teleport. Wait before
    // skipping, replanning a timed route, pausing or switching to a repair.
    private bool TransferInProgress(Route route) =>
        IdyllshireTransferWatch.Applies(client.TerritoryType, route.Node.TerritoryId) &&
        (window.TransferMenu || gbr.ReadLifestreamBusy() != false);

    private void Navigate(long now)
    {
        var r = Current!;
        Distance = null;
        if (window.Dialog) { Stop("前往途中出现确认框，已停止且未操作弹窗。请手动处理后重新开始。"); return; }
        if (now >= nextProbe && !window.Gathering && !window.Visible)
        {
            var dependencies = gbr.InspectDependencies();
            nextProbe = now + 2500;
            if (dependencies.Lifestream != Startup.Lifestream) Invalidate();
            Startup = dependencies;
            if (dependencies.Reason is { } reasonLoading) { Stop(reasonLoading); return; }
            if (dependencies.BlockedDestination(client.TerritoryType) == r.Node.TerritoryId)
            {
                if (OneNode || !gbr.IsRunning || TransferInProgress(r))
                { Stop("前往途中与 Lifestream 断开，已停止。请检查 Lifestream 后重试。"); return; }
                gbr.CancelNavigation();
                Current = null;
                Change(Phase.Planning, 500);
                return;
            }
        }
        bool transferring = TransferInProgress(r);
        if (r.Trip != null && !transferring && !window.Gathering && !window.Visible && !window.Busy)
        {
            bool near = false;
            if (client.TerritoryType == r.Node.TerritoryId && objects.LocalPlayer is { } character)
            {
                var position = character.Position;
                near = r.Node.Center is { } center &&
                    System.Numerics.Vector2.Distance(new(position.X, position.Z), center) <= 35;
                if (now - lastAreaCheck >= 500)
                {
                    lastAreaCheck = now;
                    nearbyPoint = objects.Any(point => point.ObjectKind == ObjectKind.GatheringPoint &&
                        point.IsTargetable && System.Numerics.Vector3.Distance(position, point.Position) <= 40 &&
                        GatheringDatabase.Matches(data.Excel, r.Node, point.BaseId));
                }
            }
            else nearbyPoint = false;
            if (arrival.Check(r, now, false, near, nearbyPoint) is { } reason)
            {
                gbr.CancelNavigation();
                Visits.MissedWindow(r, now, reason);
                Note($"已跳过 · {r.Node.Place} · {reason}", EventKind.Issue);
                if (OneNode) { Stop($"单点测试结束 · {reason}"); return; }
                Current = null;
                Change(Phase.Planning, 500);
                return;
            }
        }
        else if (r.Trip != null) arrival.Check(r, now, true, false, false);
        if (!gbr.IsRunning) { Stop("GBR 自动采集已关闭，采集已停止。请检查 GBR 后重新开始。"); return; }
        if (PauseRequested && !transferring && gbr.CanPark && !window.Visible && !window.Gathering && !window.Dialog && !window.Busy)
        {
            gbr.Park();
            Current = null;
            Change(Phase.Planning);
            Hold(now);
            return;
        }
        if (checkAfterJobChange && !transferring && !PauseRequested && player.ClassJob.RowId == (uint)r.Node.Job &&
            gbr.CanPark && !window.Gathering && !window.Visible && !window.Busy && CheckNewJob(r)) return;
        if (targets.Target is { } obj)
        {
            lastPoint = 0;
            if (obj.ObjectKind == ObjectKind.GatheringPoint &&
                GatheringDatabase.Matches(data.Excel, r.Node, obj.BaseId))
            {
                lastPoint = obj.BaseId;
                objectId = obj.GameObjectId;
                seenAt = now;
                // An area's map marker is not the live object GBR is interacting with.
                if (client.TerritoryType == r.Node.TerritoryId && objects.LocalPlayer is { } local)
                {
                    float distance = System.Numerics.Vector3.Distance(local.Position, obj.Position);
                    if (float.IsFinite(distance)) Distance = distance;
                }
            }
        }
        if (now - since > 180000)
        {
            if (window.Gathering || window.Visible) { Stop("采集窗口已打开，但没能开始采集，已停止。请关闭窗口后重试。"); return; }
            if (transferring) { Stop("田园郡中转超时，请检查 Lifestream 和水晶菜单。"); return; }
            if (OneNode) { Stop("长时间未能到达采集点，单点测试已停止。请检查移动路线后重试。"); return; }
            gbr.CancelNavigation();
            Visits.Record(r, now, 0, 0, "长时间未能到达", limit);
            Note($"已跳过 · {r.Node.Place} · 长时间未能到达", EventKind.Issue);
            Current = null;
            Change(Phase.Planning, 750);
            return;
        }
        bool gathering = window.Gathering, visible = window.Visible, busy = window.Busy;
        bool blocked = gathering || visible || busy || PauseRequested;
        if (CheckIdyllshireTransfer(r, now, blocked) || CheckMovement(r, now, blocked || transferring)) return;
        if (transferring) { Status = "田园郡中转 · 等待进入龙堡内陆低地"; return; }
        CheckTravelCordial(r, now, gathering || visible, busy);
        if (!gathering || !visible || busy || !gbr.CanPark)
        {
            Status = transferWatch is { Watching: true } ? "田园郡中转 · 等待进入龙堡内陆低地" :
                $"正在前往采集点 · {r.Anchor.Name}";
            return;
        }
        if (client.TerritoryType != r.Node.TerritoryId || player.ClassJob.RowId != (uint)r.Node.Job ||
            window.Dialog || window.Snapshot(gbr.AutoGather) is not { Masterpiece: 0, Integrity: > 0 } f) return;
        if (f.Quick) { Stop("游戏内「快速采集」处于开启状态，已停止。请关闭快速采集后重试。"); return; }
        if (travelCordial.AwaitingDebit(now, inventory.Capture)) return;
        ulong interaction = window.InteractionObjectId(targets.Target?.GameObjectId,
            lastPoint != 0 && now - seenAt <= 3500 ? objectId : 0);
        if (OpenPoint(r.Node, interaction) is not { } live)
        {
            // The addon, interaction event and target can update on different frames.
            if (confirmingPointSince == null)
                Diagnostics?.Write($"[进点] 等待交互对象 · 站点 #{r.Node.BaseId} · 最近采集点 #{lastPoint} · 栏位 {f.Slots.Length}");
            confirmingPointSince ??= now;
            if (now - confirmingPointSince < 1500) { Status = "正在核对采集点"; return; }
            Stop("无法确认面前的采集点，已停止。请关闭采集窗口后重试。",
                detail: $"本站 #{r.Node.BaseId} · 选中目标 #{targets.Target?.BaseId} · 最近采集点 #{lastPoint} · 交互对象 {interaction:X}");
            return;
        }
        uint point = live.BaseId;
        ulong liveId = live.GameObjectId;
        if (Diagnostics != null && objects.LocalPlayer is { } avatar)
        {
            var offset = avatar.Position - live.Position;
            Diagnostics.Write($"[进点] 采集点 #{point} · 实际站位距采集点 {(offset with { Y = 0 }).Length():F1} 米" +
                $" · 高差 {offset.Y:F1} 米 · 耐久 {f.Integrity}/{f.Max} · 栏位 {f.Slots.Length} · 交接 GBR");
        }
        gbr.Park(live);
        var bags = inventory.Capture() ?? throw new PluginMessageException("无法读取采集前的背包内容，已停止。请核对背包后重试。");
        discard.ObserveBags(bags);
        if (checkAfterJobChange && CheckGearAtPoint(bags)) return;
        Node = new Visit(r, point, bags, r.RegisteredTest ? 1 : selection!.Quota(r.Node.Job))
            { StableSince = now, ObjectId = liveId };
        LiveFrame = f;
        if (point != 0 && Visits.Used(point, now)) Node.Planner.Revisit = true;
        var detail = r.Sublime is { } goal ? $" · {goal.Source.Name} → {goal.Result.Name}" :
            r.Targets.Any(e => e.Collectable) ? " · 含收藏品" : "";
        if (r.HasExtras) detail += $" · 其中 {r.Targets.Count(r.IsExtra)} 种共享素材顺路采集";
        Note($"开始采集 · {r.Node.Place} · {r.Targets.Length} 个目标{detail}");
        if (r.Node.Kind == NodeKind.Timed && r.Targets.Any(t => !t.Collectable))
        {
            foreach (var e in Entries.Where(e => e.Collectable && !e.Gathered && !Node.Targets.ContainsKey(e.ItemId) &&
                e.Nodes.Any(n => n.BaseId == r.Node.BaseId && n.Job == r.Node.Job && n.TerritoryId == r.Node.TerritoryId)))
            {
                string reason = !selection!.Filter.AcceptAtNode(e) ? "不在当前目标范围" :
                    !e.DeliveryReady ? e.DeliveryReason :
                    World?.CanCollect(r.Node.Job) == false ? "未确认收藏品技能解锁" :
                    e.RequiredPerception > player.GetAttribute(PlayerAttribute.Perception) ? "鉴别力不足" :
                    "未纳入出发时的路线";
                Note($"已跳过同一采集点的收藏品 · {e.Name} · {reason}", EventKind.Issue);
            }
        }
        Change(Phase.AtNode, 350);
        lastAction = now;
    }

    private IGameObject? OpenPoint(GatheringNode node, ulong id)
    {
        if (id == 0 || objects.LocalPlayer is not { } local ||
            objects.SearchById(id) is not { ObjectKind: ObjectKind.GatheringPoint } point ||
            point.GameObjectId != id || !GatheringDatabase.Matches(data.Excel, node, point.BaseId)) return null;
        return InGatheringRange(point.Position - local.Position) ? point : null;
    }

    internal static bool InGatheringRange(System.Numerics.Vector3 offset) =>
        offset.X * offset.X + offset.Z * offset.Z < 3.5f * 3.5f && MathF.Abs(offset.Y) < 3;

    // A rain parasol can stay active while riding through Idyllshire. Mount
    // and ornament transitions still block movement, as do all other busy flags.
    internal static bool TransferConditionAllowed(ConditionFlag flag) =>
        flag == ConditionFlag.UsingFashionAccessory || TravelCordial.Allowed(flag);

    private bool CheckIdyllshireTransfer(Route route, long now, bool blocked)
    {
        uint here = client.TerritoryType;
        if (!IdyllshireTransferWatch.Applies(here, route.Node.TerritoryId))
        {
            if (here == IdyllshireTransferWatch.Hinterlands && transferWatch != null)
                Note("田园郡中转完成，已进入龙堡内陆低地。");
            transferWatch = null;
            return false;
        }
        if (blocked || gatheringStarted || !Startup.LifestreamReady)
        {
            transferWatch?.Interrupt();
            return false;
        }
        if (now < nextTransferSample) return false;
        nextTransferSample = now + IdyllshireTransferWatch.SampleInterval;
        bool trace = Diagnostics != null && now >= nextTransferLog;
        if (trace) nextTransferLog = now + 5000;
        bool menu = window.TransferMenu;
        if (objects.LocalPlayer is not { IsCasting: false } local || window.ScreenLoading ||
            !menu && (!local.IsTargetable || condition.AsReadOnlySet() is not { Count: > 0 } flags ||
                !flags.All(TransferConditionAllowed)) ||
            travelCordial.AwaitingDebit(now, inventory.Capture))
        {
            if (trace) Diagnostics?.Write($"[中转] 等待角色可移动 · 过图 {window.ScreenLoading} · 菜单 {menu}" +
                $" · 可选中 {objects.LocalPlayer?.IsTargetable} · 读条 {objects.LocalPlayer?.IsCasting} · 状态 {string.Join(",", condition.AsReadOnlySet())}");
            transferWatch?.Interrupt();
            return false;
        }

        // Match GBR's nearest targetable aetheryte, including the last few
        // yalms before it stops pathing and hands off to Lifestream.
        var position = local.Position;
        System.Numerics.Vector3 crystal = default;
        float distance = float.PositiveInfinity;
        foreach (var obj in objects)
        {
            if (obj.ObjectKind != ObjectKind.Aetheryte || !obj.IsTargetable) continue;
            float d = System.Numerics.Vector3.Distance(position, obj.Position);
            if (d < distance) (distance, crystal) = (d, obj.Position);
        }
        if (!float.IsFinite(distance))
        {
            if (trace) Diagnostics?.Write($"[中转] 等待可选中的以太之光 · 位置 {position}");
            transferWatch?.Interrupt();
            return false;
        }
        transferWatch ??= new();
        var recovery = gbr.Recovery;
        bool canApproach = distance > IdyllshireTransferWatch.NearRadius && !condition[ConditionFlag.InFlight] &&
            !condition[ConditionFlag.Diving] && !condition[ConditionFlag.Swimming] && recovery?.CanApproach(crystal) == true;
        var transfer = new TransferStatus(!gbr.CanPark, gbr.ReadLifestreamBusy(), recovery?.MovementPending, menu, canApproach);
        var step = transferWatch.Observe(now, position, distance, transfer);
        if (trace || step != TransferStep.None)
            Diagnostics?.Write($"[中转] {step} · 角色 {position} · 水晶 {crystal} · 距水晶 {distance:0.0} 米 · 高差 {crystal.Y - position.Y:0.00} 米" +
                $" · GBR 忙碌 {transfer.GbrBusy} · Lifestream 忙碌 {transfer.LifestreamBusy} · 移动 {transfer.MovementPending} · 菜单 {menu} · 可靠近 {canApproach} · {gbr.Status}");
        if (step == TransferStep.None) return false;

        string life = transfer.LifestreamBusy switch { true => "忙碌", false => "空闲", null => "状态未知" };
        string detail = $"田园郡 → 龙堡内陆低地 · {route.Node.Place} #{route.Node.BaseId} · {Startup.NavigationSummary}" +
            $" · 距水晶 {distance:0.0} 米 · GBR 队列{(transfer.GbrBusy ? "忙碌" : "空闲")}（{gbr.Status}） · Lifestream {life}";
        if (step is TransferStep.Approach or TransferStep.RouteToCrystal)
        {
            int attempt = step == TransferStep.RouteToCrystal ? transferWatch.GroundRoutes : transferWatch.Approaches;
            bool sent = gbr.ApproachCrystal(position, crystal, attempt, now, out string result);
            Note($"田园郡中转 · 距水晶 {distance:0.0} 米 · 第 {attempt} 次尝试 · {result}",
                sent ? EventKind.Normal : EventKind.Issue, detail);
            return true;
        }
        if (step == TransferStep.Pending)
        {
            string pending = $"田园郡中转 · {transfer.BlockReason}";
            log.Warning($"{pending} {detail}");
            Note(pending, EventKind.Issue, detail);
            return true;
        }
        if (step == TransferStep.Skip)
        {
            string reason = $"田园郡中转连续 {transferWatch.Failures} 次未进入龙堡内陆低地";
            log.Warning($"{reason} {detail}");
            SkipStuckRoute(route, now, reason, detail);
            return true;
        }

        // Navigate parks and verifies our existing GBR list before re-enabling it.
        // Keep the original dispatch deadline, timed window and retry budget.
        string message = $"田园郡中转等待已满 {IdyllshireTransferWatch.RetryDelay(distance) / 1000} 秒，重新派发 · 第 {transferWatch.Failures} 次重试";
        log.Warning($"{message} {detail}");
        gbr.Navigate(route.Anchor.ItemId, 1, route.Node.BaseId);
        Note(message, EventKind.Issue, detail);
        return true;
    }

    private void SkipStuckRoute(Route route, long now, string message, string? detail = null, string? summary = null)
    {
        gbr.CancelNavigation();
        Visits.Stuck(route, now, limit, summary ?? message);
        message += $" · {route.Node.Place}";
        if (OneNode) { Stop($"单点测试结束 · {message}", detail: detail); return; }
        Note($"已跳过 · {message}", EventKind.Issue, detail);
        Current = null;
        Change(Phase.Planning, 750);
    }

    private bool CheckMovement(Route route, long now, bool blocked)
    {
        if (gbr.Recovery is not { } recovery) return false;
        recovery.Release(blocked ? long.MaxValue : now);
        if (blocked)
        {
            navigationWatch.Observe(now, client.TerritoryType, default, false, false);
            return false;
        }
        if (now < nextMovementSample) return false;
        nextMovementSample = now + 500;
        var local = objects.LocalPlayer;
        var position = local?.Position ?? default;
        bool flying = condition[ConditionFlag.InFlight];
        bool moving = local is { IsCasting: false } && !condition[ConditionFlag.Diving] &&
            !condition[ConditionFlag.Swimming] && gbr.CanPark && recovery.PathActive(position) &&
            condition.AsReadOnlySet() is { Count: > 0 } flags && flags.All(TravelCordial.Allowed);
        var step = navigationWatch.Observe(now, client.TerritoryType, position, moving, flying);
        if (step == RecoveryStep.None) return false;
        if (step == RecoveryStep.Skip)
        {
            SkipStuckRoute(route, now, $"移动受阻，尝试脱困 {NavigationWatch.MaxAttempts} 次仍未通过", summary: "导航脱困失败");
            return true;
        }

        var action = step switch
        {
            RecoveryStep.Jump => "原地跳跃",
            RecoveryStep.Ascend => "向上抬升",
            _ => "随机换向"
        };
        bool sent = step == RecoveryStep.Jump
            ? RecoveryMovement.Jump()
            : RecoveryMovement.Destination(step, position, flying) is { } goal && recovery.Steer(position, goal, now);
        Note($"尝试脱困 {navigationWatch.Attempts}/{NavigationWatch.MaxAttempts} · {route.Node.Place} · {action}" +
            (sent ? "" : "不可用或方向受阻，未执行"), sent ? EventKind.Normal : EventKind.Issue);
        return true;
    }

    private bool PointPresent(Visit v) =>
        objects.SearchById(v.ObjectId) is { ObjectKind: ObjectKind.GatheringPoint } point &&
        point.BaseId == v.PointId;

    internal static bool AwaitExpiryOnRejection(Visit v, DispatchResult result, long now)
    {
        if (result is not { Sent: false, Status: 0 } || v.Pending != null ||
            !TimedClosure.NearEnd(v.Route, now)) return false;
        v.Closing ??= new(now, UnconfirmedSkill: true);
        return true;
    }

    private void CheckTimedClosure(Visit v, TimedClosure closing, long now)
    {
        // Keep the visit and any previously acknowledged request intact. In
        // particular, never dispatch again after UseAction returned false.
        switch (closing.Check(v.Route, now, EtMinute, window.Visible || window.Gathering || window.Busy,
                    window.Dialog || gbr.IsRunning || !gbr.CanPark))
        {
            case ClosureState.Unsafe:
                Stop("未能确认限时采集点是否已结束，采集已停止。请检查采集窗口后重试。");
                return;
            case ClosureState.Wait:
                ActionText = "正在等待限时采集点关闭";
                return;
        }
        if (v.Waiting != null && (inventory.Capture() is not { } current || !v.Waiting.Bags.Matches(current)))
        { Stop("等待技能时背包发生变化，已停止。请核对背包后重新开始。"); return; }
        v.Waiting = null;
        Note($"限时采集点已结束 · {v.Route.Node.Place} · " + (closing.UnconfirmedSkill
            ? "已保留本站物品" : "正在核对本站进度"));
        v.ClosedAt = v.StableSince = now;
        Change(Phase.Settling);
    }

    private void Act(Visit v, long now)
    {
        if (targets.Target is { } obj && (obj.GameObjectId != v.ObjectId || obj.BaseId != v.PointId))
        { Stop("面前的采集点已改变，已停止。请重新开始。"); return; }
        // The object, normal/collectable windows and condition flags can vanish
        // on different frames. A leave request still owns its confirmation box.
        if (v.Closing == null && v.Pending is not { Action.Step: Step.Leave } && !window.Dialog &&
            TimedClosure.NearEnd(v.Route, now) && (!PointPresent(v) ||
                (!window.Visible && !window.Gathering && Routes.Left(v.Route.Node, EtMinute) == 0)))
            v.Closing = new(now);
        if (v.Closing is { } closing)
        {
            CheckTimedClosure(v, closing, now);
            return;
        }
        if (now - lastAction > 12000 || now - since > 120000)
        {
            var action = v.Pending is { } pending ? Describe(pending.Action.Step) :
                string.IsNullOrEmpty(ActionText) ? "采集操作" : ActionText;
            var failure = v.Waiting is { } wait
                ? $"“{Describe(wait.Action.Step)}”长时间未就绪，已停止。请关闭采集窗口后重新开始。"
                : $"“{action}”没有得到游戏回应，已停止。请关闭采集窗口后重新开始。";
            string detail = $"采集点 {v.PointId}，物品 {ActionItemId}，GP {Gp}，收藏价值 {LiveFrame?.Value}";
            if (v.Waiting is { } skill)
                detail += $"，技能 {GatheringWindowAdapter.ActionId(skill.Action.Step, v.Route.Node.Job)}，状态码 {skill.Status}，未提交";
            else if (v.Pending is { } sent)
                detail += $"，{sent.Action.Step}，已提交，未重发";
            log.Warning($"{failure} {detail}");
            Stop(failure, detail: detail);
            return;
        }
        if (window.Dialog)
        {
            if (v.Pending is not { Action.Step: Step.Leave } exit || v.Route.Node.Kind != NodeKind.Timed || PauseRequested)
            { Stop("未确认是否退出采集，已停止。请手动关闭弹窗后重新开始。"); return; }
            if (now - exit.SentAt > LeavePromptTimeout)
            {
                Stop(v.Exit switch
                {
                    ExitStage.Confirmed => "已确认中止采集，但弹窗未关闭，已停止。请手动关闭弹窗后重试。",
                    ExitStage.Requested => "中止采集弹窗长时间无法点击，已停止。请手动处理弹窗。",
                    ExitStage.Cleared => "无法勾选中止采集选项，已停止。请手动处理弹窗。",
                    _ => "已勾选中止采集，但确认按钮无法点击，已停止。请手动处理弹窗。"
                });
                return;
            }
            switch (window.ConfirmLeave(ref v.ExitDialogId, v.Exit, now - v.ExitCheckedAt))
            {
                case GatheringWindowAdapter.LeavePrompt.Unknown:
                    Stop("出现其他确认框，已停止且未操作。请手动处理后重新开始。");
                    return;
                case GatheringWindowAdapter.LeavePrompt.Check:
                    v.Exit = ExitStage.Checked;
                    v.ExitCheckedAt = now;
                    ActionText = "已勾选中止，等待确认按钮就绪";
                    break;
                case GatheringWindowAdapter.LeavePrompt.Clear:
                    v.Exit = ExitStage.Cleared;
                    Note("中止确认按钮未就绪，刷新一次勾选状态。");
                    break;
                case GatheringWindowAdapter.LeavePrompt.Recheck:
                    v.Exit = ExitStage.Rechecked;
                    ActionText = "已重新勾选中止，等待确认按钮就绪";
                    break;
                case GatheringWindowAdapter.LeavePrompt.Confirm:
                    v.Exit = ExitStage.Confirmed;
                    ActionText = "已确认离开采集点";
                    break;
            }
            due = now + 150;
            return;
        }
        var current = inventory.Capture();
        if (current == null) { v.CanClean = false; return; }
        if (v.Waiting is { } pendingSkill && !pendingSkill.Bags.Matches(current))
        { Stop("等待技能时背包发生变化，已停止。请核对背包后重新开始。"); return; }
        v.Observe(current, notebook.IsGathered);
        RecordProgress(v);
        if (!window.Visible && !window.Gathering)
        {
            if (v.WaitForOpening(null, now - since) && PointPresent(v))
            {
                ActionText = "正在等待采集窗口就绪";
                return;
            }
            if (!v.Planner.HasActed)
            {
                Stop("首次操作前采集窗口已关闭，采集已停止，未舍弃本站物品。");
                return;
            }
            // Switching between Gathering and GatheringMasterpiece can hide both
            // windows briefly. The pending command still owns the transition.
            if (v.Pending is { Action.Step: Step.Open or Step.Back } switching && now - switching.SentAt < 2500)
                return;
            if (v.Exit != ExitStage.Confirmed && v.Pending is { Action.Step: Step.Leave } leaving &&
                v.Route.Node.Kind == NodeKind.Timed && now - leaving.SentAt < LeavePromptTimeout) return;
            v.ClosedAt = v.StableSince = now;
            Change(Phase.Settling);
            return;
        }
        if (!window.Visible || !window.Gathering || window.Busy) return;
        var f = window.Snapshot(gbr.AutoGather, v.Targets);
        if (f == null || f.Integrity <= 0 || f.Max < f.Integrity || f.Max > 20) return;
        if (f.Quick) { Stop("游戏内「快速采集」已启动，已停止。请关闭快速采集后重新开始。"); return; }
        if (!v.Planner.HasActed && f.Masterpiece == 0 &&
            window.InteractionObjectId(targets.Target?.GameObjectId, v.ObjectId) != v.ObjectId)
        { Stop("采集点交互对象已改变，已停止。请关闭采集窗口后重试。"); return; }
        if (v.WaitForOpening(f, now - since))
        {
            ActionText = "正在等待采集栏位就绪";
            return;
        }
        if (v.Waiting is { } waiting && !waiting.Matches(f, current))
        { Stop("等待技能时采集点或窗口发生变化，已停止。请关闭采集窗口后重试。"); return; }
        LiveFrame = f;
        if (v.Pending is { } p)
        {
            if (NodePlanner.ResetAfterLastHit(p.Action.Step, p.Frame.Integrity, f))
                v.Planner.Revisit = true;
            if (!p.Complete(f, v, now))
            {
                if (!v.Planner.Revisit || p.Action.Step is not (Step.Gather or Step.Collect or Step.Refresh)) return;
                if (now - p.SentAt < 1600) return;
                v.CanClean = false;
            }
            if (p.Action.Step == Step.Roll && p.ConfirmedRoll != 0)
                Note($"第 {v.Planner.RollCount} 次满值采集 · 获得 {v.Targets[p.ConfirmedRoll].Name}", EventKind.Added);
            v.Pending = null;
            RecordProgress(v);
            // A value change can arrive before the client releases the action lock.
            // Re-read everything on the next tick rather than collecting on the receipt frame.
            if (!PauseRequested && !v.Planner.Revisit &&
                (f.Masterpiece != 0 || p.Action.Step == Step.Gather && v.Route.Targets.Any(e => e.Collectable)))
            {
                due = now + (f.Masterpiece == 0 ? 200 : 500);
                ActionText = f.Masterpiece == 0 ? "正在核对剩余素材和耐久" : "等待收藏品窗口就绪";
                return;
            }
        }
        if (f.Masterpiece == 0 && v.Planner.Opened != 0 && !v.Planner.Revisit &&
            !v.Planner.Attempted.Contains(v.Planner.Opened) && v.Planner.RollCount == 0)
        { Stop("收藏品窗口意外关闭，已停止。请重新开始。"); return; }
        if (f.Masterpiece != 0 && f.Masterpiece != v.Planner.Opened)
        { Stop("打开了其他收藏品窗口，已停止。请关闭窗口后重新开始。"); return; }
        if (PauseRequested) { Hold(now); return; }
        var needed = v.Needed(notebook.IsGathered, Visits);
        if (v.Route.Sublime is { } goal && player.GetAttribute(PlayerAttribute.Perception) <
            Math.Max(goal.Source.RequiredPerception, goal.Result.RequiredPerception))
        {
            needed.Remove(goal.Source.ItemId);
            needed.Remove(goal.Result.ItemId);
            v.Reason = "切换职业后鉴别力不足";
        }
        var job = v.Route.Node.Job;
        var (d, quota) = v.Decide(f, needed, selection!,
            (int)(objects.LocalPlayer?.CurrentGp ?? 0), step => window.Available(step, job), refresh, boost,
            current.FreeSlots);
        bool stable = v.LastDecisionFrame is { } lastFrame && SessionClock.Unchanged(lastFrame, f);
        v.LastDecisionFrame = f;
        if (!v.Planner.Revisit && (d.Step == Step.Leave || d.Step == Step.Back && v.Planner.BothRollsReceived))
        {
            if (!stable)
            {
                ActionText = "正在核对本站剩余目标";
                due = now + 350;
                return;
            }
            int perception = player.GetAttribute(PlayerAttribute.Perception);
            var unresolved = v.UnresolvedTarget(f, needed, quota, perception);
            if (unresolved != null)
            {
                ActionText = $"正在核对栏位 · {unresolved.Name}";
                if (now - lastAction < 3200) return;
                if (v.CanDeferDelivery(unresolved, f, Entries) && PointPresent(v))
                {
                    Visits.DeferDelivery(unresolved.ItemId);
                    Note($"已跳过 · {unresolved.Name} · 本次运行未找到老主顾素材栏位", EventKind.Issue,
                        SlotReport(f, perception, quota));
                    Invalidate();
                    return; // Recheck every remaining target before requesting exit.
                }
                Stop($"无法确认「{unresolved.Name}」所在栏位，已停止并保留采集窗口。请手动采集或关闭窗口后重试。",
                    detail: SlotReport(f, perception, quota));
                return;
            }
            if (d.Step == Step.Leave && needed.Count > 0)
                Note("正在核对本站剩余目标", EventKind.Detail, SlotReport(f, perception, quota));
        }
        if (d.Step is Step.Open or Step.Gather &&
            (d.Step == Step.Open || f.Slots.Any(s => s.Id == d.Id && s.Chance <= 0)) && !stable)
        {
            ActionText = d.Step == Step.Open ? "正在核对收藏品栏位和耐久" : "正在核对采集成功率";
            due = now + 250;
            return;
        }
        if (d.Step == Step.Wait)
        {
            ActionText = "正在等待采集窗口更新";
            ActionItemId = f.Masterpiece;
            return;
        }
        if (d.Step is Step.Open or Step.Gather or Step.Roll or Step.Collect && current.FreeSlots == 0 && d.Id > 19)
        { Stop("背包已满，已停止。请清理背包后重新开始。"); return; }
        if (d.Step == Step.Back && d.Reason.Length > 0 ||
            d.Step == Step.Leave && d.Reason.Length > 0 && v.Reason == null) v.Reason = d.Reason;
        if (d.Step == Step.Open && !v.Targets[d.Id].Collectable ||
            d.Step == Step.Gather && v.Targets[d.Id].Collectable)
        { Stop("采集窗口内的物品与记录不符，已停止。请关闭窗口后重试。"); return; }
        if (!PointPresent(v))
        { Stop("当前采集点已消失，已停止。请重新开始。"); return; }
        var result = window.Dispatch(gbr.AutoGather, d, job, v.Targets);
        if (!result.Sent)
        {
            uint skill = GatheringWindowAdapter.ActionId(d.Step, job);
            if (result.Status == 0)
            {
                string detail = $"{Describe(d.Step)} 提交返回失败，技能 {skill}，物品 {d.Id}，GP {Gp}，收藏价值 {f.Value}，未重发";
                if (AwaitExpiryOnRejection(v, result, now))
                {
                    Note($"“{Describe(d.Step)}”没有得到游戏回应，正在核对限时采集点是否结束。", EventKind.Issue, detail);
                    ActionText = "正在等待限时采集点关闭";
                    return;
                }
                log.Warning(detail);
                Stop($"“{Describe(d.Step)}”没有得到游戏回应，已停止。请关闭采集窗口后重新开始。", detail: detail);
                return;
            }
            // Nothing was sent. Do not consume an attempt, create a receipt or extend the deadline.
            if (v.Waiting?.Action != d || v.Waiting.Status != result.Status)
            {
                v.Waiting = new WaitingSkill(d, f, current, result.Status);
                Note($"正在等待“{Describe(d.Step)}”可用", detail: $"技能 {skill} · 状态码 {result.Status}");
            }
            ActionText = $"正在等待“{Describe(d.Step)}”可用";
            ActionItemId = d.Id;
            return;
        }
        v.Waiting = null;
        v.LastDecisionFrame = null;
        v.Planner.Sent(d);
        v.Pending = new Pending(d, f, current, now, Math.Max(1, (int)f.Slots.FirstOrDefault(s => s.Id == d.Id).Yield) + 1);
        ActionText = Describe(d.Step);
        ActionItemId = d.Id;
        lastAction = now;
        due = now + 450;
        string name = v.Targets.TryGetValue(d.Id, out var e) ? e.Name : d.Reason;
        var value = f.Masterpiece == 0 ? "" : $" · 收藏价值 {f.Value}/{f.MaxValue}";
        if (d.Step is Step.Wise or Step.Restore)
        {
            // The live gauge can update before the pending action is cleared.
            var skill = d.Step == Step.Wise ? "理智同兴" : job == GatheringJob.Miner ? "石工之理" : "农夫之智";
            ActionText = $"{skill} · 使用前耐久 {f.Integrity}/{f.Max}";
            Note(ActionText + value, EventKind.Detail);
            return;
        }
        Note($"{ActionText}{(name.Length == 0 ? "" : " · " + name)} · 耐久 {f.Integrity}/{f.Max}{value}", EventKind.Detail);
    }

    private void Settle(Visit v, long now)
    {
        if (window.Visible || window.Gathering)
        {
            if (v.Closing == null && now - v.ClosedAt <= 2000 && targets.Target is { } target && target.GameObjectId == v.ObjectId &&
                target.BaseId == v.PointId && v.Pending is { Frame.Integrity: 1 } last &&
                last.Action.Step is Step.Gather or Step.Collect or Step.Roll or Step.Refresh)
            {
                v.Planner.Revisit = true;
                Change(Phase.AtNode);
                return;
            }
            Stop("结算前采集窗口重新打开，已停止并保留本站物品。请关闭窗口后重试。");
            return;
        }
        if (window.Dialog)
        { Stop("采集结束时出现确认框，已停止并保留本站物品。请手动处理后重试。"); return; }
        if (now - since > 8000)
        { Stop("采集结束后背包状态长时间未稳定，已停止并保留本站物品。请核对背包后重试。"); return; }
        if (inventory.Capture() is not { } snapshot) { v.CanClean = false; v.StableSince = now; return; }
        if (!v.Last.Matches(snapshot)) v.StableSince = now;
        v.Observe(snapshot, notebook.IsGathered);
        RecordProgress(v);
        if (now - v.StableSince < 900 || now - v.ClosedAt < 1200) return;
        bool verified = v.AllVerified(notebook.IsGathered);
        bool unconfirmed = v.Closing?.UnconfirmedSkill == true;
        if ((!verified || unconfirmed) && now - since < 3400) return;
        if (gbr.IsRunning) { Stop("GBR 自动采集仍在运行，已停止并保留本站物品。请检查 GBR 后重试。"); return; }
        if (verified && v.Receipts.Count > 0)
        {
            discard.Begin(v.Start, snapshot, v.Receipts, v.CleanupMode(cleanup, PauseRequested),
                defer: !OneNode && requestedMode == DiscardMode.Preview && !unconfirmed && !PauseRequested);
            if (discard.Failed) { StopAfterCleanupFailure(); return; }
        }
        else if (!verified)
        {
            Diagnostics?.Write($"[核验] 背包变化符合预期 {v.CanClean} · 已尝试 {string.Join(",", v.Planner.Attempted)}" +
                $" · 已确认 {string.Join(",", v.Done)}");
            discard.ObserveBags(snapshot);
            discard.Cancel("无法确认本站背包变化，已保留本站物品。");
            if (OneNode)
            {
                Stop("单点测试结束 · 未能核实采集所得，未舍弃物品。", recordedInBag: true);
                return;
            }
            if (cleanup is DiscardMode.Safe or DiscardMode.Full)
            {
                cleanup = DiscardMode.Preview;
                Note("背包核对未通过，本次后续采集改为仅预览，不再实际舍弃。", EventKind.Issue);
            }
        }
        if (discard.Busy) Change(Phase.Cleanup);
        else Finish();
    }

    private void RecordProgress(Visit v)
    {
        foreach (uint id in v.Done)
        {
            if (!registered.Add(id)) continue;
            Invalidate();
            var item = v.Targets[id];
            if (!item.Shared || selection?.IsAchievement != true) ++GoalAdded;
            registrations.Add(item.Name);
            if (item.Hidden) ++HiddenAdded;
            if (item.Sublime) ++SublimeAdded;
            Note($"已登记 · {item.Name}", EventKind.Added);
        }
    }

    internal static bool TestPassed(DiscardMode requested, DiscardMode actual, int gained, int discarded,
        int protectedCount, bool verified, bool interrupted) =>
        verified && !interrupted && gained > 0 && requested == actual && (actual switch
        {
            DiscardMode.Preview => discarded == 0,
            DiscardMode.Full or DiscardMode.Safe => discarded == gained && protectedCount == 0,
            _ => false
        });

    private void Finish()
    {
        var v = Node!;
        int count = v.Done.Count;
        if (v.Route.Sublime is { } goal && v.Planner.RollCount > 0)
        {
            bool hasResult = v.Done.Contains(goal.Result.ItemId);
            bool verified = v.Planner.BothRollsReceived || hasResult || v.AllVerified(notebook.IsGathered);
            var outcome = v.Planner.BothRollsReceived ? "本站已取得不定性原料和升华素材" :
                hasResult ? $"已登记 {goal.Result.Name}" : verified ? "本站未升华" : "结果未确认";
            v.Reason = $"满值采集 {v.Planner.RollCount} 次 · {outcome}";
            Note(v.Reason, verified ? EventKind.Normal : EventKind.Issue);
        }
        if (count > 0)
            finished.Add(v.Route with { Targets = v.Route.Targets.Where(t => v.Done.Contains(t.ItemId)).ToArray() });
        if (OneNode)
        {
            var gained = v.Receipts.Values.Sum();
            string result = v.Route.RegisteredTest ? $"{v.Route.Anchor.Name} × {gained}" :
                $"新增登记 {count} 种";
            bool interrupted = discard.Failed || discard.SkippedBeforeSubmit;
            var actual = v.CleanupMode(cleanup, PauseRequested);
            bool verified = v.Closing?.UnconfirmedSkill != true && v.AllVerified(notebook.IsGathered);
            bool passed = TestPassed(requestedMode, actual, gained, Discarded, ProtectedCount, verified, interrupted);
            string outcome = interrupted ? $"已舍弃 {Discarded} 件 · {discard.Status}" :
                Discarded == 0 && actual == DiscardMode.Preview ? "清理仅预览，未舍弃" :
                $"已舍弃 {Discarded} 件" + (ProtectedCount > 0 ? $"，保留 {ProtectedCount} 件，原因见「记录」" : "");
            if (gained == 0 && !interrupted)
                outcome = v.Closing != null ? "限时采集点已结束" : v.HiddenAbsent ? "本站未出现目标隐藏素材" :
                    v.Reason ?? "未采到目标物品";
            Stop($"单点测试结束 · {result} · {outcome}", passed ? EventKind.Normal : EventKind.Issue, testPassed: passed);
            return;
        }
        long now = Now;
        int? gp = v.HiddenAbsent && objects.LocalPlayer is { MaxGp: > 0 } local ? (int)local.CurrentGp : null;
        var (misses, retryAt) = Visits.Complete(v, now, limit, hiddenLimit, gp, CordialService.ActiveCooldownEnd);
        if (retryAt is long until)
            Note($"暂时换站 · {v.Route.Node.Place} · 隐藏目标连续 {misses} 次未出现 · GP {gp} · 强心剂冷却剩余 {(until - now + 999) / 1000} 秒");
        else if (misses > 0)
            Note($"隐藏目标未出现 · {v.Route.Node.Place} · 连续 {misses} 次，不计入失败", EventKind.Detail);
        Note($"本站新增 {count} 种 · 本次累计 {Added} 种", count > 0 ? EventKind.Added : EventKind.Normal);
        Node = null; Current = null;
        Change(Phase.Planning, 500);
        if (PauseRequested) Hold(Now);
    }

    private static string SlotReport(Frame f, int perception, int quota) =>
        $"栏位核对 · 鉴别力 {perception} · 还需 {quota} · " + string.Join("、",
            f.Slots.Select(s => $"#{s.Id} {(s.Chance < 0 ? "?" : s.Chance + "%")}{(s.Blocked ? " 门槛不足" : !s.Selectable ? " 未就绪" : s.HasRequirement ? " 达标" : "")}"));

    private static string Describe(Step step) => step switch
    {
        Step.Open => "进入收藏品", Step.Gather => "普通采集", Step.Reveal => "眼力",
        Step.Refresh => "水晶换点", Step.Wise => "理智同兴", Step.Restore => "恢复耐久",
        Step.Refine => "慎重提纯", Step.Collect => "收藏品采集", Step.Back => "返回",
        Step.Scrutiny => "集中检查", Step.Scour => "提纯", Step.Brazen => "大胆提纯",
        Step.Roll => "满值尝试升华",
        Step.Leave => "离开", _ => "提升成功率"
    };
}
