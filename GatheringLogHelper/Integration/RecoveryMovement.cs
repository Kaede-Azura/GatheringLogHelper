using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using GatheringLogHelper.Core;

namespace GatheringLogHelper.Integration;

internal static class RecoveryMovement
{
    internal static unsafe bool Jump()
    {
        const uint jump = 2;
        var actions = ActionManager.Instance();
        return actions != null && actions->GetActionStatus(ActionType.GeneralAction, jump) == 0 &&
               actions->UseAction(ActionType.GeneralAction, jump);
    }

    private static unsafe bool Hit(Vector3 start, Vector3 direction, float length) =>
        BGCollisionModule.RaycastMaterialFilter(start, direction, out _, length);

    internal static unsafe Vector3? Destination(RecoveryStep step, Vector3 position, bool flying)
    {
        var framework = Framework.Instance();
        if (framework == null || framework->BGCollisionModule == null) return null;
        return FindClearTarget(step, position, flying, Random.Shared.NextSingle() * MathF.Tau, Hit);
    }

    internal static unsafe Vector3? ApproachCrystal(Vector3 position, Vector3 crystal)
    {
        var framework = Framework.Instance();
        if (framework == null || framework->BGCollisionModule == null) return null;
        return FindApproach(position, crystal, Hit);
    }

    internal static Vector3? FindApproach(Vector3 position, Vector3 crystal, Func<Vector3, Vector3, float, bool> hit)
    {
        var delta = crystal - position;
        if (!(delta.Length() <= IdyllshireTransferWatch.ApproachRadius) || MathF.Abs(delta.Y) > 4.5f) return null;
        if (CrystalDirection(position, crystal) is not { } direction) return null;
        return ClearStep(position, direction, false, hit);
    }

    // The object origin is nearly four metres above the lower plaza. Only the
    // short fallback step uses local collision probes. Never walk to the origin.
    private static Vector3? CrystalDirection(Vector3 position, Vector3 crystal)
    {
        var delta = crystal - position;
        if (!float.IsFinite(delta.LengthSquared())) return null;
        delta.Y = 0;
        return delta.Length() > IdyllshireTransferWatch.NearRadius ? Vector3.Normalize(delta) : null;
    }

    // Ask the selected mesh for an actual walkable endpoint inside GBR's
    // handoff range. A second attempt should not target the same blocked spot.
    internal static Vector3? FindCrystalGround(Vector3 position, Vector3 crystal, int attempt,
        Func<Vector3, Vector3?> nearest)
    {
        if (CrystalDirection(position, crystal) is not { } direction) return null;
        bool distant = Vector3.Distance(position, crystal) > IdyllshireTransferWatch.ApproachRadius;
        var side = new Vector3(-direction.Z, 0, direction.X);
        ReadOnlySpan<float> angles = attempt == 1 ? [0, .45f, -.45f] : [-.45f, .45f, 0];
        foreach (float angle in angles)
        {
            var candidate = crystal - 5.5f * (MathF.Cos(angle) * direction + MathF.Sin(angle) * side);
            // The walkable ring is about two metres below the object. A
            // distant start may be on a different level across the square.
            candidate.Y = distant ? crystal.Y - 2 : (position.Y + crystal.Y) * .5f;
            if (nearest(candidate) is not { } floor) continue;
            var snap = floor - candidate;
            if (MathF.Abs(snap.Y) <= 3 && snap.X * snap.X + snap.Z * snap.Z <= 1.5f * 1.5f &&
                Vector3.DistanceSquared(floor, crystal) <= 7.5f * 7.5f &&
                (distant || MathF.Abs(floor.Y - position.Y) <= 4.5f))
                return floor;
        }
        return null;
    }

    private static Vector3? ClearStep(Vector3 position, Vector3 direction, bool flying,
        Func<Vector3, Vector3, float, bool> hit)
    {
        var start = position + Vector3.UnitY * .5f;
        var end = position + direction * 3;
        if (hit(start, direction, 3.5f) || hit(start + Vector3.UnitY, direction, 3.5f)) return null;
        // Avoid stepping into empty space off a cliff.
        if (!flying && !hit(end + Vector3.UnitY * 1.5f, -Vector3.UnitY, 3)) return null;
        return end;
    }

    // All casts here are short local probes, never teleportation or a change to the route.
    internal static Vector3? FindClearTarget(RecoveryStep step, Vector3 position, bool flying, float angle,
        Func<Vector3, Vector3, float, bool> hit)
    {
        if (!float.IsFinite(position.LengthSquared()) || !float.IsFinite(angle)) return null;
        var up = Vector3.UnitY;
        var start = position + up * .5f;
        if (step == RecoveryStep.Ascend)
            return flying && !hit(start, up, 5.5f) ? position + up * 4 : null;
        if (step != RecoveryStep.Turn) return null;

        // Start at a random heading, then try the other sides if it is blocked.
        for (int i = 0; i < 4; i++, angle += MathF.PI / 2)
        {
            var direction = new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle));
            if (ClearStep(position, direction, flying, hit) is { } end) return end;
        }
        return null;
    }
}
