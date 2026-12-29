using Dalamud.Configuration;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using System.Runtime.Serialization;

namespace GatheringLogHelper;

[Serializable]
internal sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public Dictionary<ulong, Preferences> Profiles { get; set; } = [];
    public Preferences For(ulong cid) => Profiles.TryGetValue(cid, out var p) ? p : Profiles[cid] = new();
}

[Serializable]
internal sealed class Preferences
{
    private GoalMode? goal;
    public GoalMode Goal { get => goal ?? GoalMode.BothNext; set => goal = value; }
    public GatheringJob GoalJob = GatheringJob.Miner;
    public int GoalTarget;
    public HashSet<uint> Custom = [];
    public HashSet<uint> Ignored = [];
    public HashSet<uint> Protected = [];
    [Newtonsoft.Json.JsonProperty]
    public bool SafeDiscardAuthorized { get; private set; }

    // Only the explicit safe-mode grant may survive a reload.
    [NonSerialized] private DiscardMode temporaryMode = DiscardMode.Preview;

    internal DiscardMode DiscardForRun(bool oneNode = false) => oneNode ? DiscardMode.Preview :
        SafeDiscardAuthorized ? DiscardMode.Safe : temporaryMode;

    internal void SelectDiscardMode(DiscardMode next, bool confirmed = false)
    {
        if ((next is DiscardMode.Safe or DiscardMode.Full) && !confirmed) return;
        SafeDiscardAuthorized = next == DiscardMode.Safe;
        temporaryMode = next is DiscardMode.Full or DiscardMode.Off ? next : DiscardMode.Preview;
    }

    internal void ResetTemporaryPermission()
    {
        if (temporaryMode == DiscardMode.Full) temporaryMode = DiscardMode.Preview;
    }

    public bool NearbyFirst;
    public NavigationProvider Navigation;
    public const int DefaultLandingDistance = 6, MaxLandingDistance = 10;
    public int CustomLandingDistance
    {
        get;
        set => field = Math.Clamp(value, 0, MaxLandingDistance);
    } = DefaultLandingDistance;
    // Keep the old nullable setting and remember the slider while GBR controls the distance.
    public bool ShouldSerializeCustomLandingDistance() => UseGbrLanding;
    [Newtonsoft.Json.JsonIgnore]
    public bool UseGbrLanding { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
    public int? LandingDistance
    {
        get => UseGbrLanding ? null : CustomLandingDistance;
        set
        {
            UseGbrLanding = value == null;
            if (value is int distance) CustomLandingDistance = distance;
        }
    }
    [Newtonsoft.Json.JsonProperty("NavexLandingDistance")]
    private int LegacyNavexLandingDistance
    {
        set => LandingDistance = value;
    }
    public bool PreferRandomLanding = true;
    public bool ReturnHomeBeforeGathering = true;
    [Newtonsoft.Json.JsonProperty("RegularFirst")]
    private bool LegacyRegularFirst { set => NearbyFirst = value; }
    public bool ContinueNext = true;
    public int JobColors;
    public bool OneLine; // Keep the persisted key for the compact mini window.
    public bool AutoMini = true;
    public const int MinMiniOpacity = 50;
    private int miniOpacity = 100;
    public int MiniOpacity
    {
        get => miniOpacity;
        set => miniOpacity = Math.Clamp(value, MinMiniOpacity, 100);
    }
    public int Job;
    public int Expansion;
    public int Kind;
    public int Scope;
    public bool Exclusive;
    public int Target;
    public int MissLimit = 5;
    public const int MinHiddenRetries = 10, MaxHiddenRetries = 50;
    public int HiddenRetryLimit = MinHiddenRetries;
    public bool Boost = true;
    public CordialMode Cordial = CordialMode.Priority;
    private int cordialPercent = 40;
    public int CordialPercent
    {
        get => cordialPercent;
        set { cordialPercent = Math.Clamp(value, 0, 100); LegacyCordialGp = null; }
    }

    // A pre-0.2.0.16 character may be on a combat job when the settings load.
    // Keep the original value across saves until an actual gatherer GP cap is available.
    [Newtonsoft.Json.JsonProperty("CordialThreshold", NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    internal int? LegacyCordialGp { get; private set; }
    public bool ShouldSerializeCordialPercent() => LegacyCordialGp == null;

    internal bool ConvertCordial(int maxGp)
    {
        if (LegacyCordialGp is not { } gp || gp > 0 && maxGp <= 0) return false;
        CordialPercent = gp <= 0 ? 0 : (int)Math.Clamp((100L * gp + maxGp / 2) / maxGp, 1, 100);
        return true;
    }

    internal void CopyCordialFrom(Preferences source)
    {
        Cordial = source.Cordial;
        CordialPercent = source.CordialPercent;
        LegacyCordialGp = source.LegacyCordialGp;
    }
    public bool GuideCompleted;
    public RepairMode Repair = RepairMode.Notify;
    public int RepairThreshold = 20;
    public bool StopOnRepairFailure;
    public int MinerGearset;
    public int BotanistGearset;
    [Newtonsoft.Json.JsonIgnore]
    public GearsetChoices Gearsets => new(MinerGearset, BotanistGearset);
    public bool Refresh = true;

    // Older profiles held just the filter and a cumulative limit. Preserve that scope on upgrade.
    [OnDeserialized]
    internal void OnDeserialized(StreamingContext _)
    {
        goal ??= GoalMode.Filtered;
        if (!Enum.IsDefined(Navigation)) Navigation = NavigationProvider.None;
        HiddenRetryLimit = Math.Clamp(HiddenRetryLimit, MinHiddenRetries, MaxHiddenRetries);
        Custom ??= [];
        Ignored ??= [];
        Protected ??= [];
    }

    [Newtonsoft.Json.JsonIgnore]
    public Filter Filter => new(Job switch { 1 => GatheringJob.Miner, 2 => GatheringJob.Botanist, _ => null },
        Expansion == 0 ? null : Expansion - 1, Kind switch { 1 => NodeKind.Regular, 2 => NodeKind.Timed, _ => null },
        (ItemScope)Scope, Exclusive, Math.Max(0, Target)) { NearbyFirst = this.NearbyFirst };
}
