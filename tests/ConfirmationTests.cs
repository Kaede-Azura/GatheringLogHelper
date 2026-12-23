using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

// Local stub only. Use the ABI from the referenced client structs without a live game or UI.
internal static unsafe class ConfirmationTests
{
    private static int calls;
    private static bool matched;
    private static nint expectedTarget;

    [UnmanagedCallersOnly]
    private static void Receive(AtkUnitBase* self, AtkEventType type, int param, AtkEvent* evt, AtkEventData* data)
    {
        calls++;
        matched = self->Id == 71 && type == AtkEventType.ButtonClick && param == 3 &&
            evt != null && evt->Param == param && evt->State.EventType == type && data != null &&
            evt->Listener == &self->AtkEventListener && (nint)evt->Target == expectedTarget;
    }

    internal static void Run()
    {
        AtkUnitBase.AtkUnitBaseVirtualTable handlers = default;
        handlers.ReceiveEvent = &Receive;
        AtkUnitBase dialog = default;
        dialog.VirtualTable = &handlers;
        dialog.Id = 71;
        AtkComponentNode owner = default;
        calls = 0;
        expectedTarget = (nint)(&owner);
        AtkEvent registration = default;
        registration.State.EventType = AtkEventType.MouseClick;
        registration.Param = 308;
        owner.AtkEventManager.Event = &registration;
        ConfirmationBox.NotifyDialog(&dialog, &owner);
        expectedTarget = 0;
        if (calls != 1 || !matched)
            throw new InvalidOperationException("Wrong SelectYesno checkbox event, target or listener");
        Console.WriteLine("PASS: ignored unrelated first event and sent one SelectYesno checkbox click.");
    }
}
