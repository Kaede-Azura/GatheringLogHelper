using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GatheringLogHelper.Integration;

// The caller first verifies the specific SelectYesno prompt and its owner.
// A later frame must verify the prompt and the native Yes button again.
internal static unsafe class ConfirmationBox
{
    internal static bool TrySet(IGameGui gui, AddonSelectYesno* dialog, bool value)
    {
        var box = dialog->ConfirmCheckBox;
        if (box == null || box->OwnerNode == null || !box->OwnerNode->IsVisible() ||
            !box->IsEnabled || dialog->Id == 0) return false;
        ushort id = dialog->Id;
        var owner = box->OwnerNode;
        // The dialog's click handler reads the new checked state synchronously.
        if (box->IsChecked != value) box->SetChecked(value);
        var current = gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        if (current == null || current != dialog || current->Id != id || !current->IsReady || !current->IsVisible ||
            current->ConfirmCheckBox != box || box->OwnerNode != owner || !owner->IsVisible() || box->IsChecked != value)
            return false;
        NotifyDialog(&current->AtkUnitBase, owner);
        return true;
    }

    // SelectYesno's confirmation checkbox is ButtonClick, parameter 3. The
    // first handler in the node's event chain can be unrelated (e.g. focus).
    internal static void NotifyDialog(AtkUnitBase* dialog, AtkComponentNode* owner)
    {
        const int checkbox = 3;
        AtkEvent click = default;
        click.State.EventType = AtkEventType.ButtonClick;
        click.Param = checkbox;
        click.Target = (AtkEventTarget*)owner;
        click.Listener = &dialog->AtkEventListener;
        AtkEventData data = default;
        dialog->ReceiveEvent(AtkEventType.ButtonClick, checkbox, &click, &data);
    }
}
