using GatheringLogHelper.Services;

namespace GatheringLogHelper.Core;

internal enum GuideStep { Notice, Checks, Preferences }
internal enum PreferencePage { Gathering, Supplies, Cleanup, Display }

internal sealed class FirstRunGuide
{
    private readonly Preferences profile;
    private readonly ulong character;
    private int previousFrame = -2;
    private long previousTime;
    private int remainingMs;
    private DiscardMode? requestedCleanup;
    private PreferencePage furthestPage;

    internal FirstRunGuide(Preferences profile, ulong character)
    {
        this.profile = profile;
        this.character = character;
        Acknowledged = profile.GuideCompleted;
        if (profile.GuideCompleted) furthestPage = PreferencePage.Display;
        remainingMs = Acknowledged ? 0 : 5000;
        CopyOptions(profile, Draft);
        // The selector needs the current list and exclusions but never edits either.
        Draft.Custom = new(profile.Custom);
        Draft.Ignored = new(profile.Ignored);
    }

    internal Preferences Draft { get; } = new();
    internal GuideStep Step { get; private set; }
    internal PreferencePage Page { get; private set; }
    internal bool CanComplete => Acknowledged && Step == GuideStep.Preferences && Page == PreferencePage.Display;
    internal DiscardMode Cleanup => requestedCleanup ?? profile.DiscardForRun();
    internal bool Acknowledged { get; private set; }
    internal int RemainingSeconds => (remainingMs + 999) / 1000;
    internal bool Matches(Preferences current, ulong cid) =>
        cid != 0 && cid == character && ReferenceEquals(profile, current);

    internal bool CanTest(Preferences current, ulong cid) =>
        Step == GuideStep.Checks && Acknowledged && Matches(current, cid);

    // Only consecutive frames that actually drew the notice count. Don't charge a
    // hidden UI, folded window, loading screen or long client stall to the reader.
    internal void Observe(int frame, long now)
    {
        if (Step != GuideStep.Notice || remainingMs == 0) return;
        if (frame == previousFrame + 1)
            remainingMs = Math.Max(0, remainingMs - (int)Math.Clamp(now - previousTime, 0, 250));
        previousFrame = frame;
        previousTime = now;
    }

    internal void Acknowledge(bool value) => Acknowledged = remainingMs == 0 && value;

    internal bool Next()
    {
        if (!Acknowledged || CanComplete) return false;
        if (Step == GuideStep.Preferences)
        {
            Page++;
            if (Page > furthestPage) furthestPage = Page;
        }
        else Step++;
        return true;
    }

    internal bool CanRevisit(PreferencePage page) =>
        Step == GuideStep.Preferences && page >= PreferencePage.Gathering && page <= furthestPage;

    internal void Revisit(PreferencePage page)
    {
        if (CanRevisit(page)) Page = page;
    }

    internal void Back()
    {
        if (Step == GuideStep.Preferences && Page != PreferencePage.Gathering) Page--;
        else if (Step != GuideStep.Notice) Step--;
    }

    // Consent belongs to the separate loss-confirmation dialog, never the notice checkbox.
    internal bool SelectCleanup(DiscardMode next, bool confirmed = false)
    {
        if (Step != GuideStep.Preferences || Page != PreferencePage.Cleanup || !Enum.IsDefined(next) ||
            (next is DiscardMode.Safe or DiscardMode.Full) && !confirmed) return false;
        requestedCleanup = next;
        return true;
    }

    internal void ProtectionChanged()
    {
        if (Cleanup == DiscardMode.Full) requestedCleanup = DiscardMode.Preview;
    }

    internal bool Complete(Preferences current, ulong cid)
    {
        if (!CanComplete || !Matches(current, cid)) return false;
        CopyOptions(Draft, current);
        if (requestedCleanup is { } mode) current.SelectDiscardMode(mode, confirmed: true);
        current.GuideCompleted = true;
        return true;
    }

    // Only settings edited here are committed. Keep the list contents and grants separate.
    private static void CopyOptions(Preferences from, Preferences to)
    {
        to.Goal = from.Goal;
        to.GoalJob = from.GoalJob;
        to.GoalTarget = from.GoalTarget;
        to.Job = from.Job;
        to.Expansion = from.Expansion;
        to.Kind = from.Kind;
        to.Scope = from.Scope;
        to.Exclusive = from.Exclusive;
        to.Target = from.Target;
        to.ContinueNext = from.ContinueNext;
        to.NearbyFirst = from.NearbyFirst;
        to.Navigation = from.Navigation;
        to.UseGbrLanding = from.UseGbrLanding;
        to.CustomLandingDistance = from.CustomLandingDistance;
        to.PreferRandomLanding = from.PreferRandomLanding;
        to.ReturnHomeBeforeGathering = from.ReturnHomeBeforeGathering;
        to.MinerGearset = from.MinerGearset;
        to.BotanistGearset = from.BotanistGearset;
        to.MissLimit = from.MissLimit;
        to.HiddenRetryLimit = from.HiddenRetryLimit;
        to.Boost = from.Boost;
        to.Refresh = from.Refresh;
        to.CopyCordialFrom(from);
        to.Repair = from.Repair;
        to.RepairThreshold = from.RepairThreshold;
        to.StopOnRepairFailure = from.StopOnRepairFailure;
        to.Protected = new HashSet<uint>(from.Protected);
        to.JobColors = from.JobColors;
        to.AutoMini = from.AutoMini;
        to.OneLine = from.OneLine;
        to.MiniOpacity = from.MiniOpacity;
    }
}
