using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static class NavexIpcTests
{
    // Only the Dalamud interface and its subscriber handles are mocked. The production
    // client must bind the actual channel names, argument types and return types.
    private class Stub : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
    }

    internal static void Run()
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"Navex IPC: {label}");
        }

        const ulong id = (ulong)long.MaxValue + 7;
        var from = new Vector3(1, 2, 3);
        var to = new Vector3(10, 11, 12);
        var extents = new Vector3(3, 8, 3);
        ulong released = 0;
        var endpoints = new Dictionary<string, Delegate>
        {
            ["Navex.Nav.SessionEpoch"] = () => 42L,
            ["Navex.Nav.IsReady"] = () => false,
            ["Navex.Move.CurrentPlanID"] = () => id,
            ["Navex.Query.Ground.NearestPoint"] = (Vector3 p, Vector3 e) => p == to && e == extents ? (Vector3?)from : null,
            ["Navex.Plan.Create"] = (Vector3 a, Vector3 b, int mode, float tol) =>
                a == from && b == to && mode == 1 && tol == 0.25f ? id : 0UL,
            ["Navex.Plan.GetInfo"] = (ulong plan) => (plan == id ? 2 : 0, 1, 0, 1, -1, (Vector3?)to, new List<Vector3> { to }),
            ["Navex.Move.Execute"] = (ulong plan) => plan == id,
            ["Navex.Plan.Release"] = (ulong plan) => { released = plan; }
        };
        int calls = 0;
        string? unavailable = null;
        var pi = DispatchProxy.Create<IDalamudPluginInterface, Stub>();
        ((Stub)pi).Handler = (method, args) =>
        {
            Check(method.Name == "GetIpcSubscriber", method.Name);
            var key = (string)args.Single()!;
            var endpoint = endpoints[key];
            bool action = endpoint.Method.ReturnType == typeof(void);
            var signature = endpoint.GetType().GetGenericArguments();
            if (action) signature = [.. signature, typeof(object)];
            Check(method.GetGenericArguments().SequenceEqual(signature), $"signature of {key}");
            var gate = (Stub)DispatchProxy.Create(method.ReturnType, typeof(Stub));
            gate.Handler = (op, parameters) =>
            {
                if (op.Name == (action ? "get_HasAction" : "get_HasFunction")) return unavailable != key;
                Check(op.Name == (action ? "InvokeAction" : "InvokeFunc"), $"{key} via {op.Name}");
                calls++;
                return endpoint.DynamicInvoke(parameters);
            };
            return gate;
        };

        INavexApi api = new NavexIpc(pi);
        Check(api.Registered, "registered while mesh is building");
        foreach (var key in endpoints.Keys)
        {
            unavailable = key;
            Check(!api.Registered, $"missing {key}");
        }
        unavailable = null;
        Check(api.Registered && calls == 0, "probing and rechecking do not invoke providers");
        Check(api.Epoch == 42 && !api.Ready && api.Current == id, "session and current plan");
        Check(api.Nearest(to, extents) == from && api.Nearest(from, extents) == null, "nullable nearest point");
        Check(api.Create(from, to, 1, 0.25f) == id && api.Create(to, from, 1, 0.25f) == 0, "plan request");
        var info = api.Info(id);
        Check(info.State == 2 && info.Waypoints.SequenceEqual([to]), "full plan tuple");
        Check(api.Execute(id) && !api.Execute(id - 1), "execute returns provider result");
        api.Release(id);
        Check(released == id, "release by plan ID");
        Console.WriteLine("PASS: Navex IPC registration, provider availability and typed plan calls.");
    }
}
