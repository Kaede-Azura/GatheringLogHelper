using System.Numerics;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace GatheringLogHelper.Integration;

// GBR 7.5 binds its readonly delegates to individual Dalamud subscribers.
// Redirect only these subscribers for a GLH-owned leg. Other clients continue
// using the native channels, and the original IPC caller remains GBR.
internal sealed class NavexBridge
{
    private const string Prefix = "GatheringLogHelper.Navex.";
    private const string VNavmesh = "GatherBuddy.Plugin.VNavmesh";
    internal const int VNavmeshBackend = 2;
    internal static bool HasRouter(Assembly gbr) => gbr.GetType(VNavmesh + "+Raw") != null;
    internal static Backend? GetBackend(Assembly gbr) => HasRouter(gbr) ? new(gbr.GetType(VNavmesh, true)!) : null;
    internal static string SubscriberRoot(bool routed) => routed ? VNavmesh + "+Raw+" : VNavmesh + "+";
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly string[] Channels =
    [
        "Nav.IsReady", "Nav.PathfindCancelable", "Query.Mesh.NearestPoint", "Query.Mesh.PointOnFloor",
        "Path.IsRunning", "Path.ListWaypoints", "Path.Stop", "Path.MoveTo",
        "Path.GetMovementAllowed", "Path.NumWaypoints"
    ];

    private static PropertyInfo ChannelProperty(object handle) =>
        handle.GetType().GetProperty("Channel", Instance) ?? throw new MissingMemberException("IPC Channel");

    // Dalamud's Unregister* clears the channel unconditionally. Read back the
    // actual delegate before unregistering, so a later provider wins on reload.
    private sealed class Slot
    {
        internal readonly object Channel;
        private readonly PropertyInfo property;
        internal Delegate? Handler => (Delegate?)property.GetValue(Channel);

        internal Slot(object handle, bool action)
        {
            Channel = ChannelProperty(handle).GetValue(handle)
                ?? throw new MissingMemberException("IPC Channel");
            property = Channel.GetType().GetProperty(action ? "Action" : "Func", Instance)
                ?? throw new MissingMemberException("IPC delegate");
        }
    }

    private sealed record Binding(Slot Slot, Delegate Handler, Action Unregister,
        object Subscriber, PropertyInfo Channel, object Original)
    {
        internal bool Routed => ReferenceEquals(Channel.GetValue(Subscriber), Slot.Channel);
        internal bool OwnsHandler => ReferenceEquals(Handler, Slot.Handler);
    }

    private readonly IDalamudPluginInterface pi;
    private readonly Assembly gbr;
    internal Backend? Router { get; }
    private readonly NavexNavigation navigation;
    private readonly List<Binding> bindings = [];
    private readonly int thread = Environment.CurrentManagedThreadId;
    private Exception? fault;
    internal bool Bound { get; private set; }

