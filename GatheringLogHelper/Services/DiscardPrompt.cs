using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatheringLogHelper.Integration;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace GatheringLogHelper.Services;

internal enum PromptAction { Reject, Wait, Check, Confirm }
internal readonly record struct DiscardPromptResult(PromptAction Action, ushort Id = 0, string Detail = "")
{
    public static DiscardPromptResult Reject(string detail) => new(PromptAction.Reject, 0, detail);
}

// A normal Yes/No prompt has no inventory slot. Only accept a dialog created inside
// our call, or one explicitly bound to the very same bag slot by the inventory agent.
internal readonly record struct DiscardPrompt(ushort Id, string Text, bool Enabled,
    uint? ItemId = null, bool? SlotMatches = null, string? Checkbox = null, bool Checked = false)
{
    internal DiscardPromptResult Inspect(InventoryStack target, string expectedText, string expectedCheckbox,
        ushort openedId, ushort checkedId)
    {
        if (!target.IsCollectable || target.SpiritbondOrCollectability == 0 || Id == 0 ||
            string.IsNullOrWhiteSpace(expectedText) || Text != expectedText)
            return DiscardPromptResult.Reject("舍弃提示与物品或收藏价值不符");
        if (ItemId.HasValue && ItemId != target.ItemId)
            return DiscardPromptResult.Reject("弹窗物品编号不符");
        if (SlotMatches == false || (openedId != 0 ? openedId != Id : SlotMatches != true))
            return DiscardPromptResult.Reject("无法核对舍弃弹窗与背包格的关联");
        if (checkedId != 0 && (Id != checkedId || Checkbox == null))
            return DiscardPromptResult.Reject("勾选后弹窗改变");
        if (Checkbox != null)
        {
            if (string.IsNullOrWhiteSpace(expectedCheckbox) || Checkbox != expectedCheckbox)
                return DiscardPromptResult.Reject("无法识别舍弃勾选项");
            if (!Checked) return new(checkedId == 0 ? PromptAction.Check : PromptAction.Wait, Id);
        }
        return new(Enabled ? PromptAction.Confirm : PromptAction.Wait, Id);
    }
}

internal sealed partial class InventoryService
{
    // Recognition is read-only. A player-owned prompt never reaches ConfirmCollectable.
    internal unsafe string? ManualDiscardQuestion(string? recognized = null)
    {
        var dialog = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        if (dialog == null || !dialog->IsReady || !dialog->IsVisible || HasDialog(2)) return null;
        var text = TextOf(dialog->PromptText);
        if (text.Length == 0) return null;
        // The slot can disappear a frame before the player's dialog closes.
        // Recognition only prolongs the wait, it can never authorize a click.
        if (text == recognized) return text;
        if (Capture() is not { } bags) return null;
        var items = data.GetExcelSheet<Item>();
        foreach (var stack in bags.Stacks)
        {
            if (!items.TryGetRow(stack.ItemId, out var row)) continue;
            var name = row.Name.ExtractText();
            if (name.Length == 0 || !text.Contains(name, StringComparison.Ordinal)) continue;
            var value = stack.IsCollectable ? (int)stack.SpiritbondOrCollectability : 0;
            if (text == strings.EvaluateFromAddon(153, [stack.ItemId, value]).ExtractText().Trim() ||
                !stack.IsCollectable && text == strings.EvaluateFromAddon(110, [stack.ItemId, stack.Quantity]).ExtractText().Trim())
                return text;
        }
        return null;
    }

    private unsafe bool HasDialog(int index)
    {
        var item = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", index);
        return item != null && item->IsVisible;
    }

    private unsafe ushort NewlyOpenedDialog()
    {
        var item = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        return item != null && item->IsVisible && !HasDialog(2) ? item->Id : (ushort)0;
    }

    private static unsafe string TextOf(AtkTextNode* node) =>
        node == null ? "" : new ReadOnlySeStringSpan(node->NodeText.AsSpan()).ExtractText().Trim();

    public unsafe DiscardPromptResult ConfirmCollectable(InventorySnapshot expected, InventoryStack target,
        ushort openedDialogId, ushort checkedDialogId)
    {
        if (!framework.IsInFrameworkUpdateThread || clientState.IsPvP || clientState.IsGPosing ||
            !target.IsCollectable || target.SpiritbondOrCollectability == 0 || !Eligible(target, true) ||
            !expected.Stacks.Contains(target) || Capture() is not { } current || !expected.Matches(current))
            return DiscardPromptResult.Reject("角色、收藏品或背包已改变");
        var manager = InventoryManager.Instance();
        if (manager == null) return DiscardPromptResult.Reject("暂时无法读取背包");
        var readiness = CheckTrade(manager, out var signals);
        if (readiness is TradeReadiness.Blocked or TradeReadiness.Uncertain)
            return DiscardPromptResult.Reject(signals.Detail);
        if (readiness == TradeReadiness.Recheck) return new(PromptAction.Wait);

        // Evaluate the complete localized prompt including the conditional value
        // clause. Never use a substring, a generic 'Yes', or the ordinary discard prompt.
        var promptText = strings.EvaluateFromAddon(153, [target.ItemId, (int)target.SpiritbondOrCollectability])
            .ExtractText().Trim();
        var checkboxText = data.GetExcelSheet<Addon>().GetRow(152).Text.ExtractText().Trim();
        var dialog = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        if (dialog == null || !dialog->IsReady || !dialog->IsVisible || HasDialog(2))
            return DiscardPromptResult.Reject("确认框已改变或有多个确认框");
        if (dialog->YesButton == null || dialog->PromptText == null || dialog->AtkValues == null)
            return new(PromptAction.Wait);
        uint? itemId = null;
        if (dialog->CollectibleAtkValuesAvailable)
        {
            var item = dialog->CollectibleTypedAtkValues->ItemId;
            if (item.Type is not (AtkValueType.UInt or AtkValueType.Int) || item.UInt == 0)
                return DiscardPromptResult.Reject("无法读取弹窗物品编号");
            itemId = ItemUtil.GetBaseId(item.UInt).Item1;
        }
        bool? slotMatches = null;
        var agent = AgentInventoryContext.Instance();
        if (agent != null && agent->BlockingAddonId != 0 && agent->BlockingAddonId == dialog->Id)
        {
            var copy = agent->DiscardDummyItem;
            slotMatches = (int)agent->BlockedInventoryId == target.Bag && agent->BlockedInventorySlotId == target.Slot &&
                (copy.ItemId == 0 || (copy.ItemId == target.RawItemId && copy.Quantity == 1 &&
                (byte)copy.Flags == target.Flags && copy.SpiritbondOrCollectability == target.SpiritbondOrCollectability));
        }

        var box = dialog->ConfirmCheckBox;
        bool shown = box != null && box->OwnerNode != null && box->OwnerNode->IsVisible();
        var yes = dialog->YesButton;
        var prompt = new DiscardPrompt(dialog->Id, TextOf(dialog->PromptText),
            yes->IsEnabled && yes->OwnerNode != null && yes->OwnerNode->IsVisible(), itemId, slotMatches,
            shown ? TextOf(box->ButtonTextNode) : null, shown && box->IsChecked);
        var result = prompt.Inspect(target, promptText, checkboxText, openedDialogId, checkedDialogId);
        if (result.Action == PromptAction.Check)
        {
            if (!shown || !ConfirmationBox.TrySet(gui, dialog, true)) return new(PromptAction.Wait);
        }
        else if (result.Action == PromptAction.Confirm)
        {
            AtkValue choice = default;
            choice.SetInt(0);
            dialog->FireCallback(1, &choice, true);
        }
        return result;
    }
}
