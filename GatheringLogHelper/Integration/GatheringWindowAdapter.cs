using System.Collections;
using System.Reflection;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Player;
using Lumina.Text.ReadOnly;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatheringLogHelper.Core;
using GatheringLogHelper.Services;
using Lumina.Excel.Sheets;

namespace GatheringLogHelper.Integration;

// A nonzero preflight status is the only case in which we know no skill was submitted.
internal readonly record struct DispatchResult(bool Sent, uint Status)
{
    internal static DispatchResult Submitted => new(true, 0);
    internal static DispatchResult Use(uint status, Func<bool> submit) =>
        status != 0 ? new(false, status) : new(submit(), 0);
}

// Uses GBR's frame-scoped readers. A slot wraps a native pointer and may never cross an update.
internal sealed unsafe class GatheringWindowAdapter(IGameGui gui, ICondition conditions, IDataManager data,
    IObjectTable objects, IPlayerState state)
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static object? Read(object instance, string name)
    {
        var t = instance.GetType();
        if (t.GetProperty(name, Members) is { } prop) return prop.GetValue(instance);
        if (t.GetField(name, Members) is { } field) return field.GetValue(instance);
        throw new MissingMemberException(t.FullName, name);
    }
    private static T Get<T>(object o, string name) => Read(o, name) is T value
        ? value : throw new PluginMessageException("无法读取采集窗口，已停止。请关闭窗口后重新开始。",
            new InvalidOperationException($"GBR 读取失败 · {name}"));
    private AtkUnitBase* Addon(string name)
    {
        var ptr = gui.GetAddonByName<AtkUnitBase>(name);
        return ptr != null && ptr->IsReady && ptr->IsVisible ? ptr : null;
    }

    public bool Visible => Addon("Gathering") != null || Addon("GatheringMasterpiece") != null;
    public bool Dialog => Addon("SelectYesno") != null;
    public bool Gathering => conditions[ConditionFlag.Gathering] || conditions[ConditionFlag.ExecutingGatheringAction];
    public bool Busy => conditions[ConditionFlag.ExecutingGatheringAction] ||
        ActionManager.Instance() == null || ActionManager.Instance()->AnimationLock > 0;

    // Opening an interaction by object ID need not set the player's target.
    // Read IDs only while the gathering window is open, never cache event pointers.
    internal ulong InteractionObjectId(ulong? selected, ulong recent)
    {
        var events = EventFramework.Instance();
        if (events == null) return selected ?? recent;
        ulong scene = events->SceneGameObjectId.Id;
        if (scene is 0 or 0xE0000000 || objects.SearchById(scene)?.ObjectKind != ObjectKind.GatheringPoint)
            scene = 0;
        return GatheringObjectId(events->EventState1, events->EventState2, scene, selected, recent);
    }

    internal static ulong GatheringObjectId(in EventState first, in EventState second, ulong scene, ulong? selected, ulong recent)
    {
        static ulong Point(in EventState state) => state.EventId.ContentId == EventHandlerContent.GatheringPoint &&
            state.ObjectId.Id != 0xE0000000 ? state.ObjectId.Id : 0;
        ulong a = Point(first), b = Point(second);
        if (a != 0 && b != 0 && a != b) return 0;
        ulong current = a != 0 ? a : b != 0 ? b : scene;
        if (current == 0) return selected ?? recent;
        return selected != null && selected != current ? 0 : current;
    }

    // The screen can still be fading after BetweenAreas clears. Leave the
    // aethernet menu and its destination selection entirely to Lifestream.
    public bool ScreenLoading => Shown("NowLoading") || Shown("FadeMiddle") || Shown("FadeBack");
    public bool TransferMenu => Shown("SelectString") || Shown("TelepotTown");

    private bool Shown(string name)
    {
        var ptr = gui.GetAddonByName<AtkUnitBase>(name);
        return ptr != null && ptr->IsVisible;
    }

    // GBR's debug GatherChance reuses a four-slot word for all eight slots. Read the
    // matching byte of each half, in the reader's original (big-endian) slot order.
    internal static int Chance(uint first, uint second, int index)
    {
        if ((uint)index >= 8) return -1;
        var value = (int)(((index < 4 ? first : second) >> (24 - 8 * (index % 4))) & 255);
        return value <= 100 ? value : -1;
    }

    internal static bool PerceptionBlocked(bool flag, uint? required, int actual) =>
        required is > 0 ? actual < required.Value : flag;

    private List<(object Raw, Slot Slot)> Items(object reader, IReadOnlyDictionary<uint, GatheringEntry>? targets)
    {
        var addon = (AddonGathering*)Addon("Gathering");
        if (addon == null) return [];
        var first = Get<uint>(reader, "GatherChancesRaw1");
        var second = Get<uint>(reader, "GatherChancesRaw2");
        int actual = state.GetAttribute(PlayerAttribute.Perception);
        List<(object, Slot)> slots = [];
        int index = -1;
        foreach (object raw in Get<IEnumerable>(reader, "ItemSlots"))
        {
            if (++index >= 8) throw new PluginMessageException("采集窗口的栏位数量异常，已停止。请关闭采集窗口后重试。");
            if (Get<bool>(raw, "IsEmpty") || Read(raw, "Item") is not { } item) continue;
            uint id = Get<uint>(item, "ItemId");
            bool flag = Get<bool>(raw, "RequiresPerception");
            var entry = targets?.GetValueOrDefault(id);
            var chance = Chance(first, second, index);
            var box = addon->GatheredItemComponentCheckbox[index].Value;
            // A question mark / missing probability is never a reason to use a boost.
            // Only an exact live inventory ID + enabled checkbox may resolve an unknown slot.
            bool enabled = entry != null && addon->ItemIds[index] == id && box != null && box->IsEnabled;
            var slot = new Slot(id, Get<bool>(raw, "IsHidden"), Get<bool>(raw, "IsCollectable"),
                Get<bool>(item, "IsCrystal"), chance, PerceptionBlocked(flag, entry?.RequiredPerception, actual),
                Get<bool>(item, "IsTreasureMap"), Get<sbyte>(raw, "Yield"))
                { ConfirmedEnabled = enabled, HasRequirement = flag };
            slots.Add((raw, slot));
        }
        return slots;
    }

    public Frame? Snapshot(object auto, IReadOnlyDictionary<uint, GatheringEntry>? targets = null)
    {
        if (Addon("GatheringMasterpiece") != null)
        {
            if (Read(auto, "MasterpieceReader") is not { } m || !Get<bool>(m, "IsValid")) return null;
            var id = Get<uint>(m, "ItemId");
            if (id == 0 || objects.LocalPlayer is not { } player) return null;
            return new(Get<int>(m, "IntegrityCurrent"), Get<int>(m, "IntegrityMax"), [], true, false,
                id, Get<int>(m, "CollectabilityCurrent"), Get<int>(m, "CollectabilityMax"),
                Get<int>(m, "ScourGain"), Get<int>(m, "MeticulousGain"), Get<int>(m, "BrazenGainMin"),
                player.StatusList.Any(status => status.StatusId == 757));
        }
        if (Addon("Gathering") == null || Read(auto, "GatheringWindowReader") is not { } r) return null;
        return new(Get<int>(r, "IntegrityRemaining"), Get<int>(r, "IntegrityMax"), Items(r, targets).Select(t => t.Slot).ToArray(),
            Get<bool>(r, "Touched"), Get<bool>(r, "QuickGatheringEnabled") || Get<bool>(r, "QuickGatheringInProgress"));
    }

    // Action sheet, MIN then BTN. Do not queue native actions when the client rejects a request.
    internal static uint ActionId(Step s, GatheringJob job)
    {
        bool min = job == GatheringJob.Miner;
        return s switch
        {
            Step.Reveal => min ? 4081u : 4095u,
            Step.Restore => min ? 232u : 215u,
            Step.Wise => min ? 26521u : 26522u,
            Step.Boost5 => min ? 235u : 218u,
            Step.Boost15 => min ? 237u : 220u,
            Step.Boost50 => min ? 295u : 294u,
            Step.Scour => min ? 22182u : 22186u,
            Step.Brazen => min ? 22183u : 22187u,
            Step.Refine => min ? 22184u : 22188u,
            Step.Scrutiny => min ? 22185u : 22189u,
            Step.Collect or Step.Roll => min ? 240u : 815u,
            _ => 0
        };
    }

    public bool Available(Step step, GatheringJob job)
    {
        uint id = ActionId(step, job);
        var manager = ActionManager.Instance();
        return id != 0 && manager != null && manager->GetActionStatus(ActionType.Action, id) == 0;
    }

    public DispatchResult Dispatch(object auto, Decision d, GatheringJob job, IReadOnlyDictionary<uint, GatheringEntry> targets)
    {
        if (Dialog || Busy || !Gathering) throw new PluginMessageException("采集状态发生变化，已停止。请检查当前窗口后重新开始。");
        switch (d.Step)
        {
            case Step.Leave:
            case Step.Back:
                var addon = Addon(d.Step == Step.Leave ? "Gathering" : "GatheringMasterpiece");
                if (addon == null) throw new PluginMessageException("采集窗口已关闭，已停止。请重新开始。");
                Fire(addon, -1);
                return DispatchResult.Submitted;
            case Step.Open:
            case Step.Gather:
            case Step.Refresh:
                if (Addon("Gathering") == null || Addon("GatheringMasterpiece") != null)
                    throw new PluginMessageException("采集窗口已切换，已停止。请关闭采集窗口后重试。");
                var reader = Get<object>(auto, "GatheringWindowReader");
                var (raw, slot) = Items(reader, targets).Single(x => x.Slot.Id == d.Id);
                if (!slot.Selectable || slot.Collectable != (d.Step == Step.Open)
                    || Get<bool>(reader, "QuickGatheringEnabled") || Get<bool>(reader, "QuickGatheringInProgress"))
                    throw new PluginMessageException("采集栏位状态变化，或「快速采集」仍在进行，已停止。请关闭采集窗口后重试。");
                var method = raw.GetType().GetMethod("Gather", Members, Type.EmptyTypes)
                    ?? throw new MissingMethodException("GBR ItemSlot.Gather");
                method.Invoke(raw, null);
                return DispatchResult.Submitted;
            default:
                if (d.Step is Step.Collect or Step.Roll &&
                    !CanCollect(d, Snapshot(auto)))
                    throw new PluginMessageException("收藏品状态发生变化，已停止。请关闭采集窗口后重新开始。");
                uint id = ActionId(d.Step, job);
                var manager = ActionManager.Instance();
                if (id == 0 || manager == null) throw new PluginMessageException("无法读取采集技能，已停止。请关闭采集窗口后重新开始。");
                var status = manager->GetActionStatus(ActionType.Action, id);
                return DispatchResult.Use(status, () => manager->UseAction(ActionType.Action, id));
        }
    }

    internal static bool CanCollect(Decision d, Frame? f) =>
        f is { Masterpiece: > 0, Value: > 0, Integrity: > 0, Quick: false } && f.Masterpiece == d.Id &&
        (d.Step == Step.Collect || d.Step == Step.Roll && f is { Value: 1000, MaxValue: 1000 });

    internal enum LeavePrompt { Wait, Unknown, Check, Clear, Recheck, Confirm }

    internal static LeavePrompt InspectPrompt(string text, string expected, bool hasBox, bool isChecked,
        bool enabled, ExitStage stage, long elapsedSinceCheck)
    {
        if (string.IsNullOrWhiteSpace(expected) || Normalize(text) != Normalize(expected)) return LeavePrompt.Unknown;
        if (stage == ExitStage.Confirmed) return LeavePrompt.Wait;
        if (!hasBox && stage != ExitStage.Requested) return LeavePrompt.Unknown;
        if (hasBox)
        {
            // A stuck, visibly checked box gets one off/on cycle, on separate
            // frames. Never resubmit Yes, or undo a player's manual uncheck.
            if (stage == ExitStage.Cleared) return isChecked ? LeavePrompt.Wait : LeavePrompt.Recheck;
            if (stage == ExitStage.Requested && (!isChecked || !enabled)) return LeavePrompt.Check;
            if (!isChecked) return LeavePrompt.Wait;
            if (!enabled && stage == ExitStage.Checked && elapsedSinceCheck >= 600) return LeavePrompt.Clear;
        }
        return enabled ? LeavePrompt.Confirm : LeavePrompt.Wait;
    }

    internal static bool MatchesLeaveBox(ushort priorId, ushort id, string label, string expectedLabel) =>
        id != 0 && (priorId == 0 || id == priorId) && !string.IsNullOrWhiteSpace(expectedLabel) &&
        Normalize(label) == Normalize(expectedLabel);

    public LeavePrompt ConfirmLeave(ref ushort exitDialogId, ExitStage stage, long elapsedSinceCheck)
    {
        var dialog = (AddonSelectYesno*)Addon("SelectYesno");
        if (dialog == null || dialog->PromptText == null || dialog->YesButton == null) return LeavePrompt.Wait;
        var other = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 2);
        if (other != null && other->IsVisible || exitDialogId != 0 && exitDialogId != dialog->Id)
            return LeavePrompt.Unknown;
        if (stage == ExitStage.Confirmed) return LeavePrompt.Wait;
        var text = new ReadOnlySeStringSpan(dialog->PromptText->NodeText.AsSpan()).ExtractText();
        if (string.IsNullOrWhiteSpace(text)) return LeavePrompt.Wait;
        var sheet = data.GetExcelSheet<Addon>();
        var expected = sheet.GetRow(12679).Text.ExtractText();
        var box = dialog->ConfirmCheckBox;
        bool shown = box != null && box->OwnerNode != null && box->OwnerNode->IsVisible();
        if (shown)
        {
            if (box->ButtonTextNode == null) return LeavePrompt.Wait;
            var label = new ReadOnlySeStringSpan(box->ButtonTextNode->NodeText.AsSpan()).ExtractText();
            if (string.IsNullOrWhiteSpace(label)) return LeavePrompt.Wait;
            if (!MatchesLeaveBox(exitDialogId, dialog->Id, label, sheet.GetRow(12680).Text.ExtractText()))
                return LeavePrompt.Unknown;
        }
        else if (stage != ExitStage.Requested || dialog->Id == 0) return LeavePrompt.Unknown;
        var yes = dialog->YesButton;
        var action = InspectPrompt(text, expected, shown, shown && box->IsChecked,
            yes->IsEnabled && yes->OwnerNode != null && yes->OwnerNode->IsVisible(), stage, elapsedSinceCheck);
        if (action == LeavePrompt.Unknown) return action;
        exitDialogId = dialog->Id;
        if (action is LeavePrompt.Check or LeavePrompt.Clear or LeavePrompt.Recheck)
        {
            if (!ConfirmationBox.TrySet(gui, dialog, action != LeavePrompt.Clear)) return LeavePrompt.Wait;
        }
        else if (action == LeavePrompt.Confirm)
            Fire(&dialog->AtkUnitBase, 0);
        return action;
    }
    private static string Normalize(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
    private static void Fire(AtkUnitBase* addon, int command)
    {
        AtkValue arg = default;
        arg.SetInt(command);
        addon->FireCallback(1, &arg, true);
    }
}