    internal NavexBridge(IDalamudPluginInterface pi, INavexApi api, Assembly gbr, Action<string>? trace = null)
    {
        this.pi = pi;
        this.gbr = gbr;
        Router = GetBackend(gbr);
        var release = new Slot(pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release"), true);
        var original = release.Handler ?? throw new PluginMessageException("Navex 尚未就绪，请稍后重新检查。");
        // A fresh instance can reuse both the plan ID and map epoch.
        navigation = new(api, () => ReferenceEquals(original, release.Handler), trace);
    }

    internal static bool Available(IDalamudPluginInterface pi, bool routed = false)
    {
        foreach (var name in Channels.AsSpan(0, routed ? Channels.Length : 8))
        {
            var gate = pi.GetIpcSubscriber<object>(Prefix + name);
            if (gate.HasAction || gate.HasFunction) return false;
        }
        return true;
    }

    private static PluginMessageException Conflict() =>
        new("GBR 的 Navex 连接已改变或被占用，请重新检查。");

    // Newer GBR checks its backend before invoking any subscriber. With only Navex
    // loaded, keep the Raw route active just for the lifetime of our private bindings.
    // Use the real clock so GBR's own one-second timeout also bounds a missed cleanup.
    internal sealed class Backend(Type router)
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly PropertyInfo active = router.GetProperty("ActiveBackend", Static)!;
        private readonly FieldInfo selected = router.GetField("_cachedBackend", Static)!;
        private readonly FieldInfo ticks = router.GetField("_backendCacheTicks", Static)!;
        private long? written;
        private long nextCheck;

        private bool OwnsCache => written is { } stamp && (long)ticks.GetValue(null)! == stamp &&
            (int)selected.GetValue(null)! == VNavmeshBackend;

        private void SelectRaw(long now)
        {
            selected.SetValue(null, VNavmeshBackend);
            ticks.SetValue(null, now);
            written = now;
        }

        internal void Refresh()
        {
            long now = Environment.TickCount64;
            if (now < nextCheck) return;
            nextCheck = now + 250;
            int current = Convert.ToInt32(active.GetValue(null));
            if (current == VNavmeshBackend && !OwnsCache) return; // Native plugin already loaded.
            if (current is not (0 or VNavmeshBackend)) throw Conflict();
            SelectRaw(now);
        }

        // A plugin can load during a zone change, after our last check. Enabled=false
        // calls Path.Stop unconditionally. Never send that stop to a new backend.
        internal void Disable(Action disable)
        {
            if (Convert.ToInt32(active.GetValue(null)) is 0 or VNavmeshBackend) { disable(); return; }
            SelectRaw(Environment.TickCount64);
            try { disable(); }
            finally { Release(); }
        }

        internal void Release()
        {
            if (OwnsCache) ticks.SetValue(null, 0L); // Let GBR resolve its current plugins again.
            written = null;
            nextCheck = 0;
        }
    }

    private object Subscriber(string name, Type gateType)
    {
        int split = name.LastIndexOf('.');
        var owner = gbr.GetType(SubscriberRoot(Router != null) + name[..split].Replace('.', '+'));
        var field = owner?.GetField(name[(split + 1)..], BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (field?.GetValue(null) is not Delegate callback || callback.GetInvocationList().Length != 1)
            throw Conflict();
        var target = callback.Target;
        // EzIPC wraps a parameterless Action in a closure. The other
        // delegates point directly at InvokeFunc or InvokeAction.
        if (name == "Path.Stop")
            target = target?.GetType().GetField("provider", Instance)?.GetValue(target);
        else if (callback.Method.Name != (name == "Path.MoveTo" ? "InvokeAction" : "InvokeFunc"))
            throw Conflict();
        if (target is not ICallGateSubscriber || target.GetType() != gateType) throw Conflict();
        return target;
    }

    internal void Bind()
    {
        if (Bound || !Available(pi, Router != null)) throw Conflict();
        navigation.Tick(default);
        try
        {
            var ready = pi.GetIpcProvider<bool>(Prefix + Channels[0]);
            var find = pi.GetIpcProvider<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>(Prefix + Channels[1]);
            var nearest = pi.GetIpcProvider<Vector3, float, float, Vector3?>(Prefix + Channels[2]);
            var floor = pi.GetIpcProvider<Vector3, bool, float, Vector3?>(Prefix + Channels[3]);
            var running = pi.GetIpcProvider<bool>(Prefix + Channels[4]);
            var points = pi.GetIpcProvider<List<Vector3>>(Prefix + Channels[5]);
            var stop = pi.GetIpcProvider<object>(Prefix + Channels[6]);
            var move = pi.GetIpcProvider<List<Vector3>, bool, object>(Prefix + Channels[7]);

            Register(ready, ready.RegisterFunc, () => Invoke(ready, () => navigation.IsReady));
            Register(find, find.RegisterFunc, (Vector3 from, Vector3 to, bool fly, CancellationToken token) =>
                Invoke(find, () => navigation.Find(from, to, fly, token)) ?? Task.FromResult<List<Vector3>>([]));
            Register(nearest, nearest.RegisterFunc, (Vector3 point, float horizontal, float vertical) =>
                Invoke(nearest, () => navigation.Nearest(point, horizontal, vertical)));
            // Combined landing paths are disabled. Never invent a floor above the caller.
            Register(floor, floor.RegisterFunc, (Vector3 point, bool _, float extent) =>
                Invoke(floor, () => navigation.Nearest(point, extent, 10000) is { } p && p.Y <= point.Y ? p : (Vector3?)null));
            Register(running, running.RegisterFunc, () => Invoke(running, () => navigation.Running));
            Register(points, points.RegisterFunc, () => Invoke(points, navigation.Waypoints) ?? []);
            Register(stop, stop.RegisterAction, () => { Invoke(stop, () => { navigation.Stop(); return true; }); }, true);
            Register(move, move.RegisterAction, (List<Vector3> path, bool fly) =>
                { Invoke(move, () => { navigation.Move(path, fly); return true; }); }, true);
            if (Router != null)
            {
                var allowed = pi.GetIpcProvider<bool>(Prefix + Channels[8]);
                var count = pi.GetIpcProvider<int>(Prefix + Channels[9]);
                Register(allowed, allowed.RegisterFunc, () => Invoke(allowed, () => navigation.MovementAllowed));
                Register(count, count.RegisterFunc, () => Invoke(count, () => navigation.Waypoints().Count));
                Router.Refresh();
            }
            Bound = true;
        }
        catch
        {
            Unbind();
            throw;
        }
    }

