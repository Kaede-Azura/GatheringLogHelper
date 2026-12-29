using System.Numerics;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static class VnavLandingTests
{
    private static readonly Vector3 Node = new(50, 10, 15);
    private static readonly Vector3 Stand = Node + new Vector3(2, .5f, 0);

    private sealed class Auto
    {
        private sealed class NavigationPath;
        private sealed class NodeLanding;
        private interface ILocation;
        private enum PathfindingStage { InitialCombinedPathfinding, FallbackDirectPathfinding, RetryCombinedPathfinding, Done }
        private (Task<NavigationPath>? task, CancellationTokenSource? cts, Vector3 destination,
            Vector3 pathDestination, Vector3? interactionNode, Vector3 activePathEnd, bool landAtNode,
            NodeLanding? landing, bool retriedDirect, bool flying, bool mountingUp, bool direct, bool offset,
            PathfindingStage stage, long lastTry, int groundWaypointCount, Vector3 landingPoint,
            Vector3 retryStart, ILocation? farNodeLocation, Vector2? farNodeMarker) _navState;

        public bool Enabled { get; set; } = true;
        public bool Waiting { get; set; }
        public bool IsPathGenerating => _navState.task != null;
        public static bool IsPathing { get; set; }
        internal int Stops;
        internal List<float> Starts = [];
        internal CancellationTokenSource Original = new();

        internal void Queue(string? change = null)
        {
            Original = new();
            _navState = (new TaskCompletionSource<NavigationPath>().Task, Original, Node, Stand, Node, default, true,
                null, false, true, false, true, true, default, 0, 0, default, default, null, null);
            switch (change)
            {
                case null: break;
                case "ready": _navState.task = Task.FromResult(new NavigationPath()); break;
                case "disabled": Enabled = false; break;
                case "waiting": Waiting = true; break;
                case "moving": IsPathing = true; break;
                case "canceled": Original.Cancel(); break;
                case "not node": _navState.interactionNode = null; break;
                case "other node": _navState.interactionNode = Stand; break;
                case "direct": _navState.pathDestination = Node; break;
                case "far": _navState.pathDestination = Node + Vector3.UnitX * 4; break;
                case "high": _navState.pathDestination = Node + Vector3.UnitY * 3; break;
                case "underwater": _navState.landAtNode = false; break;
                case "landing": _navState.landing = new(); break;
                case "walking": _navState.flying = false; break;
                case "mounting": _navState.mountingUp = true; break;
                case "combined": _navState.direct = false; break;
                case "no offset": _navState.offset = false; break;
                case "retried": _navState.retriedDirect = true; break;
                case "fallback": _navState.stage = PathfindingStage.FallbackDirectPathfinding; break;
                case "retry": _navState.stage = PathfindingStage.RetryCombinedPathfinding; break;
                case "done": _navState.stage = PathfindingStage.Done; break;
                case "active": _navState.activePathEnd = Stand; break;
                case "ground": _navState.groundWaypointCount = 2; break;
                default: throw new ArgumentException(change);
            }
        }

        private void StopPathfinding()
        {
            Stops++;
            _navState.cts!.Cancel();
            _navState.task = null;
            _navState.cts = null;
        }

        private void StartPathfinding(float distance)
        {
            if (!Original.IsCancellationRequested || _navState.task != null || _navState.cts != null ||
                _navState.direct || !_navState.offset || !_navState.flying || !_navState.landAtNode ||
                _navState.destination != Node || _navState.pathDestination != Stand || _navState.interactionNode != Node)
                throw new InvalidOperationException("Stale request or lost GBR node/standing position.");
            Starts.Add(distance);
            _navState.cts = new();
            _navState.task = new TaskCompletionSource<NavigationPath>().Task;
        }
    }

    internal static void Run()
    {
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"VnavLanding: {label}");
        }

        var auto = new Auto();
        Check(VnavLanding.Create(auto, null) == null, "unverified assembly remains native");
        var landing = new VnavLanding(auto, null);
        int checks = 0;
        bool Guard() { checks++; return true; }
        landing.Tick(6, default, Guard);
        auto.Queue();
        for (int i = 0; i < 10; i++) landing.Tick(6, default, Guard);
        Check(checks == 1 && auto.Stops == 1 && auto.Starts.SequenceEqual([6f]), "one conversion per request");
        auto.Queue("ready");
        landing.Tick(4, default, Guard);
        Check(checks == 2 && auto.Starts.SequenceEqual([6f, 4f]), "completed but unconsumed request without an idle frame");

        foreach (var change in new[] { "disabled", "waiting", "moving", "canceled", "not node", "other node",
            "direct", "far", "high", "underwater", "landing", "walking", "mounting", "combined", "no offset",
            "retried", "fallback", "retry", "done", "active", "ground" })
        {
            var other = new Auto();
            other.Queue(change);
            new VnavLanding(other, null).Tick(6, default, Guard);
            Auto.IsPathing = false;
            Check(checks == 2 && other.Stops == 0 && !other.Starts.Any(), change);
        }

        foreach (float distance in new[] { 0, -1, float.NaN, float.PositiveInfinity, 51 })
        {
            auto.Queue();
            landing.Tick(distance, default, Guard);
        }
        auto.Queue();
        landing.Tick(6, Stand + new Vector3(8, 50, 0), Guard);
        Check(checks == 2 && auto.Stops == 2, "invalid distance or short horizontal approach");
        auto.Queue();
        landing.Tick(6, default, () => false);
        landing.Tick(6, default, Guard);
        auto.Queue();
        landing.Tick(6, default, () => { auto.Queue(); return true; });
        Check(checks == 2 && auto.Stops == 2 && !auto.Original.IsCancellationRequested, "ownership lost or request replaced");
    }
}
