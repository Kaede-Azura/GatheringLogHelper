using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatheringLogHelper.Services;
using Lumina.Text.ReadOnly;

namespace GatheringLogHelper.Integration;

internal enum RepairWindowState { Closed, Opening, Ready, Busy, Prompt, Foreign }

// Keep only the IDs of the windows opened by our actions. Never borrow a player's
// Repair window or accept a SelectYesno based on its caption alone.
internal sealed unsafe class RepairWindow(IGameGui gui) : IRepairWindow
{
    private enum Step { Idle, Opening, Opened, Requested, Confirmed, Closing }
    private Step step;
    private uint windowId;
    private int promptId;
    private ushort observedId;

    public RepairWindowState State => Inspect(out _, out _);

    public void Reset()
    {
        step = Step.Idle;
        windowId = 0;
        promptId = 0;
        observedId = 0;
    }

    public bool TryOpen()
    {
        const uint repair = 6;
        if (State != RepairWindowState.Closed || gui.GetAddonByName<AddonRepair>("Repair") != null) return false;
        var actions = ActionManager.Instance();
        if (actions == null || actions->GetActionStatus(ActionType.GeneralAction, repair) != 0 ||
            !actions->UseAction(ActionType.GeneralAction, repair)) return false;
        step = Step.Opening;
        var agent = AgentRepair.Instance();
        if (agent != null) windowId = agent->AddonId;
        if (windowId == 0)
        {
            var opened = gui.GetAddonByName<AddonRepair>("Repair");
            if (opened != null) windowId = opened->Id;
        }
        return true;
    }

    public bool TryRepairAll()
    {
        if (Inspect(out var repair, out _) != RepairWindowState.Ready) return false;
        step = Step.Requested;
        // Repair callback 0 is the current page. Never invoke the separate RepairAuto action.
        Fire(&repair->AtkUnitBase, 0);
        var agent = AgentRepair.Instance();
        if (agent != null && agent->AddonId == windowId && agent->DialogAddonId > 0)
            promptId = agent->DialogAddonId;
        return true;
    }

    public bool TryConfirm(IReadOnlyDictionary<uint, int> materials)
    {
        if (Inspect(out _, out var prompt) != RepairWindowState.Prompt) return false;
        var text = new ReadOnlySeStringSpan(prompt->PromptText->NodeText.AsSpan()).ExtractText();
        if (!Matches(text, materials)) return false;
        step = Step.Confirmed;
        Fire(&prompt->AtkUnitBase, 0);
        return true;
    }

    public bool TryClose()
    {
        if (Inspect(out var repair, out var prompt) is not (RepairWindowState.Ready or RepairWindowState.Busy) ||
            step is not (Step.Opened or Step.Confirmed) || prompt != null || !repair->IsReady) return false;
        var agent = AgentRepair.Instance();
        if (agent == null || agent->IsAddonRefreshPending || agent->DialogAddonId > 0) return false;
        step = Step.Closing;
        Fire(&repair->AtkUnitBase, -1);
        return true;
    }

    private static void Fire(AtkUnitBase* addon, int value)
    {
        AtkValue arg = default;
        arg.SetInt(value);
        addon->FireCallback(1, &arg, true);
    }

