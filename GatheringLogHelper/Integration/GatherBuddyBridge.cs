using System.Collections;
using System.Collections.Immutable;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using static GatheringLogHelper.Integration.StartupStatus;

namespace GatheringLogHelper.Integration;

internal readonly record struct LandingOptions(int? Distance, bool PreferRandom = false)
{
    internal bool OverridesGbr => Distance.HasValue;
    internal string Description => Distance is int meters
        ? $"提前降落距离 · {meters} 米" + (PreferRandom ? " · 使用 GBR 随机落点" : "")
        : "降落距离和随机落点沿用 GBR 设置";

    // GBR stores half-meter steps up to 50 m. The 0–10 slider only bounds local overrides.
    internal float NavexDistance(float original) =>
        Distance ?? (float.IsFinite(original) ? Math.Clamp(original, 0, 50) : 0);

    internal void Apply(NavigationProvider provider, Action<string, object> set)
    {
        // GBR's combined route splices independent waypoint lists. Keep one
        // GBR request for Navex, which manages both native plans itself.
        if (provider == NavigationProvider.Navex) set("LandingDistance", 0f);
        else if (Distance is int meters) set("LandingDistance", (float)meters);
        if (OverridesGbr) set("DisableRandomLandingPositions", !PreferRandom);
    }
}

/// <summary>
/// Framework-thread only. All GBR objects belong to a single loaded plugin generation.
/// The list registered with GBR starts empty and disabled. Its current target is kept
/// in memory, and only this exact list instance may be cleared or deleted.
/// </summary>
internal sealed class GatherBuddyBridge(IDalamudPluginInterface pi) : IDisposable
{
    // The compatibility probe and navigation overrides must operate on the same settings.
    internal static readonly ImmutableArray<string> DisabledOptions =
        ["DoGathering", "DoReduce", "DoMaterialize", "DoRepair", "GoHomeWhenIdle", "GoHomeWhenDone",
         "AutoRetainerMultiMode", "UseAutoHook", "DiademAutoAetherCannon", "DiademFarmCloudedNodes",
         "HonkMode", "UseFood", "UseMedicine"];
    internal static readonly ImmutableArray<string> ConsumableNames =
        ["Cordial", "Food", "Potion", "Manual", "SquadronManual", "SquadronPass"];
    private const string GatheringEnabled = "GBR 自动采集处于开启状态，无法开始。请先关闭 GBR 自动采集。";
    private const string BusyWithOtherTask = "GBR 正在为制作采集素材或交付收藏品。请先停止这些任务再开始。";
    private const string NavRebornConflict = "GBR 会优先使用 NavReborn。请先停用 NavReborn，再重新检查。";
    private Session? session;
    internal Action<string>? Trace { get; set; }
    private ICallGateSubscriber<bool>? nativeMoving, nativePlanning;
    private ICallGateSubscriber<bool>? lifestreamBusy;
    private ICallGateSubscriber<ulong>? navexPlan;
    private ICallGateSubscriber<object>? navRebornStop;
    private Func<bool>? canReplanVnav;

    // These handles stay on the original channels, including while GBR is routed to Navex.
    private string? MovementConflict(NavigationProvider owned = NavigationProvider.None)
    {
        if (session?.Router != null &&
            (navRebornStop ??= pi.GetIpcSubscriber<object>("NavReborn.Move.Stop")).HasAction)
            return NavRebornConflict;
        if (owned != NavigationProvider.Vnavmesh)
        {
            nativeMoving ??= pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
            nativePlanning ??= pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
            if (nativeMoving.HasFunction && nativeMoving.InvokeFunc() ||
                nativePlanning.HasFunction && nativePlanning.InvokeFunc())
                return "vnavmesh 正在执行其他移动任务。";
        }
        if (owned != NavigationProvider.Navex)
        {
            navexPlan ??= pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
            if (navexPlan.HasFunction && navexPlan.InvokeFunc() != 0)
                return "Navex 正在执行其他移动任务。";
        }
        return null;
    }

    private Session Current => session ?? throw new PluginMessageException("未连接 GBR，已停止。请重新检查后再开始。");
    internal object AutoGather => Current.Auto;
    public bool IsActive => session != null;
    public bool IsRunning => session is { OwnsRun: true, Enabled: true };
    public bool CanPark => session is { Busy: false };
    internal NavigationControl? Recovery => session is { OwnsRun: true } s ? s.Recovery : null;
    public string Status => session == null ? "未连接 GBR" : session.Busy ? "正在等待 GBR 完成操作" :
        IsRunning ? (string)Read(AutoGather, "AutoStatus") : "已暂停";

