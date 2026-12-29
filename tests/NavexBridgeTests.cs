using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static class NavexBridgeTests
{
    private const string Native = "vnavmesh.";
    private const string Private = "GatheringLogHelper.Navex.";

    // Mimic EzIPC's actual delegate targets, including the parameterless
    // Action closure used by GBR for Path.Stop.
    private sealed class Gbr : Assembly
    {
        public static Func<bool> IsReady = null!, IsRunning = null!;
        public static Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> PathfindCancelable = null!;
        public static Func<Vector3, float, float, Vector3?> NearestPoint = null!;
        public static Func<Vector3, bool, float, Vector3?> PointOnFloor = null!;
        public static Func<List<Vector3>> ListWaypoints = null!;
        public static Func<bool> GetMovementAllowed = null!;
        public static Func<int> NumWaypoints = null!;
        public static Action Stop = null!;
        public static Action<List<Vector3>, bool> MoveTo = null!;
        internal readonly Dictionary<string, object> Subscribers;
        private readonly bool routed;

        public override Type? GetType(string name, bool throwOnError, bool ignoreCase)
        {
            const string root = "GatherBuddy.Plugin.VNavmesh";
            if (routed && name == root) return typeof(Router);
            if (routed && name == root + "+Raw") return typeof(Gbr);
            string prefix = routed ? root + "+Raw+" : root + "+";
            return name.StartsWith(prefix, StringComparison.Ordinal) && name[prefix.Length..] is
                "Nav" or "Query+Mesh" or "Path" ? typeof(Gbr) : null;
        }

        internal Gbr(IDalamudPluginInterface pi, bool routed = false)
        {
            this.routed = routed;
            IsReady = pi.GetIpcSubscriber<bool>(Native + "Nav.IsReady").InvokeFunc;
            PathfindCancelable = pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>(
                Native + "Nav.PathfindCancelable").InvokeFunc;
            NearestPoint = pi.GetIpcSubscriber<Vector3, float, float, Vector3?>(Native + "Query.Mesh.NearestPoint").InvokeFunc;
            PointOnFloor = pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>(Native + "Query.Mesh.PointOnFloor").InvokeFunc;
            IsRunning = pi.GetIpcSubscriber<bool>(Native + "Path.IsRunning").InvokeFunc;
            ListWaypoints = pi.GetIpcSubscriber<List<Vector3>>(Native + "Path.ListWaypoints").InvokeFunc;
            var provider = pi.GetIpcSubscriber<object>(Native + "Path.Stop");
            Stop = () => provider.InvokeAction();
            MoveTo = pi.GetIpcSubscriber<List<Vector3>, bool, object>(Native + "Path.MoveTo").InvokeAction;
            Subscribers = new()
            {
                ["Nav.IsReady"] = IsReady.Target!, ["Nav.PathfindCancelable"] = PathfindCancelable.Target!,
                ["Query.Mesh.NearestPoint"] = NearestPoint.Target!, ["Query.Mesh.PointOnFloor"] = PointOnFloor.Target!,
                ["Path.IsRunning"] = IsRunning.Target!, ["Path.ListWaypoints"] = ListWaypoints.Target!,
                ["Path.Stop"] = provider, ["Path.MoveTo"] = MoveTo.Target!
            };
            if (!routed) return;
            GetMovementAllowed = pi.GetIpcSubscriber<bool>(Native + "Path.GetMovementAllowed").InvokeFunc;
            NumWaypoints = pi.GetIpcSubscriber<int>(Native + "Path.NumWaypoints").InvokeFunc;
            Subscribers["Path.GetMovementAllowed"] = GetMovementAllowed.Target!;
            Subscribers["Path.NumWaypoints"] = NumWaypoints.Target!;
        }
    }

    // Model GBR's plugin detection before the Raw IPC delegates can be reached.
    private static class Router
    {
        internal static int _cachedBackend;
        internal static long _backendCacheTicks;
        internal static int ActiveBackend => _backendCacheTicks == 0 ? 0 : _cachedBackend;
    }

    private sealed class Api : INavexApi
    {
        public bool Registered { get; set; } = true;
        public bool Ready { get; set; }
        public long Epoch { get; set; } = 10;
        public ulong Current { get; set; }
        public ulong Created;
        public int Mode;
        public int State = 1;
        public List<ulong> Released = [];
        public Vector3? Nearest(Vector3 p, Vector3 extents) => p - extents;
        public ulong Create(Vector3 from, Vector3 to, int mode, float tolerance)
        {
            Mode = mode;
            return ++Created;
        }
        public (int, List<Vector3>) Info(ulong id) => (State, [Vector3.One, Vector3.UnitY]);
        public bool Execute(ulong id)
        {
            if (Current != 0 || id != Created || State != 2) throw new Exception("Unsafe plan takeover");
            Current = id;
            return true;
        }
        public void Release(ulong id)
        {
            Released.Add(id);
            if (Current == id) Current = 0;
        }
    }

    // Private, isolated Dalamud channels. Exercise real registration, context,
    // delegate identity and unregister behavior without a live plugin manager.
    private class Host : DispatchProxy
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Assembly Dalamud = typeof(ICallGateProvider).Assembly;
        private static readonly Type Channel = Dalamud.GetType("Dalamud.Plugin.Ipc.Internal.CallGateChannel", true)!;
        private readonly Dictionary<string, object> channels = [];
        internal string Caller = StartupStatus.PluginName;
        internal string? FailBinding;

        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "get_InternalName") return Caller;
            if (method.Name is not ("GetIpcSubscriber" or "GetIpcProvider")) throw new NotSupportedException(method.Name);
            string key = (string)args![0]!;
            if (method.Name == "GetIpcProvider" && key == FailBinding) throw new InvalidOperationException("mock reload");
            if (!channels.TryGetValue(key, out var channel))
                channels[key] = channel = Activator.CreateInstance(Channel, key)!;
            var types = method.GetGenericArguments();
            var type = Dalamud.GetType($"Dalamud.Plugin.Ipc.Internal.CallGatePubSub`{types.Length}", true)!
                .MakeGenericType(types);
            // The normal constructor resolves the process-global Dalamud service.
            var gate = RuntimeHelpers.GetUninitializedObject(type);
            type.BaseType!.GetProperty("Channel", Flags)!.SetValue(gate, channel);
            return gate;
        }

        internal Gbr Gbr = null!;
        private object Destination(string key)
        {
            var subscriber = Gbr.Subscribers[key];
            return subscriber.GetType().GetProperty("Channel", Flags)!.GetValue(subscriber)!;
        }

        internal bool Routed(string prefix) =>
            Gbr.Subscribers.Keys.All(key => ReferenceEquals(Destination(key), channels[prefix + key]));

        internal void Redirect(string key, string channel)
        {
            var subscriber = Gbr.Subscribers[key];
            subscriber.GetType().GetProperty("Channel", Flags)!.SetValue(subscriber, channels[channel]);
        }

        internal T Handler<T>(string key, bool action = false) where T : Delegate
        {
            var channel = Destination(key);
            var source = Create<IExposedPlugin, Host>();
            ((Host)source).Caller = Caller;
            Channel.GetMethod("SetInvocationContext", Flags)!.Invoke(channel, [new IpcContext { SourcePlugin = source }]);
            return (T)Channel.GetProperty(action ? "Action" : "Func", Flags)!.GetValue(channel)!;
        }
    }

    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception($"Navex bridge: {label}");
            ++count;
        }
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (PluginMessageException) { ++count; return; }
            throw new Exception($"Navex bridge accepted {label}");
        }

        var pi = DispatchProxy.Create<IDalamudPluginInterface, Host>();
        var host = (Host)pi;
        var release = pi.GetIpcProvider<ulong, object>("Navex.Plan.Release");
        release.RegisterAction(_ => { });
        var api = new Api();
        host.Gbr = new Gbr(pi);
        var bridge = new NavexBridge(pi, api, host.Gbr);
        bridge.Bind();
        Check(bridge.Bound && host.Routed(Private) && !pi.GetIpcSubscriber<bool>(Native + "Path.IsRunning").HasFunction,
            "Navex alone leaves native channels empty");
        bridge.Unbind();
        Check(host.Routed(Native) && NavexBridge.Available(pi), "restore all eight GBR subscriptions");
        var runGate = pi.GetIpcProvider<bool>(Native + "Path.IsRunning");
        var nativeClient = pi.GetIpcSubscriber<bool>(Native + "Path.IsRunning");
        int nativeStops = 0;
        pi.GetIpcProvider<object>(Native + "Path.Stop").RegisterAction(() => ++nativeStops);
        var otherStop = pi.GetIpcSubscriber<object>(Native + "Path.Stop");
        Func<bool> other = () => true;
        runGate.RegisterFunc(other);
        var privateGate = pi.GetIpcProvider<bool>(Private + "Path.IsRunning");
        privateGate.RegisterFunc(other);
        Reject(bridge.Bind, "existing private provider");
        Check(!bridge.Bound && host.Routed(Native) && !NavexBridge.Available(pi), "no overwriting");
        privateGate.UnregisterFunc();
        host.FailBinding = Private + "Path.MoveTo";
        try { bridge.Bind(); throw new Exception("Missing channel unexpectedly bound"); }
        catch (InvalidOperationException ex) when (ex.Message == "mock reload") { }
        Check(!bridge.Bound && NavexBridge.Available(pi) && host.Routed(Native), "setup failure leaves all channels free");
        host.FailBinding = null;
        var stop = Gbr.Stop;
        Gbr.Stop = () => { };
        Reject(bridge.Bind, "unexpected Path.Stop closure");
        Gbr.Stop = stop;
        Check(!bridge.Bound && NavexBridge.Available(pi) && host.Routed(Native), "partial registration rolls back");
        host.Redirect("Path.MoveTo", Native + "Path.IsRunning");
        Reject(bridge.Bind, "GBR already rerouted by another plugin");
        Check(!bridge.Bound && NavexBridge.Available(pi) && !host.Routed(Native), "rollback preserves foreign target");
        host.Redirect("Path.MoveTo", Native + "Path.MoveTo");
        bridge.Bind();
        host.Redirect("Path.IsRunning", Native + "Nav.IsReady");
        Reject(() => bridge.Tick(default), "external subscriber reassignment");
        bridge.Unbind();
        Check(!host.Routed(Native) && NavexBridge.Available(pi), "unbind preserves new target");
        host.Redirect("Path.IsRunning", Native + "Path.IsRunning");
        bridge.Bind();
        privateGate.RegisterFunc(other);
        Reject(() => bridge.Tick(default), "external private provider replacement");
        bridge.Unbind();
        Check(host.Routed(Native) && !NavexBridge.Available(pi) &&
            pi.GetIpcSubscriber<bool>(Private + "Path.IsRunning").InvokeFunc(), "preserve replacement provider");
        privateGate.UnregisterFunc();
        api.Current = 42;
        Reject(bridge.Bind, "foreign route");
        api.Current = 0;
        bridge.Bind();

        Task<List<Vector3>> Find(bool fly = true, CancellationToken token = default) =>
            host.Handler<Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>>("Nav.PathfindCancelable")
                (Vector3.One, Vector3.UnitY, fly, token);
        void Move(List<Vector3> points, bool fly = true) =>
            host.Handler<Action<List<Vector3>, bool>>("Path.MoveTo", true)(points, fly);
        void Stop() => host.Handler<Action>("Path.Stop", true)();
        bool Running() => host.Handler<Func<bool>>("Path.IsRunning")();
        Check(host.Routed(Private) && nativeClient.InvokeFunc() && !Running(),
            "GBR routes via Navex while another subscriber still sees vnavmesh");
        void Start()
        {
            var plan = Find();
            bridge.Tick(Vector3.UnitY);
            Check(plan.IsCompletedSuccessfully, "GBR receives plan");
            Stop();
            Move(plan.Result);
            Check(Running(), "Navex owns route");
        }

        host.Caller = "NotGatherBuddyReborn";
        Check(Find().Result.Count == 0, "foreign caller");
        host.Caller = StartupStatus.PluginName;
        var pending = Find(false);
        bridge.Tick(Vector3.UnitY);
        Check(!pending.IsCompleted && api.Created == 0, "wait for mesh");
        api.Ready = true;
        bridge.Tick(Vector3.UnitY);
        Check(!pending.IsCompleted && api.Mode == 1 && api.Created == 1, "ground request");
        api.State = 2;
        bridge.Tick(Vector3.UnitY);
        Check(pending.IsCompletedSuccessfully, "ready");
        Stop(); // GBR always calls Stop before MoveTo.
        Move([.. pending.Result], false);
        Check(api.Current == 0, "unrelated waypoints ignored");
        Move(pending.Result, false);
        Check(api.Current == 1 && Running() && nativeStops == 0, "GBR Stop before Move never stops vnavmesh");
        otherStop.InvokeAction();
        Check(nativeStops == 1 && api.Current == 1 && Running(), "native Stop cannot cancel the Navex plan");
        host.Caller = "Other";
        Stop();
        Check(!Running() && api.Current == 1, "ignore unrelated stops");
        host.Caller = StartupStatus.PluginName;
        bridge.Tick(default);
        Check(!Running() && api.Released.SequenceEqual([1UL]), "GBR destination cleared without Stop");
        using var cancel = new CancellationTokenSource();
        api.State = 1;
        pending = Find(true, cancel.Token);
        bridge.Tick(Vector3.UnitY);
        cancel.Cancel();
        bridge.Tick(Vector3.UnitY);
        Check(api.Mode == 0 && pending.IsCanceled && api.Released.Last() == 2, "cancel hybrid plan");
        api.State = 8;
        pending = Find();
        bridge.Tick(Vector3.UnitY);
        Check(pending.Result.Count == 0 && api.Released.Last() == 3, "never execute a partial path");
        api.State = 2;
        pending = Find();
        bridge.Tick(Vector3.UnitY);
        api.Epoch++;
        Move(pending.Result);
        Check(api.Current == 0 && api.Released.Last() == 3, "stale map plan");
        Start();
        api.Current = 91;
        Reject(() => bridge.Tick(Vector3.UnitY), "lost ownership");
        bridge.Unbind();
        Check(api.Current == 91 && api.Released.Last() == 5 && NavexBridge.Available(pi), "leave new owner untouched");
        api.Current = 0;
        bridge.Bind();
        Start();
        api.Registered = false;
        Reject(() => bridge.Tick(Vector3.UnitY), "missing query");
        bridge.Unbind();
        Check(api.Current == 0 && api.Released.Last() == 6, "still release with missing query");
        api.Registered = true;
        bridge.Bind();
        Start();
        release.RegisterAction(_ => { });
        Reject(() => bridge.Tick(Vector3.UnitY), "new Navex generation");
        Func<bool> replacement = () => false;
        runGate.RegisterFunc(replacement);
        bridge.Unbind();
        Check(api.Released.Last() == 6 && host.Routed(Native) && NavexBridge.Available(pi) &&
            ReferenceEquals(replacement, host.Handler<Func<bool>>("Path.IsRunning")),
            "no release after reload, no unregistering replacement");
        Gbr.Stop();
        Check(nativeStops == 2, "GBR Stop closure returns to native provider");

        pi = DispatchProxy.Create<IDalamudPluginInterface, Host>();
        host = (Host)pi;
        pi.GetIpcProvider<ulong, object>("Navex.Plan.Release").RegisterAction(_ => { });
        host.Gbr = new Gbr(pi, routed: true);
        api = new Api { Ready = true, State = 2 };
        bridge = new NavexBridge(pi, api, host.Gbr);
        var countGate = pi.GetIpcProvider<int>(Private + "Path.NumWaypoints");
        countGate.RegisterFunc(() => 10);
        Reject(bridge.Bind, "occupied raw waypoint channel");
        Check(Router.ActiveBackend == 0 && host.Routed(Native), "no backend change on setup failure");
        countGate.UnregisterFunc();
        bridge.Bind();
        Check(Router.ActiveBackend == 2 && host.Routed(Private) && host.Gbr.Subscribers.Count == 10 &&
              !pi.GetIpcSubscriber<bool>(Native + "Nav.IsReady").HasFunction, "Navex alone through GBR's router");
        bool Allowed() => host.Handler<Func<bool>>("Path.GetMovementAllowed")();
        int Waypoints() => host.Handler<Func<int>>("Path.NumWaypoints")();
        Start();
        Check(Allowed() && Waypoints() == 2, "raw navigation reads the current plan");
        api.State = 4;
        Check(!Allowed(), "paused Navex plan");
        Stop();
        Move([Vector3.UnitY], false);
        Check(Allowed() && Waypoints() == 0 && api.Current == 0, "allow dismount without reusing a stopped plan");
        bridge.Unbind();
        Check(Router.ActiveBackend == 0 && host.Routed(Native) && NavexBridge.Available(pi, routed: true),
            "release the temporary backend and all ten subscriptions");
        Router._cachedBackend = 1;
        Router._backendCacheTicks = 42;
        Reject(bridge.Bind, "NavReborn takes priority over raw IPC");
        Check(Router.ActiveBackend == 1 && host.Routed(Native), "do not take over NavReborn");
        int stopped = 0;
        bridge.Router!.Disable(() => stopped = Router.ActiveBackend);
        Check(stopped == 2 && Router._backendCacheTicks == 0, "shutdown never targets a newly loaded NavReborn");
        Router._cachedBackend = 2;
        Router._backendCacheTicks = 42;
        bridge.Bind();
        bridge.Unbind();
        Check(Router._backendCacheTicks == 42, "leave a native backend untouched");
        Router._backendCacheTicks = 0;
        bridge.Bind();
        Router._backendCacheTicks = 43;
        bridge.Unbind();
        Check(Router._backendCacheTicks == 43, "preserve cache replaced during a leg");
        Console.WriteLine($"PASS: {count} Navex route, caller, ownership, reload and cancellation checks.");
    }
}
