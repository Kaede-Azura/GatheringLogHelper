using System.Numerics;
using GatheringLogHelper.Core;
using GatheringLogHelper.Integration;

namespace GatheringLogHelper.Tests;

internal static class NavigationWatchTests
{
    private sealed class Movement
    {
        public Vector3 DesiredPosition = Vector3.Zero;
    }

    private sealed class Unstuck
    {
        public readonly Movement _movementController = new();
        public bool IsRunning { get; private set; }
        public void Force() => IsRunning = true;
        public void Stop() => IsRunning = false;
    }

    private class Auto
    {
        public readonly Unstuck _advancedUnstuck = new();
        public bool Enabled { get; set; } = true;
        public bool IsPathing { get; set; } = true;
        public bool Waiting { get; set; }
        public bool IsPathGenerating { get; set; }
        public Vector3 CurrentDestination { get; set; } = Vector3.UnitX * 25;
        public int Stops { get; private set; }
        public void StopNavigation() { Stops++; IsPathing = false; }
    }

    private sealed class RoutingAuto : Auto
    {
        internal int Requests;
        internal Action<Vector3>? Accept;

        private void Navigate(Vector3 destination, bool shouldFly, bool direct, uint? nodeId, bool underwaterNode)
        {
            if (shouldFly || !direct || nodeId != null || underwaterNode)
                throw new InvalidOperationException("Expected a direct ground request without a gathering node.");
            Requests++;
            Accept?.Invoke(destination);
        }
    }

    internal static void Run()
    {
        var watch = new NavigationWatch();
        var origin = new Vector3(12, 30, -40);
        int checks = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException($"NavigationWatch: {label}");
            ++checks;
        }
        void Sample(long now, Vector3 position, RecoveryStep expected = RecoveryStep.None,
            bool flying = false, bool navigating = true, uint territory = 22)
        {
            var step = watch.Observe(now, territory, position, navigating, flying);
            Check(step == expected, $"at {now} ms, zone {territory}, position {position}: expected {expected}, got {step}");
        }

        // The first sample establishes a position. Each subsequent action requires five full seconds.
        for (int ms = 0; ms <= 20000; ms += 500)
        {
            var action = ms switch
            {
                5000 => RecoveryStep.Jump,
                10000 or 15000 => RecoveryStep.Turn,
                20000 => RecoveryStep.Skip,
                _ => RecoveryStep.None
            };
            Sample(ms, origin, action, flying: ms == 10000);
            Check(watch.Attempts == Math.Min(ms / 5000, 3), $"shared three-attempt budget at {ms} ms");
        }

        // Small jitter is still stationary. At exactly 1.5 yalms the interval must restart.
        watch = new();
        for (int ms = 0; ms < 5000; ms += 500) Sample(ms, origin);
        Sample(5000, origin + Vector3.UnitX * 1.49f, RecoveryStep.Jump);
        watch = new();
        var moved = origin + Vector3.UnitZ * 1.5f;
        for (int ms = 0; ms < 4500; ms += 500) Sample(ms, origin);
        for (int ms = 4500; ms < 9500; ms += 500) Sample(ms, moved);
        Sample(9500, moved, RecoveryStep.Jump);
        Check(watch.Attempts == 1, "exact movement threshold restarts the timer");

