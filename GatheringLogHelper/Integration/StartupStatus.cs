using Dalamud.Plugin;
using GatheringLogHelper.Core;

namespace GatheringLogHelper.Integration;

// Only values, never plugin instances or types from a potentially unloaded assembly.
internal enum DependencyState { Unknown, Missing, Disabled, InterfaceUnavailable, Ready, Duplicate }
internal enum NavigationProvider { None, Vnavmesh, Navex }

internal sealed record StartupStatus(string? GbrIssue, DependencyState Navigation, string? Conflict = null,
    DependencyState Lifestream = DependencyState.Unknown, string? GbrCompatibility = null, string? RecoveryIssue = null)
{
    internal const string PluginName = "GatherBuddyReborn";
    internal static readonly StartupStatus Pending = new("正在检查前置插件…", DependencyState.Unknown);
    // Keep diagnostic text, never a plugin exception or a reference to its load context.
    public string? DebugDetail { get; init; }
    internal StartupStatus CheckFailed(string check, Exception error) => this with
    {
        GbrIssue = $"{check}未完成，请稍后重新检查。详细原因见调试日志。",
        DebugDetail = $"{check} · {error}"
    };

    internal StartupStatus Incompatible(Version? version, string issue) => this with
    {
        GbrIssue = $"当前 GBR（{version}）版本不兼容，无法开始。请更新插件后重试，详细原因见调试日志。",
        GbrCompatibility = $"{version} · 不兼容",
        DebugDetail = $"GBR {version} 接口不兼容 · {issue}"
    };

    public DependencyState Gbr { get; private init; } = DependencyState.Unknown;
    public DependencyState Vnavmesh { get; private init; } = Navigation;
    public DependencyState Navex { get; private init; } = DependencyState.Unknown;
    private NavigationProvider Selection { get; init; } = Navigation == DependencyState.Unknown
        ? NavigationProvider.None : NavigationProvider.Vnavmesh;
    public bool NavigationAvailable => Vnavmesh == DependencyState.Ready || Navex == DependencyState.Ready;
    public bool NavigationLoaded => Selection != NavigationProvider.None && Navigation == DependencyState.Ready;
    public NavigationProvider Provider => NavigationLoaded ? Selection : NavigationProvider.None;
    // Some installations expose vnavmesh through NavexBridge. That adapter
    // ultimately creates Navex plans, so use our owned Navex plans directly.
    internal bool VnavmeshOnNavex { get; init; }
    internal NavigationProvider Engine => Provider == NavigationProvider.Vnavmesh && VnavmeshOnNavex &&
        Navex == DependencyState.Ready ? NavigationProvider.Navex : Provider;

    internal StartupStatus WithNavigation(DependencyState vnavmesh, DependencyState navex,
        NavigationProvider preferred = NavigationProvider.None, bool inSession = false)
    {
        // A running session owns one provider. Only idle checks may choose a replacement.
        if (!inSession)
        {
            if (vnavmesh == DependencyState.Ready && (navex != DependencyState.Ready || preferred == NavigationProvider.Vnavmesh))
                preferred = NavigationProvider.Vnavmesh;
            else if (navex == DependencyState.Ready)
                preferred = NavigationProvider.Navex;
        }

        var (selection, state) = preferred switch
        {
            NavigationProvider.Navex => (preferred, navex),
            NavigationProvider.Vnavmesh => (preferred, vnavmesh),
            _ when vnavmesh == navex => (NavigationProvider.None, vnavmesh),
            _ when navex is DependencyState.InterfaceUnavailable or DependencyState.Duplicate ||
                   vnavmesh is DependencyState.Missing or DependencyState.Unknown => (NavigationProvider.Navex, navex),
            _ => (NavigationProvider.Vnavmesh, vnavmesh)
        };
        return this with
        {
            Vnavmesh = vnavmesh,
            Navex = navex,
            Selection = selection,
            Navigation = state
        };
    }

    private string NavigationName => Selection switch
    {
        NavigationProvider.Navex => "Navex",
        NavigationProvider.Vnavmesh when VnavmeshOnNavex => "vnavmesh（Navex 兼容桥）",
        NavigationProvider.Vnavmesh => "vnavmesh",
        _ => "vnavmesh 和 Navex"
    };
    public string NavigationSummary => Navigation switch
    {
        DependencyState.Ready => $"已选 {NavigationName}",
        DependencyState.Missing when Selection != NavigationProvider.None => $"未安装 {NavigationName}",
        DependencyState.Disabled when Selection == NavigationProvider.None => "vnavmesh 和 Navex 均未启用",
        DependencyState.Disabled => $"{NavigationName} 未启用",
        DependencyState.Duplicate => $"同时启用了多个 {NavigationName}，请只启用一个",
        DependencyState.InterfaceUnavailable => $"{NavigationName} 暂不可用",
        DependencyState.Unknown => $"正在检查 {NavigationName}",
        _ => Describe(Navigation)
    };
    public bool LifestreamReady => Lifestream == DependencyState.Ready;
    internal bool HomeWorldAvailable { get; init; }
    public string? Reason => GbrIssue ?? (Navigation switch
    {
        DependencyState.Missing when Selection == NavigationProvider.None =>
            "未安装导航插件。请在 Dalamud 中安装并启用 Navex 或 vnavmesh 后重新检查。",
        DependencyState.Missing => $"{NavigationSummary}。请在 Dalamud 中安装并启用后重新检查。",
        DependencyState.Disabled => $"{NavigationSummary}。请在 Dalamud 中启用导航插件后重新检查。",
        DependencyState.Duplicate => $"{NavigationSummary}，再重新检查。",
        DependencyState.InterfaceUnavailable => $"{NavigationSummary}。请稍后重新检查。",
        DependencyState.Ready => Conflict,
        _ => NavigationSummary
    });
    public bool Ready => Reason == null;

    public static string Describe(DependencyState state) => state switch
    {
        DependencyState.Missing => "未安装",
        DependencyState.Disabled => "已安装，未启用",
        DependencyState.InterfaceUnavailable => "已加载，暂不可用",
        DependencyState.Duplicate => "同时启用了多个版本",
        DependencyState.Ready => "已加载",
        _ => "正在检查"
    };

    public uint? BlockedDestination(uint here) => !LifestreamReady && here != IdyllshireTransferWatch.Hinterlands
        ? IdyllshireTransferWatch.Hinterlands : null;
    public string TransferHint => Lifestream switch
    {
        DependencyState.Missing => "请安装 Lifestream 或手动进入龙堡内陆低地",
        DependencyState.Disabled => "请启用 Lifestream 或手动进入龙堡内陆低地",
        _ => "Lifestream 暂时无法使用，请稍候或手动进入龙堡内陆低地"
    };

    private static DependencyState LoadedState(DependencyState previous, bool loaded, bool unique = false) => previous switch
    {
        DependencyState.Duplicate or DependencyState.Ready => unique && loaded ? DependencyState.Duplicate : previous,
        _ => loaded ? DependencyState.Ready : DependencyState.Disabled
    };

    public static StartupStatus CheckPlugins(IEnumerable<IExposedPlugin> plugins, out IExposedPlugin? gbr,
        NavigationProvider preferred = NavigationProvider.None)
    {
        bool installed = false;
        var vnavmesh = DependencyState.Missing;
        var navex = DependencyState.Missing;
        var lifestream = DependencyState.Missing;
        int count = 0;
        gbr = null;
        foreach (var plugin in plugins)
        {
            var id = plugin.InternalName;
            if (string.Equals(id, "vnavmesh", StringComparison.OrdinalIgnoreCase))
                vnavmesh = LoadedState(vnavmesh, plugin.IsLoaded, unique: true);
            else if (string.Equals(id, "Navex", StringComparison.OrdinalIgnoreCase))
                navex = LoadedState(navex, plugin.IsLoaded, unique: true);
            else if (string.Equals(id, "Lifestream", StringComparison.OrdinalIgnoreCase))
                lifestream = LoadedState(lifestream, plugin.IsLoaded);
            if (!string.Equals(id, PluginName, StringComparison.OrdinalIgnoreCase)) continue;
            installed = true;
            if (!plugin.IsLoaded) continue;
            gbr = plugin;
            count++;
        }
        // Select a unique loaded instance here. The bridge checks its actual interfaces and members.
        var state = count switch
        {
            0 => installed ? DependencyState.Disabled : DependencyState.Missing,
            1 => DependencyState.Ready,
            _ => DependencyState.Duplicate
        };
        string? issue = state switch
        {
            DependencyState.Disabled => "GatherBuddy Reborn 未启用，无法自动移动。请在 Dalamud 中启用后重新检查。",
            DependencyState.Missing => "未安装 GatherBuddy Reborn。请在 Dalamud 中安装并启用后重新检查。",
            DependencyState.Duplicate => "同时启用了多个 GatherBuddy Reborn，无法开始。请在 Dalamud 中只保留一个后重试。",
            _ => null
        };
        if (issue != null) gbr = null;
        return new StartupStatus(issue, vnavmesh, Lifestream: lifestream) { Gbr = state }
            .WithNavigation(vnavmesh, navex, preferred);
    }
}
