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

        CheckHomeRequests();
    }

    private static void CheckHomeRequests()
    {
        const string home = "海猫茶屋";
        var pi = DispatchProxy.Create<IDalamudPluginInterface, Stub>();
        var busy = DispatchProxy.Create<ICallGateSubscriber<bool>, Stub>();
        var same = DispatchProxy.Create<ICallGateSubscriber<string, bool>, Stub>();
        var travel = DispatchProxy.Create<ICallGateSubscriber<string, bool, string?, bool, int?, bool?, bool?, object>, Stub>();
        var calls = new List<string>();
        string scenario = "";
        string? unexpected = null;
        var registrations = new HashSet<string>();
        bool Registered(string gate)
        {
            registrations.Add(gate);
            if (scenario == "registration threw" && gate == "travel")
                throw new InvalidOperationException("provider unloaded during inspection");
            return scenario != $"missing {gate}";
        }
        ((Stub)pi).Handler = (method, args) =>
        {
            object? gate = args switch
            {
                ["Lifestream.IsBusy"] => busy,
                ["Lifestream.CanVisitSameDC"] => same,
                ["Lifestream.TPAndChangeWorld"] => travel,
                _ => null
            };
            if (method.Name != "GetIpcSubscriber" || !method.ReturnType.IsInstanceOfType(gate))
                unexpected = $"{method.Name}({string.Join(", ", args)})";
            if (scenario == "lookup threw" && ReferenceEquals(gate, travel))
                throw new InvalidOperationException("provider unavailable");
            return gate;
        };
        ((Stub)busy).Handler = (method, args) =>
        {
            if (method.Name == "get_HasFunction") return Registered("busy");
            if (method.Name != "InvokeFunc" || args.Length != 0) unexpected = method.Name;
            calls.Add("busy");
            if (scenario == "busy threw") throw new InvalidOperationException("queue unavailable");
            return scenario == "busy";
        };
        ((Stub)same).Handler = (method, args) =>
        {
            if (method.Name == "get_HasFunction") return Registered("same");
            if (method.Name != "InvokeFunc" || args is not [home]) unexpected = method.Name;
            calls.Add("same");
            if (scenario == "same threw") throw new InvalidOperationException("world list unavailable");
            return scenario != "cross DC";
        };
        ((Stub)travel).Handler = (method, args) =>
        {
            if (method.Name == "get_HasAction") return Registered("travel");
            // Count before throwing. A provider may have queued the trip before the call fails.
            calls.Add("travel");
            if (method.Name != "InvokeAction" || args is not [home, false, null, true, null, false, false])
                unexpected = $"{method.Name}({string.Join(", ", args)})";
            if (scenario == "travel threw") throw new InvalidOperationException("provider unloaded");
            return null;
        };

        void CheckAvailable(DependencyState state, string test, bool expected)
        {
            scenario = test;
            registrations.Clear();
            using var probe = new GatherBuddyBridge(pi);
            if (probe.HomeWorldAvailable(state) != expected || calls.Count != 0 || unexpected != null ||
                (expected && !registrations.SetEquals(["busy", "same", "travel"])))
                throw new InvalidOperationException($"Lifestream home availability: {state}, {test}, " +
                    $"calls={string.Join(", ", calls)}, unexpected={unexpected}");
        }
        foreach (var state in Enum.GetValues<DependencyState>())
            CheckAvailable(state, "all registered", state == DependencyState.Ready);
        foreach (var test in new[] { "missing busy", "missing same", "missing travel", "lookup threw", "registration threw" })
            CheckAvailable(DependencyState.Ready, test, false);
        CheckAvailable(DependencyState.Ready, "busy", true);
        Console.WriteLine("PASS: Lifestream home availability checks registration without invoking IPC.");

        using var bridge = new GatherBuddyBridge(pi);
        void Check(string test, params string[] expected)
        {
            scenario = test;
            calls.Clear();
            bool rejected = false;
            try { bridge.RequestHomeWorld(test == "blank world" ? " " : home); }
            catch (PluginMessageException) { rejected = true; }
            if (rejected != (test != "success") || !calls.SequenceEqual(expected) || unexpected != null)
                throw new InvalidOperationException($"Lifestream home: {test}, rejected={rejected}, " +
                    $"calls={string.Join(", ", calls)}, unexpected={unexpected}");
        }

        Check("blank world");
        Check("missing busy");
        Check("busy", "busy");
        Check("busy threw", "busy");
        Check("missing same", "busy");
        Check("cross DC", "busy", "same");
        Check("same threw", "busy", "same");
        Check("lookup threw", "busy");
        Check("missing travel", "busy");
        Check("travel threw", "busy", "same", "travel");
        Check("success", "busy", "same", "travel");
        Console.WriteLine("PASS: Lifestream same-DC return checks, exact arguments and single dispatch.");
    }
}