        // Sub-threshold individual steps still add up to real progress, including vertical movement.
        foreach (var direction in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        {
            watch = new();
            for (int i = 0; i <= 48; ++i)
                Sample(i * 500, origin + direction * (i * .5f), flying: direction == Vector3.UnitY);
            Check(watch.Attempts == 0, $"sustained movement along {direction} never triggers recovery");
        }

        // Takeoff before the first intervention requests an ascent. A short climb restarts
        // the stationary timer, but cannot grant another ascent or erase the turn budget.
        watch = new();
        for (int i = 0; i <= 3; ++i)
        {
            var pos = origin + Vector3.UnitY * (4 * i);
            int start = i * 5500;
            for (int ms = 0; ms < 5000; ms += 500) Sample(start + ms, pos, flying: i > 0);
            var action = i switch
            {
                0 => RecoveryStep.Ascend,
                1 or 2 => RecoveryStep.Turn,
                _ => RecoveryStep.Skip
            };
            Sample(start + 5000, pos, action, flying: true);
            Check(watch.Attempts == Math.Min(i + 1, 3), "vertical recovery keeps the same horizontal anchor");
        }

        void FirstAttempt()
        {
            watch = new();
            for (int ms = 0; ms < 5000; ms += 500) Sample(ms, origin);
            Sample(5000, origin, RecoveryStep.Jump);
            Check(watch.Attempts == 1, "initial recovery");
        }

        FirstAttempt();
        Sample(5500, origin + new Vector3(4, 10, 0));
        Sample(6000, origin + new Vector3(4, 10, 6));
        Check(watch.Attempts == 1, "vertical distance does not count toward eight horizontal yalms");
        var escaped = origin + new Vector3(0, 10, 8);
        Sample(6500, escaped);
        Check(watch.Attempts == 0, "exactly eight horizontal yalms from the initial stuck position reset attempts");
        for (int ms = 7000; ms < 11500; ms += 500) Sample(ms, escaped);
        Sample(11500, escaped, RecoveryStep.Jump);
        Check(watch.Attempts == 1, "new location gets a fresh recovery budget");

        FirstAttempt();
        for (int ms = 5500; ms <= 9500; ms += 500) Sample(ms, origin);
        for (int ms = 10000; ms < 15000; ms += 500) Sample(ms, origin, territory: 23);
        Check(watch.Attempts == 0, "zone change resets both the timer and attempts at identical coordinates");
        Sample(15000, origin, RecoveryStep.Jump, territory: 23);

        FirstAttempt();
        for (int ms = 5500; ms <= 9500; ms += 500) Sample(ms, origin);
        for (int ms = 10000; ms < 16000; ms += 500) Sample(ms, origin, navigating: false);
        for (int ms = 16000; ms < 21000; ms += 500) Sample(ms, origin);
        Check(watch.Attempts == 1, "interactions and pauses interrupt timing without restoring attempts");
        Sample(21000, origin, RecoveryStep.Turn);
        Check(watch.Attempts == 2, "five continuous seconds after resuming");

        FirstAttempt();
        for (int ms = 5500; ms <= 8000; ms += 500) Sample(ms, origin);
        Sample(10000, origin, RecoveryStep.Turn); // Exactly 2 seconds between samples is valid.
        for (int ms = 10500; ms <= 14000; ms += 500) Sample(ms, origin);
        for (int ms = 16500; ms < 21500; ms += 500) Sample(ms, origin);
        Check(watch.Attempts == 2, "a 2.5 second sampling gap discards partial time, not attempts");
        Sample(21500, origin, RecoveryStep.Turn);
        Check(watch.Attempts == 3, "post-gap recovery consumes the last attempt");

        FirstAttempt();
        for (int ms = 5500; ms <= 9500; ms += 500) Sample(ms, origin);
        Sample(10000, origin, territory: 0);
        Sample(10500, new Vector3(float.NaN, 0, 0));
        Sample(11000, new Vector3(0, 0, float.PositiveInfinity));
        for (int ms = 11500; ms < 16500; ms += 500) Sample(ms, origin);
        Check(watch.Attempts == 1, "unavailable territory and invalid samples cannot trigger or reset recovery");
        Sample(16500, origin, RecoveryStep.Turn);
        var above = origin + 4 * Vector3.UnitY;
        Check(RecoveryMovement.FindClearTarget(RecoveryStep.Ascend, origin, true, 0, (_, _, _) => false) == above,
            "climb directly above the player");
        Check(RecoveryMovement.FindClearTarget(RecoveryStep.Ascend, origin, true, 0, (_, _, _) => true) == null &&
            RecoveryMovement.FindClearTarget(RecoveryStep.Ascend, origin, false, 0, (_, _, _) => false) == null,
            "never ascend on the ground or through a roof");
        Check(RecoveryMovement.FindClearTarget(RecoveryStep.Turn, origin, false, 0, (_, _, _) => false) == null &&
            RecoveryMovement.FindClearTarget(RecoveryStep.Turn, origin, true, 0, (_, _, _) => true) == null,
            "no ground beyond the edge, or boxed in while flying");
        var diverted = RecoveryMovement.FindClearTarget(RecoveryStep.Turn, origin, false, 0,
            (_, direction, _) => direction.Z > .9f || direction.Y < 0);
        Check(diverted is { } point && Vector3.Distance(point, origin + 3 * Vector3.UnitX) < .01f,
            "avoid a blocked heading and choose another side with ground");

        var auto = new Auto();
        var control = new GatherBuddyBridge.NavigationControl(auto);
        var assist = auto._advancedUnstuck;
        var crystal = auto.CurrentDestination;
        var step = origin + Vector3.UnitX * 3;
        Check(!control.Approach(origin, step, 0) && auto.Stops == 0, "leave unrelated paths alone");
        Check(control.Approach(crystal, step, 0) && auto.Stops == 1 &&
            assist._movementController.DesiredPosition == step, "replace stalled path to this crystal");
        Check(!control.Approach(crystal, step, 100), "never overlap steering");
        control.Release();
        Check(control.Approach(crystal, step, 1000) && auto.Stops == 1, "walk without stopping an idle provider");
        control.Release();
        auto.IsPathGenerating = true;
        Check(!control.Approach(crystal, step, 2000), "leave path generation alone");
        auto.IsPathGenerating = false;
        auto.IsPathing = true;
        Check(control.MovementPending, "an active path blocks a transfer retry");
        auto.IsPathing = false;
        Check(!control.MovementPending, "stationary handoff without a path");
        var ground = crystal - Vector3.UnitX * 6;
        Check(control.TryRouteToCrystal(crystal, ground) == null, "optional crystal routing is absent on older GBR");

        var routing = new RoutingAuto();
        var routeControl = new GatherBuddyBridge.NavigationControl(routing);
        bool? Route() => routeControl.TryRouteToCrystal(crystal, ground);
        Check(Route() == null, "do not replace even an active path to this crystal");
        routing.IsPathing = false;
        routing.IsPathGenerating = true;
        Check(Route() == null, "do not interrupt planning");
        routing.IsPathGenerating = false;
        routing.Waiting = true;
        Check(Route() == null, "wait for GBR");
        routing.Waiting = false;
        routing.Enabled = false;
        Check(Route() == null, "do not dispatch through a disabled GBR");
        routing.Enabled = true;
        routing._advancedUnstuck.Force();
        Check(Route() == null && routing.Requests == 0 && routing.Stops == 0, "never compete with recovery");
        routing._advancedUnstuck.Stop();
        routing.Accept = destination => routing.CurrentDestination = destination;
        Check(Route() == false && routing.Requests == 1, "a destination alone does not confirm a route");
        routing.CurrentDestination = crystal;
        routing.Accept = _ => routing.IsPathGenerating = true;
        Check(Route() == false && routing.Requests == 2, "reject a path to the crystal centre instead of the ground point");
        routing.IsPathGenerating = false;
        routing.Accept = destination => { routing.CurrentDestination = destination; routing.IsPathGenerating = true; };
        Check(Route() == true && routing.CurrentDestination == ground && routing.Requests == 3,
            "confirm a pending route to the requested ground point");
        routing.IsPathGenerating = false;
        routing.CurrentDestination = crystal;
        routing.Accept = destination => { routing.CurrentDestination = destination; routing.IsPathing = true; };
        Check(Route() == true && routing.CurrentDestination == ground && routing.Requests == 4,
            "also accept a route that began walking immediately");

        auto.IsPathGenerating = true;
        Check(control.MovementPending, "a pending path blocks a transfer retry");
        auto.IsPathGenerating = false;
        assist.Force();
        Check(control.MovementPending, "GBR steering blocks a transfer retry");
        assist.Stop();
        auto.IsPathing = true;
        auto.Enabled = false;
        Check(!control.PathActive(origin), "GBR disabled");
        auto.Enabled = true;
        auto.Waiting = true;
        Check(!control.PathActive(origin), "waiting");
        auto.Waiting = false;
        auto.IsPathGenerating = true;
        Check(!control.Steer(origin, above, 0) && auto.IsPathing, "generating a path");
        auto.IsPathGenerating = false;
        Check(!control.PathActive(auto.CurrentDestination), "already at destination");
        assist.Force();
        Check(!control.Steer(origin, above, 0) && auto.IsPathing, "do not compete with an existing burst");
        assist.Stop();
        Check(control.Steer(origin, above, 1000) && !auto.IsPathing && assist.IsRunning &&
            assist._movementController.DesiredPosition == above, "replace direction on the verified controller");
        control.Release(1599);
        Check(assist.IsRunning, "brief burst in progress");
        control.Release(1600);
        Check(!assist.IsRunning && !control.PathActive(origin), "release while awaiting path recalculation");
        auto.IsPathing = true;
        Check(control.Steer(origin, above, 2000), "fresh path can recover");
        control.Release();
        Check(!assist.IsRunning, "immediate cancellation on park or pause");
        auto.IsPathing = true;
        Check(control.Steer(origin, above, 3000), "new steering request");
        assist._movementController.DesiredPosition = origin + Vector3.UnitX;
        control.Release();
        Check(assist.IsRunning, "do not cancel another movement");
        Console.WriteLine($"PASS: {checks} navigation recovery checks.");
    }
}
