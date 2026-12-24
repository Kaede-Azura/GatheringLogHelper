using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static class LifestreamIpcTests
{
    private class Stub : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
    }

    internal static void Run()
    {
        var pi = DispatchProxy.Create<IDalamudPluginInterface, Stub>();
        var gate = DispatchProxy.Create<ICallGateSubscriber<bool>, Stub>();
        bool registered = true, busy = true, fail = false;
        int calls = 0;
        string? unexpected = null;
        ((Stub)pi).Handler = (method, args) =>
        {
            if (method.Name != "GetIpcSubscriber" || method.ReturnType != typeof(ICallGateSubscriber<bool>) ||
                args is not ["Lifestream.IsBusy"])
                unexpected = $"{method.Name}({string.Join(", ", args)})";
            return gate;
        };
        ((Stub)gate).Handler = (method, args) =>
        {
            if (method.Name == "get_HasFunction") return registered;
            if (method.Name != "InvokeFunc" || args.Length != 0) unexpected = method.Name;
            calls++;
            return fail ? throw new InvalidOperationException("provider unloaded") : busy;
        };

        using var bridge = new GatherBuddyBridge(pi);
        void Check(bool? expected, int expectedCalls, string label)
        {
            if (bridge.ReadLifestreamBusy() != expected || calls != expectedCalls || unexpected != null)
                throw new InvalidOperationException($"Lifestream IPC: {label}, calls={calls}, unexpected={unexpected}");
        }

        Check(true, 1, "busy");
        busy = false;
        Check(false, 2, "idle");
        registered = false;
        Check(null, 2, "missing provider");
        registered = true;
        fail = true;
        Check(null, 3, "provider threw");
        fail = false;
        Check(false, 4, "provider recovered");
        Console.WriteLine("PASS: Lifestream read-only busy probe and provider recovery.");
    }
}
