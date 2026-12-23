using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace GatheringLogHelper.Integration;

using PlanInfo = (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction,
    Vector3? Destination, List<Vector3> Waypoints);

internal interface INavexApi
{
    bool Registered { get; }
    long Epoch { get; }
    bool Ready { get; }
    ulong Current { get; }
    Vector3? Nearest(Vector3 point, Vector3 halfExtents);
    ulong Create(Vector3 from, Vector3 to, int mode, float tolerance);
    (int State, List<Vector3> Waypoints) Info(ulong id);
    bool Execute(ulong id);
    void Release(ulong id);
}

// Navex 1.0.3.0 IPC. Keep the full wire tuple for Plan.GetInfo even though GLH only uses two fields.
internal sealed class NavexIpc(IDalamudPluginInterface pi) : INavexApi
{
    private readonly ICallGateSubscriber<long> epoch = pi.GetIpcSubscriber<long>("Navex.Nav.SessionEpoch");
    private readonly ICallGateSubscriber<bool> ready = pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
    private readonly ICallGateSubscriber<ulong> current = pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
    private readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> nearest =
        pi.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Ground.NearestPoint");
    private readonly ICallGateSubscriber<Vector3, Vector3, int, float, ulong> create =
        pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create");
    private readonly ICallGateSubscriber<ulong, PlanInfo> info = pi.GetIpcSubscriber<ulong, PlanInfo>("Navex.Plan.GetInfo");
    private readonly ICallGateSubscriber<ulong, bool> execute = pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute");
    private readonly ICallGateSubscriber<ulong, object> release = pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release");

    // Registration is independent of mesh readiness. A probe must never issue a command.
    public bool Registered => epoch.HasFunction && ready.HasFunction && current.HasFunction && nearest.HasFunction &&
        create.HasFunction && info.HasFunction && execute.HasFunction && release.HasAction;

    public long Epoch => epoch.InvokeFunc();
    public bool Ready => ready.InvokeFunc();
    public ulong Current => current.InvokeFunc();
    public Vector3? Nearest(Vector3 point, Vector3 halfExtents) => nearest.InvokeFunc(point, halfExtents);
    public ulong Create(Vector3 from, Vector3 to, int mode, float tolerance) => create.InvokeFunc(from, to, mode, tolerance);

    public (int State, List<Vector3> Waypoints) Info(ulong id)
    {
        var result = info.InvokeFunc(id);
        return (result.State, result.Waypoints);
    }

    public bool Execute(ulong id) => execute.InvokeFunc(id);
    public void Release(ulong id) => release.InvokeAction(id);
}