    // Keep the approach inside the current GBR run so cancellation, zoning and
    // the handoff to Lifestream use the same owner as the rest of the route.
    internal bool ApproachCrystal(Vector3 position, Vector3 crystal, int attempt, long now, out string result)
    {
        result = "等待移动或中转任务结束";
        if (Recovery is not { } control || !CanPark || !control.CanApproach(crystal) ||
            ReadLifestreamBusy() != false) return false;
        if (!control.MovementPending)
        {
            if (MovementConflict() != null) return false;
            var navex = Current.Navex;
            var mesh = navex == null
                ? pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint") : null;
            Vector3? Nearest(Vector3 p) => navex != null ? navex.Nearest(p, 1.5f, 3) :
                mesh?.HasFunction == true ? mesh.InvokeFunc(p, 1.5f, 3) : null;
            if (RecoveryMovement.FindCrystalGround(position, crystal, attempt, Nearest) is { } floor &&
                control.TryRouteToCrystal(crystal, floor) is bool accepted)
            {
                Trace?.Invoke($"[中转] 地面目标 {floor} · 距水晶 {Vector3.Distance(floor, crystal):0.0} 米 · 已接收 {accepted}");
                result = accepted ? "正在前往水晶旁的地面" : "GBR 暂未接收靠近路线";
                return accepted;
            }
        }
        if (Vector3.Distance(position, crystal) > Core.IdyllshireTransferWatch.ApproachRadius)
        {
            result = "水晶旁暂无可用的地面路线";
            return false;
        }
        if (RecoveryMovement.ApproachCrystal(position, crystal) is not { } step)
        {
            result = "未找到可走地面，短步检查未通过";
            return false;
        }
        bool sent = control.Approach(crystal, step, now);
        result = sent ? "向水晶靠近一步" : "短步移动不可用";
        return sent;
    }

    // Registration and metadata only. Do not call into GBR during an active run.
    public StartupStatus InspectDependencies() => InspectBridge(Current.Selection, out _, out _);

    private ICallGateSubscriber<bool> LifestreamBusy =>
        lifestreamBusy ??= pi.GetIpcSubscriber<bool>("Lifestream.IsBusy");

    private ICallGateSubscriber<string, bool> CanVisitSameDC =>
        pi.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC");
    private ICallGateSubscriber<string, bool, string?, bool, int?, bool?, bool?, object> WorldTransfer =>
        pi.GetIpcSubscriber<string, bool, string?, bool, int?, bool?, bool?, object>("Lifestream.TPAndChangeWorld");

    // World travel and the local aethernet use separate Lifestream interfaces.
    internal bool HomeWorldAvailable(DependencyState lifestream) =>
        CheckInterfaces(lifestream, () => LifestreamBusy.HasFunction && CanVisitSameDC.HasFunction &&
            WorldTransfer.HasAction) == DependencyState.Ready;

    // A provider can unload between the registration check and the call.
    // Never interpret an unreadable queue as permission to dispatch again.
    internal bool? ReadLifestreamBusy()
    {
        try { return LifestreamBusy.HasFunction ? LifestreamBusy.InvokeFunc() : null; }
        catch (Exception) { return null; }
    }

