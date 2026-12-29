using System.Numerics;

namespace GatheringLogHelper.Integration;

// GBR asks for a path, then calls Stop and MoveTo with the returned list. Keep
// Navex's original plan, including takeoff/landing actions, across that handoff.
// All IPC and task completions run on the framework thread.
internal sealed class NavexNavigation(INavexApi api, Func<bool> sameProvider, Action<string>? trace = null)
{
    private const int Hybrid = 0, Ground = 1;
    private const int Planning = 1, Ready = 2, Paused = 4, Arrived = 5;
    private sealed record WalkPlan(ulong Id, Vector3 Landing)
    {
        internal List<Vector3>? Points;
    }

    private sealed record Request(Vector3 From, Vector3 To, bool Fly, CancellationToken Token)
    {
        internal readonly TaskCompletionSource<List<Vector3>> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ulong Id;
        internal long? Epoch;
        internal List<Vector3>? Points;
        internal WalkPlan? Walk;
        internal int LandingAttempts, MaxLandingAttempts;
    }

    private Request? pending;
    private Request? moving;

    internal void CheckProvider()
    {
        if (!sameProvider() || !api.Registered)
            throw new PluginMessageException("Navex 已卸载或重新加载，采集已停止。请重新检查后再开始。");
    }

    private void CheckCurrent()
    {
        CheckProvider();
        var current = api.Current;
        if (current != 0 && current != moving?.Id)
            throw new PluginMessageException("Navex 正在执行其他移动任务，请先结束该任务再开始采集。");
    }

    internal bool IsReady { get { CheckProvider(); return api.Ready; } }

    // Navex clears Current on arrival. Keep GBR from replanning in the frame
    // between a confirmed landing and GLH starting the final walk.
    private bool CanWalk(Request plan) => plan.Walk != null && !plan.Token.IsCancellationRequested &&
        api.Info(plan.Id).State == Arrived;
    internal bool Running
    {
        get
        {
            if (moving is not { } plan || !sameProvider() || api.Epoch != plan.Epoch) return false;
            ulong current = api.Current;
            return current == plan.Id || current == 0 && CanWalk(plan);
        }
    }

    // GBR checks this even after Path.Stop, while landing and dismounting.
    internal bool MovementAllowed => !Running || api.Info(moving!.Id).State != Paused;

    internal Vector3? Nearest(Vector3 point, float horizontal, float vertical) =>
        IsReady ? api.Nearest(point, new(horizontal, vertical, horizontal)) : null;

    internal List<Vector3> Waypoints()
    {
        if (!Running) return [];
        var remaining = api.Info(moving!.Id).Waypoints;
        return moving.Walk?.Points is { } walk ? [.. remaining, .. walk] : remaining;
    }

    internal Task<List<Vector3>> Find(Vector3 from, Vector3 to, bool fly, CancellationToken token)
    {
        CheckCurrent();
        Cancel();
        if (token.IsCancellationRequested) return Task.FromCanceled<List<Vector3>>(token);
        pending = new(from, to, fly, token);
        return pending.Completion.Task;
    }

    private static float Horizontal(Vector3 a, Vector3 b) => ((a - b) with { Y = 0 }).Length();

    private Vector3? LandingPoint(Request request, Vector3 node, float distance)
    {
        if (!request.Fly || !float.IsFinite(distance) || distance <= 0) return null;
        // CurrentDestination is the original node. Only split a request to that
        // node or a GBR standing position within its horizontal/vertical limits.
        var correction = request.To - node;
        if (!(Horizontal(request.To, node) <= 3.001f && MathF.Abs(correction.Y) <= 2.5f)) return null;
        var approach = (request.From - request.To) with { Y = 0 };
        float length = approach.Length();
        if (!float.IsFinite(length) || length <= distance + 2) return null;
        var direction = approach / length;
        var candidate = request.To + direction * distance;
        // GBR can interact inside 3.5 m and skip the walk. A standing position
        // behind the node can put a 6 m approach just 3 m from it. Extend that
        // approach towards the player, preserving deliberately short settings.
        if (distance >= 4 && Horizontal(candidate, node) < 4)
        {
            float walk = 4 - Vector3.Dot(correction, direction);
            if (length <= walk + 2) return null;
            candidate = request.To + direction * walk;
        }
        // A valid standing position can sit across a ledge from the approach.
        // Try either side without resampling GBR's final position.
        request.MaxLandingAttempts = request.To != node && distance >= 4 ? 3 : 1;
        var side = new Vector3(-direction.Z, 0, direction.X);
        float minimum = MathF.Max(.001f, MathF.Min(1, distance) - .001f);
        while (request.LandingAttempts < request.MaxLandingAttempts)
        {
            int i = request.LandingAttempts++;
            var point = i == 0 ? candidate : request.To + side * (i == 1 ? distance : -distance);
            if (api.Nearest(point, new(1, 3, 1)) is { } ground &&
                MathF.Abs(ground.Y - point.Y) <= 3 && Horizontal(ground, point) <= 1 &&
                Horizontal(ground, request.To) >= minimum &&
                (distance < 4 || Horizontal(ground, node) > 3.5f)) return ground;
        }
        return null;
    }

    // Navex 1.0.7 can trim a terminal Land step into Fly for a positive
    // destination tolerance. Preserve the entire descent, even on direct routes.
    private ulong CreatePlan(Vector3 from, Vector3 to, bool fly) =>
        fly ? api.Create(from, to, Hybrid, 0) : api.Create(from, to, Ground, 0.5f);