    private void Register<T>(ICallGateProvider gate, Action<T> register, T handler, bool action = false)
        where T : Delegate
    {
        var name = Channels[bindings.Count];
        var slot = new Slot(gate, action);
        if (gate is not ICallGateSubscriber { HasAction: false, HasFunction: false } ||
            !Equals(slot.Channel.GetType().GetProperty("Name", Instance)?.GetValue(slot.Channel), Prefix + name))
            throw Conflict();
        var subscriber = Subscriber(name, gate.GetType());
        var property = ChannelProperty(subscriber);
        var original = property.GetValue(subscriber);
        var native = pi.GetIpcSubscriber<object>("vnavmesh." + name);
        if (!property.CanWrite || original == null || !ReferenceEquals(original, ChannelProperty(native).GetValue(native)))
            throw Conflict();
        var binding = new Binding(slot, handler, action ? gate.UnregisterAction : gate.UnregisterFunc,
            subscriber, property, original);
        bindings.Add(binding);
        register(handler);
        if (!binding.OwnsHandler || !ReferenceEquals(original, property.GetValue(subscriber))) throw Conflict();
        property.SetValue(subscriber, slot.Channel);
        if (!binding.Routed) throw Conflict();
    }

    private T? Invoke<T>(ICallGateProvider gate, Func<T> call)
    {
        if (fault != null || !Bound || Environment.CurrentManagedThreadId != thread ||
            !string.Equals(gate.GetContext()?.SourcePlugin?.InternalName, StartupStatus.PluginName,
                StringComparison.OrdinalIgnoreCase)) return default;
        try { return call(); }
        catch (Exception ex)
        {
            // Surface plugin errors through GLH's guarded tick, not GBR's update.
            fault = ex;
            return default;
        }
    }

    internal void Tick(Vector3 destination, float landingDistance = 0)
    {
        if (fault != null)
            throw fault as PluginMessageException ?? new PluginMessageException("Navex 操作失败，已停止。请检查导航状态。", fault);
        foreach (var binding in bindings)
            if (!binding.OwnsHandler || !binding.Routed) throw Conflict();
        if (Bound) Router?.Refresh();
        navigation.Tick(destination, landingDistance);
    }

    internal Vector3? Nearest(Vector3 point, float horizontal, float vertical) =>
        Bound ? navigation.Nearest(point, horizontal, vertical) : null;

    internal void Cancel() => navigation.Cancel();

    internal void Unbind()
    {
        Bound = false;
        try { navigation.Cancel(); }
        finally
        {
            Exception? failure = null;
            try { Router?.Release(); }
            catch (Exception ex) { failure = ex; }
            foreach (var binding in bindings)
            {
                try
                {
                    if (binding.Routed) binding.Channel.SetValue(binding.Subscriber, binding.Original);
                }
                catch (Exception ex) { failure ??= ex; }
                try
                {
                    if (binding.OwnsHandler) binding.Unregister();
                }
                catch (Exception ex) { failure ??= ex; }
            }
            bindings.Clear();
            if (failure != null) throw new PluginMessageException("无法恢复 GBR 的导航连接，请重新加载 GBR。", failure);
        }
    }
}