    // Explicitly select the same-DC workflow. Disable secondary teleports so
    // Lifestream cannot send the player elsewhere just as gathering starts.
    internal void RequestHomeWorld(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || ReadLifestreamBusy() != false)
            throw new PluginMessageException("无法确认原服或 Lifestream 空闲状态，已停止。");
        try
        {
            var canVisit = CanVisitSameDC;
            var travel = WorldTransfer;
            if (!canVisit.HasFunction || !travel.HasAction)
                throw new PluginMessageException("Lifestream 回服接口不可用，请手动回到原服。");
            if (!canVisit.InvokeFunc(name))
                throw new PluginMessageException("Lifestream 暂时无法在当前大区返回原服，请手动回服。");
            travel.InvokeAction(name, false, null, true, null, false, false);
        }
        catch (Exception ex) when (ex is not PluginMessageException)
        {
            throw new PluginMessageException("无法确认回服请求，采集已停止。请检查 Lifestream。", ex);
        }
    }

    private StartupStatus InspectRegistration(NavigationProvider preferred, out IExposedPlugin? installed)
    {
        StartupStatus status;
        try { status = CheckPlugins(pi.InstalledPlugins, out installed); }
        catch (Exception ex)
        {
            installed = null;
            return Pending.CheckFailed("前置插件检查", ex);
        }
        // A mesh still building for the current map is fine. Only check that the plugin exposes its API.
        var native = CheckInterfaces(status.Vnavmesh, () =>
            pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").HasFunction &&
            pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").HasFunction &&
            pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop").HasAction);
        var navex = CheckInterfaces(status.Navex, () => new NavexIpc(pi).Registered);
        return status.WithNavigation(native, navex, preferred, inSession: session != null) with
        {
            HomeWorldAvailable = HomeWorldAvailable(status.Lifestream),
            Lifestream = CheckInterfaces(status.Lifestream, () =>
                LifestreamBusy.HasFunction &&
                pi.GetIpcSubscriber<string, bool>("Lifestream.AethernetTeleport").HasFunction)
        };
    }

    internal static DependencyState CheckInterfaces(DependencyState state, Func<bool> registered)
    {
        if (state != DependencyState.Ready) return state;
        try { return registered() ? state : DependencyState.InterfaceUnavailable; }
        catch (Exception) { return DependencyState.InterfaceUnavailable; } // Recheck after a provider reloads.
    }

    // Only inspect GBR's idle state before taking control, never during our own run.
    public StartupStatus Inspect(NavigationProvider preferred) => Inspect(preferred, out _, out _);

    private StartupStatus InspectBridge(NavigationProvider preferred, out Assembly? assembly, out IExposedPlugin? installed)
    {
        assembly = null;
        var status = InspectRegistration(preferred, out installed);
        if (status.GbrIssue != null) return status;
        try
        {
            // Filter before looking up contexts. Enumerating every context's assemblies separately
            // scans the entire process once per plugin. Ignore old, unloading generations.
            var loaded = AppDomain.CurrentDomain.GetAssemblies().Where(a =>
                a.FullName?.StartsWith(PluginName + ",", StringComparison.OrdinalIgnoreCase) == true &&
                AssemblyLoadContext.All.Contains(AssemblyLoadContext.GetLoadContext(a))).ToArray();
            if (loaded.Length != 1)
                return status with { GbrIssue = loaded.Length == 0 ? "正在等待 GBR 加载" :
                    "GatherBuddy Reborn 重复加载，无法开始。请在 Dalamud 中重新加载 GBR 后重试。" };
            assembly = loaded[0];
            if (session != null && !session.Matches(assembly))
                return status with { GbrIssue = "GBR 已更新或重新加载，已停止。请重新开始。" };
            var version = assembly.GetName().Version;
            var report = GbrCompatibility.Check(assembly);
            if (report.Issue != null)
                return status.Incompatible(version, report.Issue);
            // GBR's router would otherwise send even Path.Stop to NavReborn first.
            bool routed = NavexBridge.HasRouter(assembly);
            if (routed && pi.InstalledPlugins.Any(p => p.IsLoaded &&
                string.Equals(p.InternalName, "NavReborn", StringComparison.OrdinalIgnoreCase)))
                return status with { Conflict = NavRebornConflict };
            if (status.Navex == DependencyState.Ready &&
                (report.NavexIssue != null || session?.Navex?.Bound != true && !NavexBridge.Available(pi, routed)))
            {
                status = status.WithNavigation(status.Vnavmesh, DependencyState.InterfaceUnavailable, preferred,
                    inSession: session != null);
            }
            if (status.Provider == NavigationProvider.Vnavmesh && status.Navex == DependencyState.Ready)
            {
                bool adapter = AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                    a.FullName?.StartsWith("vnavmesh,", StringComparison.OrdinalIgnoreCase) == true &&
                    AssemblyLoadContext.All.Contains(AssemblyLoadContext.GetLoadContext(a)) &&
                    a.GetType("NavexBridge.Plugin") != null);
                status = status with { VnavmeshOnNavex = adapter };
            }
            if (session != null && status.Ready && status.Engine != session.Provider)
                return status with { Conflict = "导航插件已切换，请重新检查后再开始。" };
            if (!pi.GetIpcSubscriber<bool>(PluginName + ".IsAutoGatherEnabled").HasFunction ||
                !pi.GetIpcSubscriber<bool, object>(PluginName + ".SetAutoGatherEnabled").HasAction)
                return status with { GbrIssue = $"GBR（{version}）自动采集暂时无法使用，请稍候。",
                    GbrCompatibility = $"{version} · 正在等待自动采集",
                    DebugDetail = $"GBR {version} IPC · IsAutoGatherEnabled 或 SetAutoGatherEnabled 尚未就绪" };
            return status with { GbrCompatibility = $"{version} · 兼容",
                DebugDetail = $"GBR {version} · {report.CheckedMembers} 项通过 · {status.NavigationSummary}" +
                    (report.NavexIssue == null ? "" : $" · Navex · {report.NavexIssue}"),
                RecoveryIssue = report.RecoveryIssue };
        }
        catch (Exception ex)
        {
            return status.CheckFailed("GBR 兼容性检查", ex);
        }
    }

    private StartupStatus Inspect(NavigationProvider preferred, out Assembly? assembly, out IExposedPlugin? installed)
    {
        var status = InspectBridge(preferred, out assembly, out installed);
        if (!status.Ready) return status;
        try
        {
            var root = assembly!.GetType("GatherBuddy.GatherBuddy", true)!;
            var auto = Read(root, "AutoGather");
            if ((bool)Read(auto, "Enabled"))
                return status with { Conflict = GatheringEnabled };
            if ((bool)Read(Read(auto, "TaskManager"), "IsBusy"))
                return status with { Conflict = "GBR 正在执行其他任务，请等待其结束后再开始。" };
            if (RunningOtherTask(root))
                return status with { Conflict = BusyWithOtherTask };
            if (MovementConflict() is { } conflict)
                return status with { Conflict = conflict };
            var manager = Field(Field(auto, "_plugin"), "AutoGatherListsManager");
            foreach (var entry in (IEnumerable)Read(manager, "Lists"))
                if ((bool)Read(entry, "Enabled"))
                    return status with { Conflict = $"GBR 清单「{Read(entry, "Name")}」处于启用状态，无法开始。请先停用该清单。" };
            return status;
        }
        catch (Exception ex)
        {
            // A load or unload can occur between the plugin enumeration and the read.
            return status.CheckFailed("GBR 状态检查", ex);
        }
    }

    private static bool RunningOtherTask(Type root) =>
        root.Assembly.GetType("GatherBuddy.Crafting.CraftingGatherBridge", true)!
            .GetMethod("GetTemporaryGatherList", Flags)!.Invoke(null, null) != null ||
        (bool)Read(Read(root, "CollectableManager"), "IsRunning");

    public StartupStatus TryStart(Func<StartupStatus, bool> validateRoutes, NavigationProvider preferred, LandingOptions landing)
    {
        if (session != null) throw new PluginMessageException("GLH 已连接 GBR，无法重复启动。请先停止当前任务。");
        // A click may have been queued just before another plugin was disabled.
        var status = Inspect(preferred, out var assembly, out var installed);
        if (!status.Ready || !validateRoutes(status)) return status;
        if (landing.OverridesGbr && GbrCompatibility.Check(assembly!).LandingIssue is { } issue)
            return status with { Conflict = "当前 GBR 不支持自定义提前降落距离，请勾选「沿用 GBR 设置」后重试。",
                DebugDetail = $"GBR 提前降落距离 · {issue}" };

        var candidate = new Session(assembly!, installed!, status.Engine == NavigationProvider.Navex
            ? new NavexBridge(pi, new NavexIpc(pi), assembly!, Trace) : null, landing, status.Provider, Trace);
        candidate.VerifyIdle();
        if (pi.GetIpcSubscriber<bool>(PluginName + ".IsAutoGatherEnabled").InvokeFunc())
            return status with { Conflict = GatheringEnabled };
        session = candidate;
        Guard(() =>
        {
            candidate.Register();
            candidate.Verify();
        });
        return status;
    }

    /// <param name="itemId">Item.RowId, not GatheringItem.RowId.</param>
    /// <param name="quantity">Additional units. GBR compares against total owned.</param>
    /// <param name="baseId">Preferred GatheringPointBase.RowId, or 0 for automatic selection.</param>
    public void Navigate(uint itemId, uint quantity, uint baseId) => Guard(() =>
    {
        var s = Current;
        s.Verify();
        if (s.Busy)
            throw new PluginMessageException("GBR 尚未完成当前任务，无法前往下一站，已停止。请等待任务结束后重新开始。");
        if (s.OwnsRun)
            s.Park();
        s.VerifyIdle();
        if (MovementConflict() is { } conflict) throw new PluginMessageException(conflict);
        // GBR's own Enabled setter switches these off even for MIN/BTN.
        if (pi.InstalledPlugins.Any(p => p.InternalName == "AutoHook" && p.IsLoaded) &&
            (pi.GetIpcSubscriber<bool>("AutoHook.GetPluginState").InvokeFunc() ||
             pi.GetIpcSubscriber<bool>("AutoHook.GetAutoStartFishing").InvokeFunc()))
            throw new PluginMessageException("AutoHook 自动钓鱼已开启，采集已停止。请关闭自动钓鱼和自动开始钓鱼后重试。");
        s.Prepare(itemId, quantity, baseId);
        s.Verify();
        s.OwnsRun = true;
        pi.GetIpcSubscriber<bool, object>(PluginName + ".SetAutoGatherEnabled").InvokeAction(true);
        if (!s.Enabled)
            throw new PluginMessageException("GBR 无法开始前往采集点，已停止。请检查目标、装备和鉴别力后重试。");
        s.Verify();
    });

    public void CheckSession(bool allowNavexLanding) => Guard(() =>
    {
        var s = Current;
        s.Verify();
        if (s.OwnsRun && MovementConflict(s.Provider) is { } conflict)
            throw new PluginMessageException(conflict);
        if (s.OwnsRun && s.Navex != null)
            s.Navex.Tick(s.Enabled ? (Vector3)Read(s.Auto, "CurrentDestination") : default,
                allowNavexLanding ? s.LandingDistance : 0);
    });

    public void CheckIdle() => Guard(Current.VerifyIdle);

    // GBR can consume a freshly planned path on the next frame. Inspect only
    // our own in-zone vnavmesh flight before the normal 100 ms controller tick.
    internal bool WatchingVnavLanding => session is { OwnsRun: true, NativeLanding: not null };

    internal void CheckVnavLanding(Vector3 player)
    {
        if (session is { OwnsRun: true, NativeLanding: { } vnav } s && s.Installed)
            vnav.Tick(s.LandingDistance, player, canReplanVnav ??= CanReplanVnav);
    }

    private bool CanReplanVnav() => session is { OwnsRun: true, NativeLanding: not null } s &&
        MovementConflict() == null && s.CanReplan();

    public void Park(IGameObject? point = null) => Guard(() =>
    {
        var s = Current;
        s.Verify();
        if (s.Busy)
            throw new PluginMessageException("GBR 仍在操作采集点，已停止。请等待操作结束后重新开始。");
        if (point != null)
            s.RecordVisit(point);
        s.Park();
        s.Verify();
    });

    // Cancel only the navigation task that this session owns, even if GBR is still waiting
    // for a vanished point. Park verifies the task queue drained before it clears the list.
    public void CancelNavigation() => Guard(() =>
    {
        var s = Current;
        s.Verify();
        if (!s.OwnsRun) throw new PluginMessageException("插件已失去对移动的控制，已停止。请检查 GBR 状态后重新开始。");
        s.Park();
        s.Verify();
    });

    public void Stop()
    {
        var s = session;
        session = null;
        s?.Close();
    }

    public void Dispose() => Stop();

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            // Only GLH-authored messages are suitable for the status bar. Keep
            // both the initial error and any restore failure for diagnostics.
            try { Stop(); }
            catch (Exception cleanup)
            {
                throw new PluginMessageException("无法恢复 GBR 设置，已停止。请检查 GBR 清单和设置后重试。",
                    new AggregateException(ex, cleanup));
            }
            if (ex is PluginMessageException) throw;
            throw new PluginMessageException("GBR 操作出错，已停止。请重新检查后再开始，详细原因见调试日志。", ex);
        }
    }

    // Borrow only the current session's short-lived GBR steering action. It
    // already stops itself after one second, even if GLH stops receiving frames.
    internal sealed class NavigationControl(object auto, NavexBridge? navex = null)
    {
        private readonly object unstuck = Field(auto, "_advancedUnstuck");
        private Vector3? steering;
        private long releaseAt;

        internal bool MovementPending => steering != null || (bool)Read(auto, "IsPathGenerating") ||
            (bool)Read(unstuck, "IsRunning") || (bool)Read(auto, "IsPathing");

        private bool CanSteer => steering == null && (bool)Read(auto, "Enabled") && !(bool)Read(auto, "Waiting") &&
            !(bool)Read(auto, "IsPathGenerating") && !(bool)Read(unstuck, "IsRunning");

        internal bool PathActive(Vector3 position)
        {
            if (!CanSteer || !(bool)Read(auto, "IsPathing")) return false;
            var destination = (Vector3)Read(auto, "CurrentDestination");
            float distance = Vector3.DistanceSquared(position, destination);
            return destination != default && float.IsFinite(distance) && distance > 4;
        }

        internal bool Steer(Vector3 position, Vector3 goal, long now)
        {
            if (!PathActive(position)) return false;
            return StartSteering(goal, now, stopPath: true);
        }

        // GBR may have already stopped at the edge of the interaction range.
        // Never cancel a path to a different destination or stop an idle provider.
        internal bool CanApproach(Vector3 crystal) => CanSteer && (!(bool)Read(auto, "IsPathing") ||
            Vector3.DistanceSquared((Vector3)Read(auto, "CurrentDestination"), crystal) < .25f);

        internal static MethodInfo? CrystalNavigationMethod(Type owner)
        {
            var method = owner.GetMethod("Navigate", BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.ExactBinding,
                [typeof(Vector3), typeof(bool), typeof(bool), typeof(uint?), typeof(bool)]);
            return method is { IsGenericMethod: false } && method.ReturnType == typeof(void) ? method : null;
        }

        // null means no call was made. A rejected call may have queued a mount,
        // so do not issue a second movement command in the same frame.
        internal bool? TryRouteToCrystal(Vector3 crystal, Vector3 ground)
        {
            if (!CanApproach(crystal) || MovementPending ||
                CrystalNavigationMethod(auto.GetType()) is not { } navigate) return null;
            navigate.Invoke(auto, [ground, false, true, null, false]);
            return (Vector3)Read(auto, "CurrentDestination") == ground &&
                ((bool)Read(auto, "IsPathGenerating") || (bool)Read(auto, "IsPathing"));
        }

        internal bool Approach(Vector3 crystal, Vector3 goal, long now) =>
            CanApproach(crystal) && StartSteering(goal, now, (bool)Read(auto, "IsPathing"));

        private bool StartSteering(Vector3 goal, long now, bool stopPath)
        {
            var controller = Field(unstuck, "_movementController");
            var desired = controller.GetType().GetField("DesiredPosition", Flags)!;
            if (stopPath)
            {
                // Stop only GBR's current leg. Its task loop replans after the burst.
                Call(auto, "StopNavigation");
                navex?.Cancel();
            }
            try
            {
                Call(unstuck, "Force");
                if (!(bool)Read(unstuck, "IsRunning")) return false;
                // Replace GBR's random direction before the next movement update.
                desired.SetValue(controller, goal);
                steering = goal;
                releaseAt = now + 600;
                return true;
            }
            catch
            {
                if ((bool)Read(unstuck, "IsRunning")) Call(unstuck, "Stop");
                throw;
            }
        }

        internal void Release(long now = long.MaxValue)
        {
            if (steering is not { } expected || now < releaseAt) return;
            steering = null;
            if ((bool)Read(unstuck, "IsRunning") &&
                (Vector3)Field(Field(unstuck, "_movementController"), "DesiredPosition") == expected)
                Call(unstuck, "Stop");
        }
    }

    private sealed class Session
    {
        private readonly IExposedPlugin installed;
        private readonly Type root;
        private readonly object plugin;
        private readonly object manager;
        private readonly object list;
        private readonly object config;
        private readonly object options;
        private readonly object pluginUI;
        private readonly AssemblyLoadContext context;
        private readonly List<uint> recentPoints = [];
        private readonly List<(object Owner, PropertyInfo Property, object Original, object Temporary)> overrides = [];
        private object? target;
        private object? preferred;
        private uint goal;
        private bool registered;
        private nint restoreQuickGather;
        public object Auto { get; }
        public NavexBridge? Navex { get; }
        private LandingOptions Landing { get; }
        public float LandingDistance { get; private set; }
        public VnavLanding? NativeLanding { get; }
        public NavigationProvider Selection { get; }
        public bool Installed => installed.IsLoaded;
        public NavexBridge.Backend? Router { get; }
        public NavigationProvider Provider => Navex == null ? NavigationProvider.Vnavmesh : NavigationProvider.Navex;
        public NavigationControl? Recovery { get; }
        public bool OwnsRun { get; set; }
        public bool Enabled => (bool)Read(Auto, "Enabled");
        public bool Busy => (bool)Read(Read(Auto, "TaskManager"), "IsBusy");
        public bool Matches(Assembly assembly) => ReferenceEquals(assembly, root.Assembly);

        public Session(Assembly assembly, IExposedPlugin installed, NavexBridge? navex, LandingOptions landing,
            NavigationProvider selection, Action<string>? trace)
        {
            this.installed = installed;
            Navex = navex;
            Landing = landing;
            Selection = selection;
            context = AssemblyLoadContext.GetLoadContext(assembly)!;
            root = assembly.GetType("GatherBuddy.GatherBuddy", true)!;
            Auto = Read(root, "AutoGather");
            // GBR can also correct a fixed standing position when randomization is off.
            if (navex == null && landing.Distance is > 0)
                NativeLanding = VnavLanding.Create(Auto, trace);
            var report = GbrCompatibility.Check(assembly);
            if (report.NavexIssue == null) Router = navex?.Router ?? NavexBridge.GetBackend(assembly);
            if (report.RecoveryIssue == null)
                Recovery = new NavigationControl(Auto, navex);
            plugin = Field(Auto, "_plugin");
            manager = Field(plugin, "AutoGatherListsManager");
            config = Read(root, "Config");
            options = Read(config, "AutoGatherConfig");
            pluginUI = Field(plugin, "Interface");
            list = Activator.CreateInstance(assembly.GetType("GatherBuddy.AutoGather.Lists.AutoGatherList", true)!)!;
            Property(list, "Name").SetValue(list, $"GLH-{Guid.NewGuid():N}");
            Property(list, "Description").SetValue(list, "GLH 临时导航清单，结束后自动移除。");
        }

        public bool CanReplan()
        {
            if (!OwnsRun || !Enabled || Busy || target == null || RunningOtherTask(root)) return false;
            Verify();
            return true;
        }

        public void VerifyIdle()
        {
            if (Enabled || Busy)
                throw new PluginMessageException("GBR 正在运行或有待处理任务，无法继续。请先停止 GBR 任务后重试。");
            if (RunningOtherTask(root))
                throw new PluginMessageException(BusyWithOtherTask);
            Verify();
        }

        public void Register()
        {
            // AddList serializes the manager. Never register a populated/enabled list.
            registered = true;
            Call(manager, "AddList", list, null);
        }

        private bool SameInstance() => installed.IsLoaded && AssemblyLoadContext.All.Contains(context) &&
            ReferenceEquals(Auto, Read(root, "AutoGather")) && ReferenceEquals(plugin, Field(Auto, "_plugin")) &&
            ReferenceEquals(manager, Field(plugin, "AutoGatherListsManager")) &&
            ReferenceEquals(pluginUI, Field(plugin, "Interface"));

        public void Verify()
        {
            if (!SameInstance() || !ReferenceEquals(config, Read(root, "Config")) ||
                !ReferenceEquals(options, Read(config, "AutoGatherConfig")))
                throw new PluginMessageException("GBR 已卸载、重新加载或更换配置，已停止。请重新检查后再开始。");
            bool found = false;
            foreach (var entry in (IEnumerable)Read(manager, "Lists"))
            {
                if (ReferenceEquals(entry, list)) found = true;
                else if ((bool)Read(entry, "Enabled"))
                    throw new PluginMessageException("GBR 中还有其他清单启用，无法继续。请停用其他清单（含后备清单）后重试。");
            }
            if (found != registered || (!OwnsRun && Enabled))
                throw new PluginMessageException("GBR 清单或自动采集开关已更改，已停止。请确认 GBR 状态后重新开始。");
            if ((bool)Read(list, "Fallback") || (bool)Read(list, "RemoveCompletedItems") ||
                (bool)Read(list, "Enabled") != (target != null) || ((IList)Read(manager, "FallbackItems")).Count != 0)
                throw new PluginMessageException("GBR 临时清单状态异常，已停止。请检查 GBR 清单后重试。");
            var items = (IList)Read(list, "Items");
            var active = (IList)Read(manager, "ActiveItems");
            if (items.Count != (target == null ? 0 : 1) || active.Count != items.Count ||
                (target != null && (!ReferenceEquals(items[0], target) || active[0] is not ITuple pair ||
                    !ReferenceEquals(pair[0], target) || (uint)pair[1]! != goal ||
                    !ReferenceEquals(((IDictionary)Read(list, "PreferredLocations"))[target], preferred))))
                throw new PluginMessageException("GBR 目标与当前路线不一致，已停止。请重新开始。");
            foreach (var (owner, property, _, temporary) in overrides)
                if (!Equals(property.GetValue(owner), temporary))
                    throw new PluginMessageException("GBR 采集设置已更改，已停止。请确认设置后重新开始。",
                        new InvalidOperationException($"GBR 的 {property.Name} 已被修改。"));
        }

        public unsafe void Prepare(uint itemId, uint quantity, uint baseId)
        {
            Navex?.Bind();
            var gatherables = (IDictionary)Read(Read(root, "GameData"), "Gatherables");
            var item = gatherables[itemId] ?? throw new PluginMessageException(
                "GBR 未收录当前物品，已停止。请更新 GBR 或跳过该物品后重试。",
                new InvalidOperationException($"GBR 未收录物品 {itemId}。"));
            if (baseId != 0)
                preferred = ((IEnumerable)Read(item, "NodeList")).Cast<object>()
                    .FirstOrDefault(n => (uint)Read(n, "Id") == baseId)
                    ?? throw new PluginMessageException("GBR 不支持在本站采集目标物品，已停止。请更新 GBR 或跳过此站后重试。",
                        new InvalidOperationException($"GBR 不支持在采集点 {baseId} 采集 {itemId}。"));

            var ext = root.Assembly.GetType("GatherBuddy.AutoGather.Extensions.GatherableExtensions", true)!;
            var gatherable = item.GetType().Assembly.GetType("GatherBuddy.Interfaces.IGatherable", true)!;
            int count = (int)TotalCountMethod(ext, gatherable)!.Invoke(null, [item])!;
            if (count < 0 || quantity == 0 || (long)count + quantity > 999999)
                throw new PluginMessageException("GBR 库存或目标数量超出有效范围，已停止。请核对库存后重试。");
            goal = (uint)count + quantity;
            if (!(bool)Call(list, "Add", item, goal)! ||
                (preferred != null && !(bool)Call(list, "SetPreferredLocation", item, preferred)!))
                throw new PluginMessageException("GBR 无法设置此站为目标，已停止。请检查 GBR 清单后重试。");
            target = item;
            Property(list, "Enabled").SetValue(list, true);
            Call(manager, "SetActiveItems", false);
            var visited = (List<uint>)Field(Auto, "VisitedNodes");
            if (visited.Count == 0)
                visited.AddRange(recentPoints);

            // DoGathering only gates the window. Idle/done paths can independently
            // use items, turn in collectibles or go home even before the first node.
            foreach (var name in DisabledOptions)
                Override(options, name, false);
            Override(options, "UseNavigation", true);
            // Capture this leg's native distance before disabling GBR's combined routing.
            if (Navex != null || NativeLanding != null)
                LandingDistance = Landing.NavexDistance((float)Read(options, "LandingDistance"));
            Landing.Apply(Provider, (name, value) => Override(options, name, value));
            if (Navex != null)
                Override(options, "MoveWhileMounting", false);
            // Give the three ordered attempts priority over GBR's default random
            // movement. Restore the user's threshold with the other overrides.
            if (Recovery != null && (float)Read(options, "NavResetThreshold") < 30f)
                Override(options, "NavResetThreshold", 30f);
            Override(Read(config, "CollectableConfig"), "AutoTurnInCollectables", false);
            foreach (var preset in (IEnumerable)Read(pluginUI, "GatherActionsPresets"))
            {
                Override(preset, "GatherableMinGP", 0);
                Override(preset, "CollectableMinGP", 0);
                var consumables = Read(preset, "Consumables");
                foreach (var name in ConsumableNames)
                    Override(Read(consumables, name), "Enabled", false);
            }
            var module = RaptureAtkModule.Instance();
            if (module != null && module->QuickGatheringEnabled)
                restoreQuickGather = (nint)module;
        }

        // GBR normally records visits after the window closes. We relinquish its
        // navigator on arrival, so replicate that step while the target is valid.
        public void RecordVisit(IGameObject point)
        {
            if (!OwnsRun || target == null || point.ObjectKind != ObjectKind.GatheringPoint) return;
            uint pointId = point.BaseId;
            var node = ((IEnumerable)Read(target, "NodeList")).Cast<object>()
                .FirstOrDefault(n => ((IDictionary)Read(n, "WorldPositions")).Contains(pointId));
            if (node == null) return;

            Call(Field(Auto, "_activeItemList"), "MarkVisited", point);
            int size = ((IDictionary)Read(node, "WorldPositions")).Count;
            if (Convert.ToInt32(Read(node, "NodeType")) is not (0 or 2) || size <= 2) return;
            // GBR's regular/ephemeral point ring remembers two or four world IDs.
            if (recentPoints.LastOrDefault() != pointId)
                recentPoints.Add(pointId);
            while (recentPoints.Count > (size > 4 ? 4 : 2))
                recentPoints.RemoveAt(0);
        }

        private void Override(object owner, string name, object value)
        {
            var property = Property(owner, name);
            var previous = property.GetValue(owner)!;
            overrides.Add((owner, property, previous, value));
            if (!Equals(previous, value)) property.SetValue(owner, value);
        }

        public void Park()
        {
            if (OwnsRun)
            {
                Recovery?.Release();
                // Use the captured object for shutdown, never a new IPC provider after reload.
                if (Enabled)
                {
                    void Disable() => Property(Auto, "Enabled").SetValue(Auto, false);
                    if (Router != null) Router.Disable(Disable);
                    else Disable();
                }
                if (Enabled || Busy)
                    throw new PluginMessageException("GBR 尚未完全停止，已停止采集。请确认 GBR 停止后重试。");
                // Enabled=false resets ActiveItemList but leaves this per-node cache.
                var current = Auto.GetType().GetField("_currentGatherTarget", Flags)!;
                if (current.GetValue(Auto) is { } node && ReferenceEquals(Property(node, "Item").GetValue(node), target))
                    current.SetValue(Auto, null);
                OwnsRun = false;
            }
            Navex?.Unbind();
            if (target != null)
            {
                Property(list, "Enabled").SetValue(list, false);
                Call(list, "RemoveAt", 0);
                target = preferred = null;
                Call(manager, "SetActiveItems", false);
            }
            Restore();
        }

        private void Restore()
        {
            for (int i = overrides.Count - 1; i >= 0; --i)
            {
                var (owner, property, previous, temporary) = overrides[i];
                if (!Equals(previous, temporary) && Equals(property.GetValue(owner), temporary))
                    property.SetValue(owner, previous);
            }
            overrides.Clear();
        }

        public unsafe void Close()
        {
            try
            {
                if (!SameInstance())
                    throw new PluginMessageException("GBR 已重新加载，无法确认临时清单状态，已停止。请检查并清理 GBR 中的 GLH 清单后重试。");
                try { Park(); }
                finally
                {
                    if (registered)
                        Call(manager, "DeleteList", list);
                }
            }
            finally
            {
                try { Navex?.Unbind(); }
                finally
                {
                    Restore();
                    if (restoreQuickGather != 0 && (nint)RaptureAtkModule.Instance() == restoreQuickGather)
                        ((RaptureAtkModule*)restoreQuickGather)->QuickGatheringEnabled = true;
                }
            }
        }
    }

    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    // GBR also exposes a two-argument overload for explicitly choosing retainer inventory.
    internal static MethodInfo? TotalCountMethod(Type extensions, Type gatherable) =>
        extensions.GetMethod("GetTotalCount", BindingFlags.Static | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.ExactBinding, [gatherable]);

    private static PropertyInfo Property(object obj, string name) =>
        (obj as Type ?? obj.GetType()).GetProperty(name, Flags) ?? throw new MissingMemberException(name);

    private static object Read(object obj, string name) =>
        Property(obj, name).GetValue(obj is Type ? null : obj) ?? throw new PluginMessageException(
            "无法读取 GBR 状态。请等待 GBR 加载完成后重新检查。", new InvalidOperationException($"GBR 未初始化 {name}。"));

    private static object Field(object obj, string name) =>
        obj.GetType().GetField(name, Flags)?.GetValue(obj) ?? throw new MissingFieldException(name);

    private static object? Call(object obj, string method, params object?[] args) =>
        ((obj as Type ?? obj.GetType()).GetMethod(method, Flags) ?? throw new MissingMethodException(method))
            .Invoke(obj is Type ? null : obj, args);
}
