using System.Numerics;

namespace GatheringLogHelper.Integration;

// GBR asks for a path, then calls Stop and MoveTo with the returned list. Keep
// Navex's original plan, including takeoff/landing actions, across that handoff.
// All IPC and task completions run on the framework thread.
internal sealed class NavexNavigation(INavexApi api, Func<bool> sameProvider)
{
    private const int Hybrid = 0, Ground = 1;
    private const int Planning = 1, Ready = 2, Paused = 4;
    private sealed record Request(Vector3 From, Vector3 To, bool Fly, CancellationToken Token)
    {
        internal readonly TaskCompletionSource<List<Vector3>> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ulong Id;
        internal long Epoch;
        internal List<Vector3>? Points;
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
    internal bool Running => moving is { } plan && sameProvider() &&
        api.Epoch == plan.Epoch && api.Current == plan.Id;

    // GBR checks this even after Path.Stop, while landing and dismounting.
    internal bool MovementAllowed => !Running || api.Info(moving!.Id).State != Paused;

    internal Vector3? Nearest(Vector3 point, float horizontal, float vertical) =>
        IsReady ? api.Nearest(point, new(horizontal, vertical, horizontal)) : null;

    internal List<Vector3> Waypoints() => Running ? api.Info(moving!.Id).Waypoints : [];

    internal Task<List<Vector3>> Find(Vector3 from, Vector3 to, bool fly, CancellationToken token)
    {
        CheckCurrent();
        Cancel();
        if (token.IsCancellationRequested) return Task.FromCanceled<List<Vector3>>(token);
        pending = new(from, to, fly, token);
        return pending.Completion.Task;
    }

    // A loading mesh is not a failed path. In particular, returning an empty
    // path while zoning would immediately trigger GBR's random recovery.
    internal void Tick(bool hasDestination)
    {
        CheckCurrent();
        if (!hasDestination)
        {
            Cancel(); // GBR clears CurrentDestination even without a native Path.Stop.
            return;
        }
        if (moving != null && !Running) Stop();
        if (pending is not { } request) return;
        if (request.Token.IsCancellationRequested) { Cancel(); return; }
        if (request.Points != null) return;
        if (request.Id == 0)
        {
            if (!api.Ready) return;
            request.Epoch = api.Epoch;
            request.Id = api.Create(request.From, request.To, request.Fly ? Hybrid : Ground, 0.5f);
            if (request.Id == 0)
            {
                if (!api.Ready || request.Epoch != api.Epoch) return;
                Fail(request);
                return;
            }
        }
        if (request.Epoch != api.Epoch)
        {
            // A change of map invalidates the old ID, even if the same target
            // is still requested. Wait for GBR to issue a fresh request.
            Cancel();
            return;
        }
        var (state, points) = api.Info(request.Id);
        if (state == Planning) return;
        if (state != Ready || points.Count == 0)
        {
            Fail(request); // Partial paths on PlanFailed are diagnostic only.
            return;
        }
        request.Points = points;
        request.Completion.TrySetResult(points);
    }

    private void Fail(Request request)
    {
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
        if (!api.Execute(request.Id))
        {
            Cancel();
            throw new PluginMessageException("Navex 无法执行当前路线，已停止。请重新检查导航状态。");
        }
        moving = request;
        pending = null;
    }

    // Release is scoped to one plan. Never issue the global Move.Stop, even
    // when another plugin has replaced our movement between frames.
    private void Release(Request request)
    {
        if (request.Id != 0 && sameProvider() && request.Epoch == api.Epoch)
            api.Release(request.Id);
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