    internal void Tick(Vector3 destination, float landingDistance = 0)
    {
        CheckCurrent();
        if (destination == default)
        {
            Cancel(); // GBR clears CurrentDestination even without a native Path.Stop.
            return;
        }
        if (moving is { } active)
        {
            if (active.Epoch != api.Epoch || active.Token.IsCancellationRequested) Stop();
            else if (api.Current == 0)
            {
                if (!CanWalk(active)) { Stop(); return; }
                api.Release(active.Id);
                active.Id = active.Walk!.Id;
                active.Walk = null;
                trace?.Invoke("[Navex] 已抵达落点，开始步行");
                Execute(active);
            }
            return;
        }
        if (pending is not { } request) return;
        if (request.Token.IsCancellationRequested) { Cancel(); return; }
        if (request.Id == 0)
        {
            if (!StartPlan(request, destination, landingDistance)) return;
            if (trace != null && request.Fly)
            {
                string target = request.To == destination ? "采集点" :
                    $"GBR 终点 · 水平偏移 {Horizontal(request.To, destination):F1} 米 · 高差 {request.To.Y - destination.Y:F1} 米";
                trace(request.Walk is { } leg ?
                    $"[Navex] {target} · 计划落点距采集点 {Horizontal(leg.Landing, destination):F1} 米 · 步行水平直距 {Horizontal(leg.Landing, request.To):F1} 米" :
                    $"[Navex] 直达{target}");
            }
        }
        if (request.Epoch != api.Epoch)
        {
            // A change of map invalidates the old ID, even if the same target
            // is still requested. Wait for GBR to issue a fresh request.
            Cancel();
            return;
        }
        if (request.Points != null) return;
        var (state, points) = api.Info(request.Id);
        if (state == Planning) return;
        if (state != Ready || points.Count == 0)
        {
            Fail(request); // Partial paths on PlanFailed are diagnostic only.
            return;
        }
        if (request.Walk is { } final)
        {
            var (walkState, walk) = api.Info(final.Id);
            if (walkState == Planning) return;
            if (walkState != Ready || walk.Count == 0 ||
                landingDistance >= 4 && Horizontal(points[^1], destination) <= 3.5f ||
                !(Vector3.DistanceSquared(points[^1], final.Landing) <= 1 && Vector3.DistanceSquared(walk[^1], request.To) <= 1))
            {
                Fail(request);
                return;
            }
            // GBR validates the final endpoint and returns this exact list.
            // Only native plans retain Navex's landing actions.
            final.Points = walk;
            points = [.. points, .. walk];
        }
        request.Points = points;
        request.Completion.TrySetResult(points);
    }

    private bool StartPlan(Request request, Vector3 node, float landingDistance)
    {
        // A loading mesh is not a failed path. An empty path while zoning
        // would immediately trigger GBR's random recovery.
        if (!api.Ready) return false;
        request.Epoch ??= api.Epoch;
        if (request.Epoch != api.Epoch) { Cancel(); return false; }
        while (LandingPoint(request, node, landingDistance) is { } landing)
        {
            // A 0.5 m step inherited from GBR must not finish inside the usual walking tolerance.
            float tolerance = MathF.Min(.5f, Vector3.Distance(landing, request.To) / 2);
            ulong id = api.Create(landing, request.To, Ground, tolerance);
            if (id == 0) continue;
            request.Walk = new(id, landing);
            break;
        }
        request.Id = CreatePlan(request.From, request.Walk?.Landing ?? request.To, request.Fly);
        if (request.Id != 0) return true;
        if (request.Epoch != api.Epoch) Cancel();
        else if (request.Walk != null || api.Ready) Fail(request);
        return false;
    }

    private void Fail(Request request)
    {
        if (request.Token.IsCancellationRequested || request.Epoch != api.Epoch) { Cancel(); return; }
        if (request.Walk != null)
        {
            trace?.Invoke(request.LandingAttempts < request.MaxLandingAttempts
                ? "[Navex] 分段寻路失败，尝试侧面落点" : "[Navex] 分段寻路失败，直达原站位");
            Release(request);
            request.Walk = null;
            request.Id = 0;
            return;
        }
        request.Completion.TrySetResult([]);
        Cancel();
    }

    internal void Move(List<Vector3> points, bool fly)
    {
        if (pending is not { Points: not null } request ||
            !ReferenceEquals(request.Points, points) || request.Fly != fly) return;
        CheckCurrent();
        if (request.Token.IsCancellationRequested || request.Epoch != api.Epoch)
        {
            Cancel();
            return;
        }
        Execute(request);
        moving = request;
        pending = null;
    }

    private void Execute(Request request)
    {
        if (!api.Execute(request.Id))
        {
            Cancel();
            throw new PluginMessageException("Navex 无法执行当前路线，已停止。请重新检查导航状态。");
        }
    }

    // Release is scoped to one plan. Never issue the global Move.Stop, even
    // when another plugin has replaced our movement between frames.
    private void Release(Request request)
    {
        if (!sameProvider() || request.Epoch != api.Epoch) return;
        if (request.Id != 0) api.Release(request.Id);
        if (request.Walk is { } walk) api.Release(walk.Id);
    }

    internal void Stop()
    {
        if (moving == null) return;
        Release(moving);
        moving = null;
    }

    internal void Cancel()
    {
        Stop();
        if (pending == null) return;
        pending.Completion.TrySetCanceled();
        Release(pending);
        pending = null;
    }
}