    private RepairWindowState Inspect(out AddonRepair* repair, out AddonSelectYesno* prompt)
    {
        repair = gui.GetAddonByName<AddonRepair>("Repair");
        prompt = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        var other = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 2);
        var auto = gui.GetAddonByName<AtkUnitBase>("RepairAuto");
        if (other != null && other->IsVisible || auto != null && auto->IsVisible) return Foreign();
        if (prompt != null && !prompt->IsVisible) prompt = null;
        if (repair == null || !repair->IsVisible)
        {
            if (prompt != null) return Foreign();
            if (step == Step.Opening) return RepairWindowState.Opening;
            Reset();
            return RepairWindowState.Closed;
        }
        if (step == Step.Idle || windowId != 0 && windowId != repair->Id) return Foreign();
        // The client can clear agent IDs before the close animation finishes.
        // While closing, only wait for the same window to disappear.
        if (step == Step.Closing) return prompt == null ? RepairWindowState.Busy : Foreign();
        if (step == Step.Opening && !repair->IsReady)
        {
            if (windowId == 0) windowId = repair->Id;
            return RepairWindowState.Opening;
        }
        var agent = AgentRepair.Instance();
        if (!IsEquippedSelfRepair(agent, repair->Id)) return Foreign();
        if (step == Step.Opening)
        {
            windowId = repair->Id;
            step = Step.Opened;
        }
        if (step == Step.Requested)
        {
            // The repair agent and the rendered prompt can appear in different frames.
            // Pin each first ID independently, then require both before confirming.
            var binding = BindPrompt(ref promptId, ref observedId, agent->DialogAddonId, prompt == null ? (ushort)0 : prompt->Id);
            if (binding == RepairWindowState.Foreign) return Foreign();
            if (binding == RepairWindowState.Busy) return binding;
        }
        if (prompt != null)
        {
            if (step == Step.Confirmed && promptId == prompt->Id && agent->DialogAddonId <= 0)
                return RepairWindowState.Busy;
            if (step is not (Step.Requested or Step.Confirmed) ||
                !OwnsPrompt(promptId, agent->DialogAddonId, prompt->Id)) return Foreign();
            if (step == Step.Confirmed || !prompt->IsReady || prompt->PromptText == null ||
                !Enabled(prompt->YesButton) || agent->IsAddonRefreshPending) return RepairWindowState.Busy;
            var box = prompt->ConfirmCheckBox;
            if (box != null && box->OwnerNode != null && box->OwnerNode->IsVisible()) return Foreign();
            return RepairWindowState.Prompt;
        }
        if (agent->DialogAddonId > 0 && step is not (Step.Requested or Step.Confirmed)) return Foreign();
        return step == Step.Opened && repair->IsReady && !agent->IsAddonRefreshPending &&
            Enabled(repair->RepairAllButton) ? RepairWindowState.Ready : RepairWindowState.Busy;
    }

    private RepairWindowState Foreign()
    {
        Reset();
        return RepairWindowState.Foreign;
    }

    private static bool Enabled(AtkComponentButton* button) => button != null && button->IsEnabled &&
        button->OwnerNode != null && button->OwnerNode->IsVisible();

    internal static bool IsEquippedSelfRepair(AgentRepair* agent, ushort id) =>
        agent != null && id != 0 && agent->AddonId == id && agent->IsSelfRepairOpen &&
        agent->UseSelfRepair && agent->NpcRepairCallback == null && agent->RepairAutoAddonId <= 0 &&
        agent->Filter == AgentRepair.ItemFilter.Equipped;

    internal static bool OwnsPrompt(int opened, int bound, ushort current) =>
        current != 0 && opened == current && bound == current;

    internal static RepairWindowState BindPrompt(ref int opened, ref ushort seen, int bound, ushort visible)
    {
        if (opened == 0 && bound > 0) opened = bound;
        if (seen == 0 && visible != 0) seen = visible;
        if (opened > 0 && bound != opened || seen != 0 && visible != seen ||
            opened > 0 && seen != 0 && opened != seen) return RepairWindowState.Foreign;
        return OwnsPrompt(opened, bound, visible) ? RepairWindowState.Prompt : RepairWindowState.Busy;
    }

    // CN Addon 863 embeds one Addon 864 per grade, optionally followed by the
    // higher-grade substitution notice. The NPC and all-pages prompts use other rows.
    internal static bool Matches(string text, IReadOnlyDictionary<uint, int> materials)
    {
        if (materials.Count is < 1 or > 8) return false;
        var lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var end = lines.Length;
        if (lines[^1] == "缺少所需的触媒，将会消耗高级触媒来进行作业。") end--;
        if (lines[0] != "要修理当前所有装备吗？" || end != materials.Count + 1) return false;
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (itemId, count) in materials)
        {
            var grade = EquipmentInspector.MaterialGrade(itemId);
            if (grade == 0 || count is < 1 or > 14) return false;
            expected.Add(FormattableString.Invariant($"消耗：{grade}级暗物质 × {count}"));
        }
        for (var index = 1; index < end; index++)
            if (!expected.Remove(lines[index])) return false;
        return expected.Count == 0;
    }
}
