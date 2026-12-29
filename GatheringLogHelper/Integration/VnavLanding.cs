using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace GatheringLogHelper.Integration;

// GBR 7.5.8.1501 forces a direct flight whenever the standing position differs
// from the node. Only replace that first, unconsumed request. GBR still owns
// path execution, cancellation, landing, interaction and all fallback attempts.
internal sealed class VnavLanding
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static readonly string[] Names =
    [
        "task", "cts", "destination", "pathDestination", "interactionNode", "activePathEnd", "landAtNode",
        "landing", "retriedDirect", "flying", "mountingUp", "direct", "offset", "stage", "lastTry",
        "groundWaypointCount", "landingPoint", "retryStart", "farNodeLocation", "farNodeMarker"
    ];

    // Metadata only. Keep all references to the collectible GBR assembly on the session.
    internal static bool Supports(Type owner)
    {
        try
        {
            return owner.FullName == "GatherBuddy.AutoGather.AutoGather" &&
                owner.Assembly.GetName() is { Name: "GatherBuddyReborn", Version: { } version } &&
                version == new Version(7, 5, 8, 1501) &&
                Layout(owner) is { FullName: "GatherBuddy.Interfaces.ILocation" } location &&
                location.Assembly.GetName().Name == "GatherBuddy.GameData";
        }
        catch (Exception) { return false; }
    }

    // Validate even the unused tail. Several adjacent fields have the same type.
    private static Type? Layout(Type owner)
    {
        var field = owner.GetField("_navState", Private);
        if (field is not { IsPrivate: true, IsInitOnly: false } ||
            field.GetCustomAttribute<TupleElementNamesAttribute>()?.TransformNames is not { Count: 39 } names ||
            !names.Take(20).SequenceEqual(Names) || names.Skip(20).Any(n => n != null)) return null;

        const BindingFlags nested = BindingFlags.Public | BindingFlags.NonPublic;
        var path = owner.GetNestedType("NavigationPath", nested);
        var landing = owner.GetNestedType("NodeLanding", nested);
        var stage = owner.GetNestedType("PathfindingStage", nested);
        var location = field.FieldType.GetField("Rest")?.FieldType.GetField("Rest")?.FieldType.GetField("Item5")?.FieldType;
        if (path is not { IsClass: true } || landing is not { IsClass: true } ||
            stage is not { IsEnum: true } || Enum.GetUnderlyingType(stage) != typeof(int) ||
            Enum.GetName(stage, 0) != "InitialCombinedPathfinding" || location is not { IsInterface: true }) return null;

        var tail = typeof(ValueTuple<,,,,,>).MakeGenericType(typeof(long), typeof(int), typeof(Vector3),
            typeof(Vector3), location, typeof(Vector2?));
        var rest = typeof(ValueTuple<,,,,,,,>).MakeGenericType(landing, typeof(bool), typeof(bool), typeof(bool),
            typeof(bool), typeof(bool), stage, tail);
        var state = typeof(ValueTuple<,,,,,,,>).MakeGenericType(typeof(Task<>).MakeGenericType(path),
            typeof(CancellationTokenSource), typeof(Vector3), typeof(Vector3), typeof(Vector3?), typeof(Vector3), typeof(bool), rest);
        bool Getter(string name, bool shared = false) => owner.GetProperty(name)?.GetMethod is { IsPublic: true } m &&
            m.IsStatic == shared && m.DeclaringType == owner && m.ReturnType == typeof(bool) && m.GetParameters().Length == 0;
        bool Method(string name, params Type[] args) => owner.GetMethod(name, Private | BindingFlags.ExactBinding, args)
            is { IsPrivate: true, IsGenericMethod: false } m && m.ReturnType == typeof(void);
        return field.FieldType == state && Getter("Enabled") && Getter("Waiting") && Getter("IsPathGenerating") &&
            Getter("IsPathing", true) && Method("StopPathfinding") && Method("StartPathfinding", typeof(float))
            ? location : null;
    }

    internal static VnavLanding? Create(object auto, Action<string>? trace)
    {
        if (Supports(auto.GetType()))
        {
            try { return new VnavLanding(auto, trace); }
            catch (Exception e) { trace?.Invoke($"vnavmesh 组合寻路适配失败，保留 GBR 原生路径。{e.Message}"); }
        }
        else trace?.Invoke("当前 GBR 版本或路径结构不支持组合寻路适配，保留 GBR 原生路径。");
        return null;
    }

    private readonly object auto;
    private readonly Action<string>? trace;
    private readonly FieldInfo field;
    private readonly Func<bool> generating, enabled, waiting, pathing;
    private readonly Func<Task?> current;
    private readonly Action stop, useCombined;
    private readonly Action<float> start;
    private Task? observed;

    internal VnavLanding(object auto, Action<string>? trace)
    {
        this.auto = auto;
        this.trace = trace;
        var type = auto.GetType();
        if (Layout(type) == null) throw new ArgumentException("Incompatible GBR navigation state.");
        Func<bool> Getter(string name) => type.GetProperty(name)!.GetMethod!.CreateDelegate<Func<bool>>(auto);
        generating = Getter("IsPathGenerating");
        enabled = Getter("Enabled");
        waiting = Getter("Waiting");
        pathing = type.GetProperty("IsPathing")!.GetMethod!.CreateDelegate<Func<bool>>();
        stop = type.GetMethod("StopPathfinding", Private, [])!.CreateDelegate<Action>(auto);
        start = type.GetMethod("StartPathfinding", Private, [typeof(float)])!.CreateDelegate<Action<float>>(auto);
        field = type.GetField("_navState", Private)!;
        var state = Expression.Field(Expression.Constant(auto), field);
        current = Expression.Lambda<Func<Task?>>(Expression.Field(state, "Item1")).Compile();
        var direct = Expression.Field(Expression.Field(state, "Rest"), "Item5");
        useCombined = Expression.Lambda<Action>(Expression.Assign(direct, Expression.Constant(false))).Compile();
    }

    internal void Tick(float distance, Vector3 player, Func<bool>? canReplan = null)
    {
        if (!generating()) { observed = null; return; }
        var task = current();
        if (task == null || task == observed) return;
        observed = task;
        if (distance is not (> 0 and <= 50) || task.IsCanceled || task.IsFaulted || !enabled() || waiting()) return;

        // ITuple flattens the two Rest containers. Read once per new request, never per frame.
        var s = (ITuple)field.GetValue(auto)!;
        if (s[1] is not CancellationTokenSource { IsCancellationRequested: false } cts ||
            s[2] is not Vector3 node || node == default || s[3] is not Vector3 target || target == default ||
            s[4] is not Vector3 interaction || interaction != node || node == target ||
            s[5] is not Vector3 end || end != default || s[6] is not true || s[7] != null ||
            // No retry, flying, already mounted, direct and corrected.
            s[8] is not false || s[9] is not true || s[10] is not false || s[11] is not true || s[12] is not true ||
            Convert.ToInt32(s[13]) != 0 || s[14] is not 0L || s[15] is not 0) return;

        var correction = target - node;
        float horizontal = (correction with { Y = 0 }).Length();
        float length = ((player - target) with { Y = 0 }).Length();
        if (!(horizontal <= 3.001f && MathF.Abs(correction.Y) <= 2.5f) ||
            !float.IsFinite(player.Y) || !float.IsFinite(length) || length <= distance + 2) return;
        if (pathing() || canReplan?.Invoke() == false || current() != task || cts.IsCancellationRequested) return;

        // StopPathfinding clears task and cts. Never write back the stale tuple or
        // call StopNavigation, which would lose the corrected target and original node.
        stop();
        useCombined();
        start(distance);
        observed = current();
        trace?.Invoke($"vnavmesh 组合寻路，提前 {distance:0.#} 米降落后步行至 GBR 校正站位 {target}。");
    }
}
