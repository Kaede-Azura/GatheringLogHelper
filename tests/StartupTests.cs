using Dalamud.Plugin;
using Dalamud.Plugin.Internal.Types.Manifest;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using GatheringLogHelper.UI;

namespace GatheringLogHelper.Tests;

internal static class StartupTests
{
    private sealed class Stub(string id, bool loaded = true, Version? version = null,
        string displayName = "Display name") : IExposedPlugin
    {
        public string InternalName => id;
        public string Name => displayName;
        public bool IsLoaded => loaded;
        public Version Version => version ?? new Version(7, 5, 0, 3);
        public bool IsOutdated => false;
        public bool IsTesting => false;
        public bool IsOrphaned => false;
        public bool IsDecommissioned => false;
        public bool IsBanned => false;
        public bool IsDev => false;
        public bool IsThirdParty => true;
        public bool HasMainUi => false;
        public bool HasConfigUi => false;
        public ILocalPluginManifest Manifest => throw new NotSupportedException();
        public void OpenMainUi() => throw new NotSupportedException();
        public void OpenConfigUi() => throw new NotSupportedException();
    }

    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"Startup: {label}");
            count++;
        }

        const string id = "GatherBuddyReborn";
        var gbr = new Stub(id);
        var disabled = new Stub(id, false);
        var old = new Stub(id, version: new Version(7, 5, 0, 2));
        var newer = new Stub(id, version: new Version(7, 5, 0, 4));
        var nav = new Stub("vnavmesh", version: new Version(1, 0));
        var navOff = new Stub("VNavMesh", false);
        var navex = new Stub("Navex", version: new Version(1, 0, 3, 0));
        var navexOff = new Stub("NAVEX", false);
        var life = new Stub("Lifestream", version: new Version(1, 0));
        var lifeOff = new Stub("LifeStream", false);
        void RejectGbr(string label, params IExposedPlugin[] plugins)
        {
            var status = StartupStatus.CheckPlugins(plugins, out var found);
            Check(found == null && !status.Ready && !string.IsNullOrEmpty(status.GbrIssue) &&
                  status.Reason == status.GbrIssue, label);
        }
        RejectGbr("not installed", nav);
        RejectGbr("installed but disabled", nav, disabled);
        RejectGbr("duplicate loaded copies", nav, gbr, new Stub(id));
        RejectGbr("same newer version loaded twice", nav, newer, new Stub(id, version: newer.Version));
        RejectGbr("current and older versions loaded together", nav, gbr, old);
        RejectGbr("old and new versions loaded together", nav, old, newer);
        RejectGbr("disabled newer version only", nav, new Stub(id, false, newer.Version));
        RejectGbr("GBR display name alone does not identify the plugin", nav, new Stub("GatherBuddy", displayName: id));

        foreach (var candidate in new[] { old, newer })
        {
            var detected = StartupStatus.CheckPlugins([disabled, candidate, nav], out var found, NavigationProvider.Vnavmesh);
            Check(detected.Ready && detected.GbrIssue == null && detected.GbrCompatibility == null &&
                  ReferenceEquals(found, candidate), $"pass GBR {candidate.Version} to the bridge for inspection");
            var inspected = detected with { GbrCompatibility = $"{candidate.Version} · 兼容" };
            Check(inspected.Ready && inspected.Reason == null && inspected.GbrCompatibility != null,
                "compatibility details alone do not block startup");
            var blocked = inspected with { GbrIssue = "自动采集暂时无法使用" };
            Check(!blocked.Ready && blocked.Reason == blocked.GbrIssue &&
                  blocked.GbrCompatibility == inspected.GbrCompatibility, "bridge failure blocks startup despite version details");
            const string member = "AutoGather.Enabled";
            var incompatible = detected.Incompatible(candidate.Version, member);
            Check(!incompatible.Ready && incompatible.Reason!.Contains(candidate.Version.ToString()) &&
                  !incompatible.Reason.Contains(member) && !incompatible.GbrCompatibility!.Contains(member) &&
                  incompatible.DebugDetail!.Contains(member), "incompatible member names are diagnostic only");
            var probeError = detected.CheckFailed("GBR 兼容性检查",
                new InvalidOperationException("IPC", new MissingMethodException(member)));
            Check(!probeError.Ready && probeError.Reason!.Contains("重新检查") &&
                  !probeError.Reason.Contains("IPC") && !probeError.Reason.Contains(member) &&
                  probeError.DebugDetail!.Contains("IPC") && probeError.DebugDetail.Contains(member) &&
                  detected.DebugDetail == null, "nested exceptions are retained only in the failed probe detail");
        }

        var pending = StartupStatus.Pending;
        Check(!pending.Ready && !pending.NavigationLoaded && pending.Navigation == DependencyState.Unknown &&
              pending.Lifestream == DependencyState.Unknown, "pending is not an installation check");
        Check(pending.Reason == "正在检查前置插件…" && pending.DebugDetail == null,
            "pending diagnostic state has no stale error");
        foreach (var state in new[] { DependencyState.Unknown, DependencyState.Missing, DependencyState.Disabled,
                     DependencyState.Duplicate })
            Check(GatherBuddyBridge.CheckInterfaces(state, () => throw new InvalidOperationException()) == state,
                $"do not query IPC while {state}");
        Check(GatherBuddyBridge.CheckInterfaces(DependencyState.Ready, () => false) == DependencyState.InterfaceUnavailable &&
              GatherBuddyBridge.CheckInterfaces(DependencyState.Ready, () => throw new ObjectDisposedException("IPC")) ==
                  DependencyState.InterfaceUnavailable &&
              GatherBuddyBridge.CheckInterfaces(DependencyState.Ready, () => true) == DependencyState.Ready,
            "registered, missing and reloading IPC providers");
        var empty = StartupStatus.CheckPlugins([], out var none);
        Check(none == null && !empty.Ready && !empty.NavigationAvailable && empty.Navigation == DependencyState.Missing &&
              empty.Lifestream == DependencyState.Missing, "empty plugin list reports both missing");

        Check(new StartupStatus(null, DependencyState.Ready).Provider == NavigationProvider.Vnavmesh,
            "a directly constructed ready status represents native navigation");
        var ok = StartupStatus.CheckPlugins([gbr, nav], out var match, NavigationProvider.Vnavmesh);
        Check(ok.Ready && ok.Reason == null && ok.NavigationLoaded && ok.Provider == NavigationProvider.Vnavmesh &&
              ok.Navex == DependencyState.Missing && ReferenceEquals(match, gbr), "vnavmesh alone");
        Check(ok.Navigation == DependencyState.Ready && ok.Lifestream == DependencyState.Missing,
            "missing optional Lifestream does not block gathering");
        Check(!ok.LifestreamReady && ok.BlockedDestination(398) == 399 && ok.BlockedDestination(399) == null,
            "without Lifestream exclude the Hinterlands transfer but allow gathering already inside");
        foreach (var plugins in new IExposedPlugin[][] { [gbr, navex], [gbr, navOff, navexOff, new Stub("nAvEx")],
                     [navex, navexOff, navOff, gbr] })
        {
            var selected = StartupStatus.CheckPlugins(plugins, out match, NavigationProvider.Navex);
            Check(selected.Ready && selected.NavigationLoaded && selected.Provider == NavigationProvider.Navex &&
                  selected.Navex == DependencyState.Ready && selected.NavigationSummary.Contains("Navex") &&
                  ReferenceEquals(match, gbr), "Navex is sufficient with vnavmesh missing or disabled");
            var unavailable = selected.WithNavigation(selected.Vnavmesh, DependencyState.InterfaceUnavailable, NavigationProvider.Navex);
            Check(!unavailable.Ready && unavailable.Provider == NavigationProvider.None &&
                  unavailable.Reason!.Contains("Navex"), "Navex unavailable is not a ready navigation provider");
        }
        var native = StartupStatus.CheckPlugins([gbr, nav, navex], out _, NavigationProvider.Vnavmesh);
        var adapter = native with { VnavmeshOnNavex = true };
        Check(native.Engine == NavigationProvider.Vnavmesh && adapter.Provider == NavigationProvider.Vnavmesh &&
            adapter.Engine == NavigationProvider.Navex && adapter.NavigationSummary.Contains("兼容桥") &&
            adapter.WithNavigation(DependencyState.Ready, DependencyState.Disabled, NavigationProvider.Vnavmesh)
                .Engine == NavigationProvider.Vnavmesh, "route the vnavmesh compatibility bridge through its actual Navex engine");
        foreach (var plugins in new IExposedPlugin[][] { [gbr, nav], [gbr, navex], [gbr, nav, navex], [navex, nav, gbr],
                     [gbr, navOff, navex], [gbr, nav, navexOff] })
        {
            var automatic = StartupStatus.CheckPlugins(plugins, out match);
            var expected = plugins.Contains(navex) ? NavigationProvider.Navex : NavigationProvider.Vnavmesh;
            Check(automatic.Ready && automatic.NavigationAvailable && automatic.NavigationLoaded &&
                  automatic.Provider == expected && automatic.Reason == null && ReferenceEquals(match, gbr),
                "automatically use the only ready provider or prefer Navex regardless of load order");
            Check((automatic.Vnavmesh == DependencyState.Ready) == plugins.Contains(nav) &&
                  (automatic.Navex == DependencyState.Ready) == plugins.Contains(navex),
                "automatic selection preserves both providers' readiness");
        }
        foreach (var (preferred, name, other) in new[]
                 { (NavigationProvider.Navex, "Navex", "vnavmesh"), (NavigationProvider.Vnavmesh, "vnavmesh", "Navex") })
        {
            var selected = StartupStatus.CheckPlugins([gbr, nav, navex], out _, preferred);
            Check(selected.Ready && selected.Provider == preferred && selected.NavigationSummary == $"已选 {name}",
                $"manual selection of {name} with both providers ready");
            Check(selected.WithNavigation(selected.Vnavmesh, selected.Navex).Provider == NavigationProvider.Navex,
                $"clearing the {name} preference restores the Navex default");
            foreach (var unavailable in Enum.GetValues<DependencyState>().Where(s => s != DependencyState.Ready))
            {
                var nativeState = preferred == NavigationProvider.Navex ? DependencyState.Ready : unavailable;
                var navexState = preferred == NavigationProvider.Navex ? unavailable : DependencyState.Ready;
                var fallback = selected.WithNavigation(nativeState, navexState, preferred);
                Check(fallback.Ready && fallback.NavigationSummary == $"已选 {other}" &&
                      fallback.WithNavigation(DependencyState.Ready, DependencyState.Ready, preferred).Provider == preferred,
                    $"temporarily use {other} while {name} is {unavailable} before starting");
                var pinned = selected.WithNavigation(nativeState, navexState, preferred, inSession: true);
                Check(!pinned.Ready && pinned.NavigationAvailable && !pinned.NavigationLoaded &&
                      pinned.Provider == NavigationProvider.None && !pinned.NavigationSummary.Contains("已选") &&
                      pinned.Navigation == unavailable && pinned.NavigationSummary.Contains(name) &&
                      pinned.Reason!.Contains(pinned.NavigationSummary) && !pinned.Reason.Contains(other),
                    $"a running {name} session cannot switch to {other} when {unavailable}");
                var switched = pinned.WithNavigation(pinned.Vnavmesh, pinned.Navex,
                    preferred == NavigationProvider.Navex ? NavigationProvider.Vnavmesh : NavigationProvider.Navex);
                Check(switched.Ready && switched.NavigationSummary == $"已选 {other}",
                    $"explicitly switching to {other} succeeds after {name} is {unavailable}");
                var neither = selected.WithNavigation(unavailable, unavailable, preferred);
                Check(!neither.NavigationAvailable && neither.Reason == pinned.Reason,
                    $"manual {name} diagnostics ignore the other provider");
            }
        }
        var both = StartupStatus.CheckPlugins([gbr, nav, navex], out _);
        var noBridge = both.WithNavigation(both.Vnavmesh, DependencyState.InterfaceUnavailable);
        Check(noBridge.Ready && noBridge.Provider == NavigationProvider.Vnavmesh &&
            noBridge.WithNavigation(DependencyState.Ready, DependencyState.Ready).Provider == NavigationProvider.Navex,
            "Navex bridge failure falls back to vnavmesh and rechecking restores automatic priority");
        Check(noBridge.WithNavigation(DependencyState.Ready, DependencyState.Ready, noBridge.Provider, inSession: true)
                .Provider == NavigationProvider.Vnavmesh,
            "Navex becoming available cannot take over an active vnavmesh session");
        var duplicate = StartupStatus.CheckPlugins([gbr, navex, new Stub("Navex"), navexOff], out _);
        Check(!duplicate.Ready && duplicate.Navigation == DependencyState.Duplicate &&
              duplicate.Provider == NavigationProvider.None && duplicate.Reason!.Contains("多个 Navex"),
            "duplicate Navex providers cannot share a plan");
        Check(StartupStatus.CheckPlugins([gbr, nav, navex, new Stub("Navex")], out _, NavigationProvider.Vnavmesh).Ready,
            "duplicate Navex does not block native navigation");
        var duplicateNative = StartupStatus.CheckPlugins([gbr, nav, new Stub("vnavmesh"), navex], out _, NavigationProvider.Navex);
        Check(duplicateNative.Ready && duplicateNative.Provider == NavigationProvider.Navex,
            "duplicate native providers do not block explicit selection of Navex");
        var disabledNavex = StartupStatus.CheckPlugins([gbr, navexOff], out _);
        Check(!disabledNavex.Ready && disabledNavex.Navigation == DependencyState.Disabled &&
              disabledNavex.Reason!.Contains("Navex 未启用"), "Navex disabled with no native navigation");
        var disabledBoth = StartupStatus.CheckPlugins([gbr, navexOff, navOff], out _);
        Check(!disabledBoth.Ready && disabledBoth.Reason!.Contains("均未启用"), "both installed but disabled");
        var mixed = new Stub("GatherbuddyReborn");
        ok = StartupStatus.CheckPlugins([disabled, mixed, new Stub("VNavMesh"), new Stub("lIFeStrEAM")], out match,
            NavigationProvider.Vnavmesh);
        Check(ok.Ready && ReferenceEquals(match, mixed) && ok.Navigation == DependencyState.Ready &&
              ok.Lifestream == DependencyState.Ready, "case-insensitive IDs and one disabled copy");
        Check(ok.LifestreamReady && ok.BlockedDestination(398) == null, "Lifestream enables the transfer");

        var optionalOff = StartupStatus.CheckPlugins([gbr, nav, lifeOff], out match, NavigationProvider.Vnavmesh);
        Check(optionalOff.Ready && optionalOff.Reason == null && optionalOff.NavigationLoaded &&
              optionalOff.Lifestream == DependencyState.Disabled && ReferenceEquals(match, gbr),
            "disabled optional Lifestream is distinct from missing");
        foreach (var plugins in new IExposedPlugin[][] { [gbr, navOff, lifeOff, nav, life], [life, nav, lifeOff, navOff, gbr] })
        {
            var loaded = StartupStatus.CheckPlugins(plugins, out match, NavigationProvider.Vnavmesh);
            Check(loaded.Ready && loaded.NavigationLoaded && loaded.Navigation == DependencyState.Ready &&
                  loaded.Lifestream == DependencyState.Ready && ReferenceEquals(match, gbr),
                "loaded dependency wins over disabled copy in either order");
        }
        foreach (var plugins in new IExposedPlugin[][] { [gbr], [gbr, navOff] })
        {
            var status = StartupStatus.CheckPlugins(plugins, out _);
            Check(!status.Ready && !status.NavigationLoaded && status.GbrIssue == null &&
                !string.IsNullOrEmpty(status.Reason), "navigation absent or disabled");
            Check(status.Navigation == (plugins.Length == 1 ? DependencyState.Missing : DependencyState.Disabled) &&
                  status.Lifestream == DependencyState.Missing, "correct navigation installation state");
            Check(status.Reason!.Contains("Dalamud") && status.Reason.Contains("重新检查") &&
                  status.Reason.Contains(plugins.Length == 1 ? "未安装" : "未启用"),
                "navigation hint describes the correct corrective action");
        }
        var onlyLife = StartupStatus.CheckPlugins([gbr, life, navOff], out _);
        Check(!onlyLife.Ready && onlyLife.Navigation == DependencyState.Disabled &&
              onlyLife.Lifestream == DependencyState.Ready, "Lifestream cannot substitute for navigation");
        var impostors = StartupStatus.CheckPlugins([gbr, new Stub("vnavmeshHelper", displayName: "vnavmesh"),
            new Stub("NavexHelper", displayName: "Navex"),
            new Stub("LifestreamPlus", displayName: "Lifestream")], out _);
        Check(!impostors.Ready && impostors.Navigation == DependencyState.Missing &&
              impostors.Lifestream == DependencyState.Missing, "dependency IDs must match exactly, not display names");
        var noGbr = StartupStatus.CheckPlugins([life, nav], out none, NavigationProvider.Vnavmesh);
        Check(!noGbr.Ready && none == null && noGbr.NavigationLoaded && noGbr.Lifestream == DependencyState.Ready,
            "dependency diagnostics remain available without GBR");
        Check(noGbr.GbrIssue is { } install && install.Contains("GatherBuddy Reborn") && !install.Any(char.IsDigit),
            "installation hint does not require a particular GBR version");
        foreach (var state in new[] { DependencyState.Unknown, DependencyState.InterfaceUnavailable })
        {
            var blocked = new StartupStatus(null, state, null, DependencyState.Ready);
            Check(!blocked.Ready && !blocked.NavigationLoaded && !string.IsNullOrEmpty(blocked.Reason),
                $"navigation {state} is not ready");
            Check(!blocked.Reason!.Contains("接口") && !StartupStatus.Describe(state).Contains("接口"),
                "navigation status avoids technical terms");
            var optional = new StartupStatus(null, DependencyState.Ready, null, state);
            Check(optional.Ready && optional.NavigationLoaded && optional.Reason == null,
                $"optional Lifestream {state} does not block gathering");
            Check(!optional.LifestreamReady && optional.BlockedDestination(398) == 399 &&
                  optional.BlockedDestination(399) == null, $"Lifestream {state} cannot provide a transfer");
        }
        var conflict = new StartupStatus(null, DependencyState.Ready, "busy", DependencyState.Missing);
        Check(!conflict.Ready && conflict.Reason == "busy", "session conflict");
        var missingNav = new StartupStatus(null, DependencyState.Missing, null, DependencyState.Missing);
        Check(!missingNav.Ready && (missingNav with { Conflict = "busy" }).Reason == missingNav.Reason,
            "navigation takes precedence over conflict");
        Check((missingNav with { GbrIssue = "unavailable", Conflict = "busy" }).Reason == "unavailable",
            "GBR takes precedence");

        var node = new GatheringNode(1, 1, GatheringJob.Miner, 0, 1, 1, "A", "B", NodeKind.Regular, []);
        var shard = new GatheringEntry(2, 101, "火之碎晶", 1, false, false, false, [node]);
        GatheringEntry[] entries =
        [
            shard with { ItemId = 19, Name = "水之晶簇", Gathered = true },
            shard with { ItemId = 10099, Name = "无属性水晶" },
            shard with { ItemId = 9, Name = "冰之水晶" },
            shard
        ];
        Check(InventoryService.NearlyFullCrystalNames(entries, _ => 9899).Length == 0, "below 9900");
        var full = InventoryService.NearlyFullCrystalNames(entries, item => item switch
        {
            2 => 9900, 9 => 9899, _ => 9999
        });
        Check(full.SequenceEqual(["火之碎晶", "水之晶簇"]),
            "warn at 9900 and 9999, including missing and registered crystals but excluding ordinary items");
        Check(InventoryService.NearlyFullCrystalNames(entries, _ => 9998).Length == 3,
            "warn between the threshold and the cap");
        var profile = new Preferences();
        var auto = new MainWindow.StartRequest(profile, 1, DiscardMode.Preview, null, null);
        Check(!auto.CanStart(() => full) && !auto.CanStart(() => []) && auto.CrystalNotice is { } notice &&
              notice.Contains("9900") && notice.Contains("9999") && full.All(name => notice.Contains(name)),
            "a pending warning waits for the user even if stock changes");
        auto.ConfirmCrystals();
        Check(auto.CanStart(() => full), "confirming once allows this start without a second prompt");
        var route = new Route(node, shard, [shard], 0, 0);
        var test = new MainWindow.StartRequest(profile, 1, DiscardMode.Full, route, new FirstRunGuide(profile, 1));
        Check(!test.CanStart(() => full), "the next click checks again, including guide tests");
        test.ConfirmCrystals();
        Check(test.CanStart(() => full) && test.Test == route && test.Mode == DiscardMode.Full &&
              profile.DiscardForRun() == DiscardMode.Preview, "confirmation preserves test-only disposal");
        Check(new MainWindow.StartRequest(profile, 1, DiscardMode.Preview, null, null).CanStart(() => []),
            "all crystals below threshold starts immediately");
        var unreadablePouch = new MainWindow.StartRequest(profile, 1, DiscardMode.Preview, null, null);
        Check(!unreadablePouch.CanStart(() => null) && unreadablePouch.CrystalNotice!.Contains("无法读取"),
            "an unreadable pouch is not reported as empty or full");
        unreadablePouch.ConfirmCrystals();
        Check(unreadablePouch.CanStart(() => null), "the advisory can be dismissed for this request");
        Console.WriteLine($"PASS: {count} startup checks.");
    }
}
