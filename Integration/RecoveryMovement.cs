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

    internal static unsafe Vector3? Destination(RecoveryStep step, Vector3 position, bool flying)
    {
        var framework = Framework.Instance();
        if (framework == null || framework->BGCollisionModule == null) return null;
        return FindClearTarget(step, position, flying, Random.Shared.NextSingle() * MathF.Tau,
            static (start, direction, length) =>
                BGCollisionModule.RaycastMaterialFilter(start, direction, out _, length));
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
            var end = position + direction * 3;
            if (hit(start, direction, 3.5f) || hit(start + up, direction, 3.5f)) continue;
            // Avoid stepping into empty space off a cliff.
            if (!flying && !hit(end + up * 1.5f, -up, 3)) continue;
            return end;
        }
        return null;
    }
}
