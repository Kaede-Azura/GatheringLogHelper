using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using Newtonsoft.Json;

namespace GatheringLogHelper.Tests;

internal static class FirstRunGuideTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"First run guide: {reason}");
            ++count;
        }

        var config = new Configuration();
        var legacy = JsonConvert.DeserializeObject<Preferences>(
            """{"RegularFirst":true,"ContinueNext":false,"AutoMini":false,"MinerGearset":7,"CordialThreshold":550,"Protected":[17],"SafeDiscardAuthorized":true}""")!;
        config.Profiles[12] = legacy;
        var other = config.For(13);
        Check(other is { Goal: GoalMode.BothNext, ContinueNext: true, NearbyFirst: false, AutoMini: true } &&
            new FirstRunGuide(other, 13).Draft is { Goal: GoalMode.BothNext, ContinueNext: true, NearbyFirst: false, AutoMini: true },
            "new characters and guide drafts target both next achievements, continue tiers, prioritize timed nodes and minimize");
        Check(legacy.HiddenRetryLimit == 10 && other.HiddenRetryLimit == 10 &&
            JsonConvert.DeserializeObject<Preferences>("""{"HiddenRetryLimit":5}""")!.HiddenRetryLimit == 10 &&
            JsonConvert.DeserializeObject<Preferences>("""{"HiddenRetryLimit":999}""")!.HiddenRetryLimit == 50,
            "independent hidden retry default and bounds");
        Check(!legacy.GuideCompleted && !other.GuideCompleted && legacy.Goal == GoalMode.Filtered &&
            legacy.Repair == RepairMode.Notify && legacy.RepairThreshold == 20, "old and new profiles start unacknowledged");
        Check(!legacy.ConvertCordial(0) && legacy.LegacyCordialGp == 550, "never convert against an unknown cap");
        var pending = JsonConvert.SerializeObject(legacy);
        Check(!pending.Contains("CordialPercent") && JsonConvert.DeserializeObject<Preferences>(pending)!.LegacyCordialGp == 550,
            "old GP survives saving while on a combat job");
        Check(legacy.ConvertCordial(1005) && legacy.CordialPercent == 55 && !legacy.ConvertCordial(800) &&
            !JsonConvert.SerializeObject(legacy).Contains("CordialThreshold"), "convert once to nearest percentage");
        var disabled = JsonConvert.DeserializeObject<Preferences>("""{"CordialThreshold":0}""")!;
        Check(disabled.ConvertCordial(0) && disabled.CordialPercent == 0, "legacy zero stays disabled");
        var manual = JsonConvert.DeserializeObject<Preferences>(pending)!;
        manual.CordialPercent = 60;
        Check(!manual.ConvertCordial(900) && manual.CordialPercent == 60, "explicit slider replaces pending GP");

        Check(legacy.NearbyFirst && !pending.Contains("RegularFirst") &&
            !JsonConvert.DeserializeObject<Preferences>("""{"RegularFirst":false}""")!.NearbyFirst &&
            JsonConvert.DeserializeObject<Preferences>(pending) is { NearbyFirst: true, ContinueNext: false, AutoMini: false },
            "migrate former regular priority once and retain explicit opt-outs");
        Check(JsonConvert.DeserializeObject<Preferences>("""{"MiniOpacity":0}""")!.MiniOpacity == 50 &&
            JsonConvert.DeserializeObject<Preferences>("""{"MiniOpacity":101}""")!.MiniOpacity == 100 &&
            other.MiniOpacity == 100, "clamp opacity on load without changing the default");

        var guide = new FirstRunGuide(legacy, 12);
        Check(!guide.CanTest(legacy, 12), "cannot test before reading and accepting the notice");
        Check(guide.Step == GuideStep.Notice && guide.RemainingSeconds == 5 &&
            !guide.Complete(legacy, 12) && !guide.Next(), "no skipping notice");
        guide.Observe(1, 0);
        guide.Observe(2, 30000);
        guide.Observe(2, 30000);
        guide.Observe(43, 65000);
        Check(guide.RemainingSeconds == 5, "long stutter capped, duplicate or hidden frames ignored");
        for (int i = 1; i <= 18; ++i) guide.Observe(43 + i, 65000 + i * 250);
        guide.Observe(62, 69749);
        guide.Acknowledge(true);
        Check(guide.RemainingSeconds == 1 && !guide.Acknowledged && !guide.Next(), "4999 ms is too soon");
        guide.Observe(63, 69750);
        Check(guide.RemainingSeconds == 0 && !guide.Next(), "five seconds does not imply consent");
        guide.Acknowledge(true);
        Check(!guide.CanTest(legacy, 12), "only the environment page can offer a test");
        Check(guide.Next() && guide.Step == GuideStep.Checks && !guide.Complete(legacy, 12), "checks before preferences");
        Check(guide.CanTest(legacy, 12) && !legacy.GuideCompleted && !guide.CanTest(legacy, 13) &&
            !guide.CanTest(other, 12) && !guide.CanTest(legacy, 0), "test requires the acknowledged character and draft");
        guide.Back();
        Check(guide.RemainingSeconds == 0 && guide.Acknowledged && guide.Step == GuideStep.Notice, "back preserves reading");
        guide.Acknowledge(false);
        Check(!guide.Next(), "unchecked notice blocks advance");
        guide.Acknowledge(true);
        Check(guide.Next() && guide.Next() && guide.Step == GuideStep.Preferences &&
            guide.Page == PreferencePage.Gathering && !guide.CanComplete, "advance to preferences");
        Check(!guide.CanTest(legacy, 12), "leaving the check page invalidates a queued test");
        guide.Revisit(PreferencePage.Display);
        Check(guide.Page == PreferencePage.Gathering && !guide.SelectCleanup(DiscardMode.Full, true),
            "a first visit cannot skip pages or authorize outside cleanup");

        var draft = guide.Draft;
        Check(legacy.Navigation == NavigationProvider.None && draft.Navigation == NavigationProvider.None &&
            other.Navigation == NavigationProvider.None &&
            JsonConvert.DeserializeObject<Preferences>("""{"Navigation":99}""")!.Navigation == NavigationProvider.None,
            "new, legacy and unrecognized navigation preferences use automatic selection");
        draft.Navigation = NavigationProvider.Navex;
        Check(legacy.LandingDistance == 6 && draft.LandingDistance == 6 && other.LandingDistance == 6,
            "profiles without a landing preference and new guide drafts start at six meters");
        Check(legacy.PreferRandomLanding && legacy.ReturnHomeBeforeGathering &&
            draft.PreferRandomLanding && draft.ReturnHomeBeforeGathering &&
            other.PreferRandomLanding && other.ReturnHomeBeforeGathering,
            "new and upgraded profiles default to random standing positions and same-DC return");
        Check(JsonConvert.DeserializeObject<Preferences>("""{"NavexLandingDistance":0}""")!.LandingDistance == 0 &&
            JsonConvert.DeserializeObject<Preferences>("""{"NavexLandingDistance":8}""")!.LandingDistance == 8,
            "preserve an existing Navex distance, including direct routes");
        var inherited = new Preferences { LandingDistance = 9, UseGbrLanding = true, PreferRandomLanding = false };
        var restored = JsonConvert.DeserializeObject<Preferences>(JsonConvert.SerializeObject(inherited))!;
        Check(restored.LandingDistance == null && restored.UseGbrLanding && restored.CustomLandingDistance == 9 &&
            !restored.PreferRandomLanding && restored.ReturnHomeBeforeGathering,
            "inheriting GBR preserves both disabled landing controls across reloads");
        var inheritedGuide = new FirstRunGuide(restored, 15);
        inheritedGuide.Draft.UseGbrLanding = false;
        Check(inheritedGuide.Draft.LandingDistance == 9 && !inheritedGuide.Draft.PreferRandomLanding &&
            inheritedGuide.Draft.ReturnHomeBeforeGathering && restored.LandingDistance == null,
            "unchecking inheritance restores manual options only in the draft");
        var previous = JsonConvert.DeserializeObject<Preferences>("""{"LandingDistance":null}""")!;
        Check(previous.UseGbrLanding && previous.CustomLandingDistance == 6,
            "profiles with no saved manual distance have a six-meter fallback");
        Check(JsonConvert.DeserializeObject<Preferences>("""{"LandingDistance":-1}""")!.LandingDistance == 0 &&
            JsonConvert.DeserializeObject<Preferences>("""{"LandingDistance":99}""")!.LandingDistance == 10 &&
            JsonConvert.DeserializeObject<Preferences>(JsonConvert.SerializeObject(new Preferences { LandingDistance = 0 }))!
                .LandingDistance == 0, "bound the shared distance and preserve an explicit direct route");
        draft.LandingDistance = 8;
        draft.PreferRandomLanding = false;
        draft.ReturnHomeBeforeGathering = false;
        Check(draft.Goal == GoalMode.Filtered && draft.NearbyFirst && !draft.ContinueNext && !draft.AutoMini &&
            draft.MinerGearset == 7 && draft.CordialPercent == 55 &&
            draft.DiscardForRun() == DiscardMode.Preview && draft.Protected.SetEquals([17u]) &&
            guide.Cleanup == DiscardMode.Safe, "display existing grant separately from editable options");
        draft.MinerGearset = 2;
        draft.BotanistGearset = 14;
        draft.NearbyFirst = false;
        draft.AutoMini = draft.ContinueNext = draft.OneLine = true;
        draft.MiniOpacity = 0;
        draft.JobColors = 3;
        draft.MissLimit = 9;
        draft.HiddenRetryLimit = 20;
        draft.Boost = draft.Refresh = false;
        draft.Repair = RepairMode.Automatic;
        draft.RepairThreshold = 35;
        draft.StopOnRepairFailure = true;
        draft.Cordial = CordialMode.Off;
        draft.CordialPercent = 53;
        draft.SelectDiscardMode(DiscardMode.Full, true);
        draft.Protected.Add(77);
        draft.Goal = GoalMode.All;
        draft.Custom.Add(99);
        draft.Ignored.Add(100);
        guide.Back();
        Check(!legacy.GuideCompleted && legacy.MinerGearset == 7 && legacy.CordialPercent == 55 && legacy.Repair == RepairMode.Notify &&
            !guide.Complete(legacy, 12) && guide.Next() && guide.Draft.MinerGearset == 2, "back keeps edits in draft");
        var reopened = new FirstRunGuide(legacy, 12);
        Check(legacy.Navigation == NavigationProvider.None && reopened.Draft.Navigation == NavigationProvider.None &&
            reopened.Draft.LandingDistance == 6 && reopened.Draft.PreferRandomLanding &&
            reopened.Draft.ReturnHomeBeforeGathering,
            "testing and cancelling the guide leave the saved travel settings intact");
        Check(reopened.RemainingSeconds == 5 && !reopened.Acknowledged && reopened.Draft.MinerGearset == 7 &&
            legacy.Goal == GoalMode.Filtered && reopened.Draft.Goal == GoalMode.Filtered &&
            reopened.Draft.HiddenRetryLimit == 10,
            "closing without finishing loses changes and restarts the countdown");
        Check(guide.Next() && guide.Page == PreferencePage.Supplies && !guide.Complete(legacy, 12) &&
            guide.Next() && guide.Page == PreferencePage.Cleanup && !guide.Complete(legacy, 12),
            "all settings pages precede completion");
        Check(!guide.SelectCleanup(DiscardMode.Full) && !guide.SelectCleanup(DiscardMode.Safe) &&
            !guide.SelectCleanup((DiscardMode)99, true) && guide.Cleanup == DiscardMode.Safe &&
            legacy.Protected.SetEquals([17u]), "no implicit authorization or shared protection set");
        guide.Back();
        Check(guide.Page == PreferencePage.Supplies && !guide.CanComplete, "back within preferences");
        guide.Revisit(PreferencePage.Cleanup);
        Check(guide.Page == PreferencePage.Cleanup && guide.Next() && guide.Page == PreferencePage.Display &&
            !guide.Next() && guide.CanComplete, "revisit unlocked pages and stop on the last one");
        Check(!guide.Complete(other, 12) && !guide.Complete(legacy, 13) && !guide.Complete(legacy, 0) &&
            !new FirstRunGuide(legacy, 0).Matches(legacy, 0) && !other.GuideCompleted, "no stale character writes");
        Check(guide.Complete(legacy, 12) && legacy.GuideCompleted && legacy.Repair == RepairMode.Automatic &&
            legacy.StopOnRepairFailure && legacy.RepairThreshold == 35 && legacy.AutoMini && legacy.ContinueNext &&
            legacy.Cordial == CordialMode.Off && legacy.BotanistGearset == 14 && legacy.MinerGearset == 2 &&
            !legacy.NearbyFirst && legacy.OneLine && legacy.JobColors == 3 && legacy.MiniOpacity == 50 &&
            legacy.MissLimit == 9 && legacy.HiddenRetryLimit == 20 && !legacy.Boost && !legacy.Refresh,
            "commit all editable options at finish");
        draft.Protected.Clear();
        Check(legacy.Goal == GoalMode.All && legacy.Protected.SetEquals([17u,77u]) &&
            legacy.Custom.Count == 0 && legacy.Ignored.Count == 0 && legacy.DiscardForRun() == DiscardMode.Safe,
            "commit the chosen goal but isolate grants, protection, custom and ignored items");
        config = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(config))!;
        var replay = new FirstRunGuide(config.For(12), 12);
        Check(replay.Draft.Navigation == NavigationProvider.Navex && config.For(13).Navigation == NavigationProvider.None,
            "completed guide stores only this character's chosen navigation provider");
        replay.Draft.Navigation = NavigationProvider.Vnavmesh;
        Check(replay.Draft.LandingDistance == 8 && config.For(13).LandingDistance == 6,
            "landing distance survives reload and provider changes for this character only");
        Check(!replay.Draft.PreferRandomLanding && !replay.Draft.ReturnHomeBeforeGathering &&
            config.For(13).PreferRandomLanding && config.For(13).ReturnHomeBeforeGathering,
            "completed guide saves random landing and same-DC return opt-outs per character");
        Check(replay.Draft.HiddenRetryLimit == 20 && config.For(13).HiddenRetryLimit == 10,
            "per-character hidden retry settings survive reload");
        Check(replay.Draft.Goal == GoalMode.All && config.For(13).Goal == GoalMode.BothNext,
            "the selected goal persists independently per character");
        Check(replay.Draft.CordialPercent == 53 && config.For(13).CordialPercent == 40,
            "custom GP thresholds survive reload independently of the selected item and other characters");
        Check(config.For(12).GuideCompleted && !config.For(13).GuideCompleted &&
            replay.RemainingSeconds == 0 && replay.Acknowledged && replay.Next() && replay.Next() &&
            replay.Draft.Repair == RepairMode.Automatic, "completion and preferences persist per character");
        replay.Revisit(PreferencePage.Cleanup);
        var saved = config.For(12);
        var goals = new Preferences { GuideCompleted = true, Goal = GoalMode.Milestone,
            GoalJob = GatheringJob.Botanist, GoalTarget = 380, Custom = [24], Ignored = [25] };
        var editGoal = new FirstRunGuide(goals, 13);
        var edit = editGoal.Draft;
        Check(edit.Goal == GoalMode.Milestone && edit.GoalJob == GatheringJob.Botanist && edit.GoalTarget == 380 &&
            edit.Custom.SetEquals([24u]) && edit.Ignored.SetEquals([25u]), "show current tier and list counts");
        edit.Goal = GoalMode.Filtered;
        edit.Job = 1;
        edit.Expansion = 3;
        edit.Kind = 2;
        edit.Scope = (int)ItemScope.Hidden;
        edit.Exclusive = true;
        edit.Target = 18;
        edit.Custom.Clear();
        edit.Ignored.Clear();
        Check(goals.Goal == GoalMode.Milestone && goals.Filter == new Filter() && editGoal.Next() && editGoal.Next(),
            "choosing filters leaves the saved profile unchanged until finish");
        editGoal.Revisit(PreferencePage.Display);
        Check(editGoal.Complete(goals, 13) && goals.Goal == GoalMode.Filtered &&
            goals.Filter == new Filter(GatheringJob.Miner, 2, NodeKind.Timed, ItemScope.Hidden, true, 18) &&
            goals.Custom.SetEquals([24u]) && goals.Ignored.SetEquals([25u]), "apply filters without replacing lists");
        Check(replay.SelectCleanup(DiscardMode.Preview) && saved.SafeDiscardAuthorized &&
            replay.Next() && replay.Complete(saved, 12) && !saved.SafeDiscardAuthorized,
            "changing away from safe cancels the authorization at finish");
        FirstRunGuide EditCleanup()
        {
            var edit = new FirstRunGuide(saved, 12);
            edit.Next();
            edit.Next();
            edit.Revisit(PreferencePage.Cleanup);
            return edit;
        }
        var canceled = EditCleanup();
        canceled.Draft.Protected.Remove(17);
        Check(canceled.SelectCleanup(DiscardMode.Safe, true) && !saved.SafeDiscardAuthorized &&
            EditCleanup().Cleanup == DiscardMode.Preview && saved.Protected.Contains(17),
            "cancel after confirmation leaves the prior profile intact");
        var once = EditCleanup();
        Check(once.SelectCleanup(DiscardMode.Full, true) && once.Cleanup == DiscardMode.Full &&
            saved.DiscardForRun() == DiscardMode.Preview, "full approval is staged");
        once.Draft.Protected.Add(52);
        once.ProtectionChanged();
        Check(once.Cleanup == DiscardMode.Preview && once.SelectCleanup(DiscardMode.Full, true) &&
            once.Next() && once.Complete(saved, 12) && saved.DiscardForRun() == DiscardMode.Full &&
            saved.DiscardForRun(oneNode: true) == DiscardMode.Preview &&
            JsonConvert.DeserializeObject<Preferences>(JsonConvert.SerializeObject(saved))!.DiscardForRun() == DiscardMode.Preview,
            "protection edits cancel full, new one-shot consent cannot persist or affect testing");
        var safe = EditCleanup();
        Check(safe.SelectCleanup(DiscardMode.Safe, true), "authorize cautious discard");
        safe.Draft.Protected.Remove(52);
        safe.ProtectionChanged();
        Check(safe.Cleanup == DiscardMode.Safe && safe.Next() && !safe.Complete(other, 13) &&
            safe.Complete(saved, 12) && !saved.Protected.Contains(52) &&
            JsonConvert.DeserializeObject<Preferences>(JsonConvert.SerializeObject(saved))!.SafeDiscardAuthorized,
            "cautious discard persists only after finish on the same character");
        Console.WriteLine($"PASS: {count} first run guide checks.");
    }
}
