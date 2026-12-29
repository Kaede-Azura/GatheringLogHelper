using System.Numerics;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static class LandingTests
{
    private static readonly Vector3 Start = new(40, 24, -20), Node = new(10, 4, 20);

    private sealed record Plan(Vector3 From, Vector3 To, int Mode)
    {
        internal int State = 1;
    }

    private sealed class Api : INavexApi
    {
        public bool Registered => true;
        public bool Ready => true;
        public long Epoch { get; set; } = 1;
        public ulong Current { get; set; }
        internal readonly Dictionary<ulong, Plan> Plans = [];
        internal readonly List<Plan> Executed = [];
        internal bool HasFloor = true, Failed;
        internal Vector3 Target = Node;
        internal Vector3? ForcedFloor, ForcedFlightEnd;
        internal int FailMode = -1;
        internal int BlockedWalks;
        private ulong nextId;

        public Vector3? Nearest(Vector3 p, Vector3 extents) => HasFloor ? ForcedFloor ?? p : null;
        public ulong Create(Vector3 from, Vector3 to, int mode, float tolerance)
        {
            Check(mode == 0 ? tolerance == 0 : Vector3.Distance(from, to) <= .51f
                ? tolerance > 0 && tolerance < Vector3.Distance(from, to) : MathF.Abs(tolerance - .5f) < .001f,
                "keep terminal landing and ensure the last short walk actually moves");
            Plans.Add(++nextId, new(from, to, mode));
            return nextId;
        }

        public (int, List<Vector3>) Info(ulong id)
        {
            var plan = Plans[id];
            int state = plan.State;
            if (state == 1)
            {
                bool fail = plan.Mode == FailMode && (plan.From != Start || plan.To != Target);
                if (plan.Mode == 1 && BlockedWalks > 0) { --BlockedWalks; fail = true; }
                Failed |= fail;
                plan.State = fail ? 8 : 2;
            }
            // A failed plan can expose diagnostic points. They must never be executed.
            var end = plan.Mode == 0 && plan.To != Target ? ForcedFlightEnd ?? plan.To : plan.To;
            return (state, state is 1 or 5 or 7 ? [] : [plan.From, end]);
        }

        public bool Execute(ulong id)
        {
            var plan = Plans[id];
            Check(Current == 0 && plan.State == 2, "only execute ready plans when idle");
            plan.State = 3;
            Executed.Add(plan);
            Current = id;
            return true;
        }

        internal void Finish(int state = 5)
        {
            Plans[Current].State = state;
            Current = 0;
        }

        public void Release(ulong id)
        {
            Check(Plans.Remove(id), "release each owned plan once");
            if (Current == id) Current = 0;
        }
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException($"Navex landing: {label}");
    }

    private static NavexNavigation Begin(Api api, float distance = 6, bool fly = true, CancellationToken token = default,
        Vector3? endpoint = null)
    {
        var nav = new NavexNavigation(api, () => true);
        api.Target = endpoint ?? Node;
        var path = nav.Find(Start, api.Target, fly, token);
        for (int i = 0; i < 16 && !path.IsCompleted; ++i) nav.Tick(Node, distance);
        Check(path.IsCompletedSuccessfully && path.Result.LastOrDefault() == api.Target, "GBR receives its requested endpoint");
        nav.Stop(); // GBR stops the previous movement before handing back this exact list.
        nav.Move([.. path.Result], fly);
        Check(api.Executed.Count == 0, "ignore a copy of the route");
        nav.Move(path.Result, fly);
        Check(nav.Running && api.Executed.Count == 1, "start just the first leg");
        return nav;
    }

    internal static void Run()
    {
        static Dictionary<string, object> Overrides(NavigationProvider provider, int? distance, bool preferRandom = false)
        {
            var values = new Dictionary<string, object>();
            new LandingOptions(distance, preferRandom).Apply(provider, values.Add);
            return values;
        }

        var native = Overrides(NavigationProvider.Vnavmesh, null);
        var navex = Overrides(NavigationProvider.Navex, null);
        Check(native.Count == 0 && navex.Count == 1 && navex["LandingDistance"] is 0f,
            "inherit GBR random landing and avoid double planning with Navex");
        var inherited = new LandingOptions(null);
        Check(!inherited.OverridesGbr && inherited.NavexDistance(7.5f) == 7.5f && inherited.NavexDistance(13) == 13 &&
            inherited.NavexDistance(99) == 50 && inherited.NavexDistance(float.NaN) == 0 &&
            inherited.NavexDistance(0) == 0 && new LandingOptions(0).NavexDistance(6) == 0 &&
            new LandingOptions(8).NavexDistance(6) == 8,
            "native distances use the original float and manual choices still take precedence");
        foreach (int distance in new[] { 0, 4, 8, 10 })
        {
            native = Overrides(NavigationProvider.Vnavmesh, distance);
            navex = Overrides(NavigationProvider.Navex, distance);
            Check(native.Count == 2 && native["LandingDistance"] is float meters && meters == distance &&
                  navex.Count == 2 && navex["LandingDistance"] is 0f &&
                  native["DisableRandomLandingPositions"] is true && navex["DisableRandomLandingPositions"] is true,
                "use GBR for vnavmesh only and suppress random offsets for explicit distances");
        }

        foreach (var provider in new[] { NavigationProvider.Vnavmesh, NavigationProvider.Navex })
        foreach (int? saved in new int?[] { null, 0, 6, 10 })
        {
            var random = new LandingOptions(saved, true);
            var options = Overrides(provider, saved, true);
            Check(random.OverridesGbr == saved.HasValue && random.NavexDistance(7.5f) == (saved ?? 7.5f) &&
                  (provider == NavigationProvider.Navex ? options["LandingDistance"] is 0f :
                      saved.HasValue ? (float)options["LandingDistance"] == saved : options.Count == 0) &&
                  (saved.HasValue ? options["DisableRandomLandingPositions"] is false &&
                      random.Description.Contains($"{saved} 米") && random.Description.Contains("随机落点")
                    : !options.ContainsKey("DisableRandomLandingPositions")),
                "random positions and early landing are independent, including zero and inheritance");
        }
        var approach = new Vector3(.6f, 0, -.8f);
        var corrected = Node + approach * 3 + Vector3.UnitY * 2.5f;
        var opposite = Node - approach * 3;
        foreach (var (target, distance, walkDistance) in new[]
                 { (corrected, 6, 6), (corrected, 1, 1), (opposite, 6, 7) })
        {
            var api = new Api();
            var nav = Begin(api, distance, endpoint: target);
            var flight = api.Executed.Single();
            Check(flight.Mode == 0 && Vector3.Distance(flight.To, target + approach * walkDistance) < .01f &&
                  nav.Waypoints()[^1] == target, "land early without losing GBR's standing position");
            api.Finish();
            nav.Tick(Node, distance);
            Check(api.Executed.Count == 2 && api.Executed[1] is { Mode: 1 } walk &&
                  walk.From == flight.To && walk.To == target, "walk to the corrected endpoint, not the raw node");
            nav.Stop();
            Check(api.Plans.Count == 0, "release corrected route");
        }
        foreach (var (target, distance) in new[]
                 { (corrected, 0f), (corrected, float.NaN), (Node + approach * 3.1f, 6f),
                   (Node + Vector3.UnitY * 2.51f, 6f), (Node + Vector3.UnitX * 50, 6f) })
        {
            var api = new Api();
            var nav = Begin(api, distance, endpoint: target);
            Check(api.Plans.Values.Single().To == target, "direct flight for zero, invalid distance or unrelated destination");
            nav.Stop();
        }
        foreach (int blocked in new[] { 1, 2, 3 })
        {
            var api = new Api { BlockedWalks = blocked };
            var nav = Begin(api, endpoint: corrected);
            var flight = api.Executed.Single();
            var side = new Vector3(-approach.Z, 0, approach.X);
            Check(api.BlockedWalks == 0 && api.Plans.Count == (blocked == 3 ? 1 : 2) &&
                Vector3.Distance(flight.To, corrected + side * (blocked == 1 ? 6 : blocked == 2 ? -6 : 0)) < .01f &&
                nav.Waypoints()[^1] == corrected, "try both sides, releasing blocked plans without changing the standing position");
            nav.Cancel();
            Check(api.Plans.Count == 0, "release all candidate plans");
        }
        var tooClose = Node + approach * 3.25f;
        foreach (var api in new[] { new Api { ForcedFloor = tooClose }, new Api { ForcedFlightEnd = tooClose } })
        {
            var nav = Begin(api, endpoint: opposite);
            Check(api.Plans.Values.Single().To == opposite, "avoid landing inside GBR's interaction radius after snapping");
            nav.Stop();
        }
        {
            var api = new Api { ForcedFloor = corrected + approach * .25f };
            var nav = Begin(api, 1, endpoint: corrected);
            Check(api.Plans.Values.Single().To == corrected, "reject a snap that effectively removes the walk");
            nav.Stop();
        }
        foreach (float distance in new[] { .5f, 1, 4, 6, 7.5f, 8, 10, 13 })
        {
            var api = new Api();
            var nav = Begin(api, distance);
            var flight = api.Executed.Single();
            var expected = Node + new Vector3(.6f, 0, -.8f) * distance;
            Check(flight.Mode == 0 && flight.From == Start && Vector3.Distance(flight.To, expected) < .01f,
                $"land along the horizontal approach at {distance} m");
            Check(nav.Waypoints()[^1] == Node, "GBR sees the original destination during flight");
            api.Finish();
            Check(nav.Running && api.Current == 0 && nav.Waypoints()[^1] == Node,
                "remain busy between landing and the next tick");
            nav.Tick(Node, distance);
            Check(nav.Running && api.Executed.Count == 2 &&
                  api.Executed[1] is { Mode: 1 } walk && walk.From == flight.To && walk.To == Node,
                "walk from the landing point to the node");
            api.Finish();
            nav.Tick(Node, distance);
            Check(!nav.Running && api.Plans.Count == 0, "release both legs after arrival");
        }

        foreach (var floor in new[] { Node, Node + Vector3.UnitY * 12, new Vector3(float.NaN) })
        {
            var api = new Api { ForcedFloor = floor };
            var nav = Begin(api);
            Check(api.Executed.Single().To == Node && api.Plans.Count == 1, "reject unsafe ground snaps");
            nav.Stop();
        }
        {
            var api = new Api();
            var nav = new NavexNavigation(api, () => true);
            var path = nav.Find(Start, Node, true, default);
            nav.Tick(Node, 6);
            Check(!path.IsCompleted && api.Plans.Count == 2, "wait for both plans");
            nav.Cancel();
            Check(path.IsCanceled && api.Plans.Count == 0, "cancel both plans before any movement");
            path = nav.Find(Node + Vector3.UnitX * 5, Node, true, default);
            for (int i = 0; i < 4 && !path.IsCompleted; ++i) nav.Tick(Node, 8);
            Check(path.IsCompletedSuccessfully && api.Plans.Values.Single().To == Node,
                "never fly backwards for an offset on a short hop");
            nav.Cancel();
            path = nav.Find(Node + approach * 5.5f, opposite, true, default);
            for (int i = 0; i < 4 && !path.IsCompleted; ++i) nav.Tick(Node, 6);
            Check(path.IsCompletedSuccessfully && api.Plans.Values.Single().To == opposite,
                "recheck the remaining flight after moving the landing outside the interaction radius");
            nav.Cancel();
        }

        foreach (var target in new[] { Node, corrected })
        foreach (var (distance, fly, floor, fail) in new[]
                 { (0, true, true, -1), (6, false, true, -1), (6, true, false, -1), (6, true, true, 0), (6, true, true, 1) })
        {
            var api = new Api { HasFloor = floor, FailMode = fail };
            var nav = Begin(api, distance, fly, endpoint: target);
            var direct = api.Executed.Single();
            Check(api.Failed == (fail >= 0) && direct.From == Start && direct.To == target &&
                  direct.Mode == (fly ? 0 : 1) && api.Plans.Count == 1, "preserve or fall back to a single direct plan");
            nav.Stop();
            Check(api.Plans.Count == 0, "no abandoned plan");
        }

        foreach (var target in new[] { Node, corrected })
        foreach (string reason in new[] { "cancel", "user stop", "GBR stop", "zone", "foreign" })
        {
            using var token = new CancellationTokenSource();
            var api = new Api();
            var nav = Begin(api, token: token.Token, endpoint: target);
            api.Finish(reason == "user stop" ? 7 : 5);
            if (reason == "cancel") token.Cancel();
            if (reason == "zone") { api.Epoch++; api.Plans.Clear(); }
            if (reason == "foreign") api.Current = 99;
            try { nav.Tick(reason == "GBR stop" ? default : Node, 6); }
            catch (PluginMessageException) when (reason == "foreign") { nav.Cancel(); }
            Check(!nav.Running && api.Executed.Count == 1 && api.Plans.Count == 0 &&
                  api.Current == (reason == "foreign" ? 99UL : 0UL), $"do not walk after {reason}");
        }
        Console.WriteLine("PASS: shared vnavmesh/Navex landing options, walking handoff, direct fallback and cancellation.");
    }
}
