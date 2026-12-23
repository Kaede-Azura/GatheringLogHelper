using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;

namespace GatheringLogHelper.Integration;

internal static class GbrParkingCheck
{
    // Cache only framework opcodes. The plugin and its load context can be replaced.
    private static readonly Dictionary<ushort, OpCode> Codes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .Where(op => op.OpCodeType != OpCodeType.Nternal)
        .ToDictionary(op => unchecked((ushort)op.Value));

    internal static bool IsSupported(MethodInfo setter)
    {
        try
        {
            if (setter.DeclaringType is not { } owner) return false;
            ReadOnlySpan<byte> il = setter.GetMethodBody()?.GetILAsByteArray();
            var typeArgs = owner.GetGenericArguments();
            var methodArgs = setter.GetGenericArguments();
            bool stops = false;
            while (!il.IsEmpty)
            {
                int value = il[0] == 0xfe ? 0xfe00 | il[1] : il[0];
                if (!Codes.TryGetValue((ushort)value, out var op)) return false;
                il = il[op.Size..];
                if (op.OperandType is OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineField)
                {
                    var member = setter.Module.ResolveMember(BinaryPrimitives.ReadInt32LittleEndian(il), typeArgs, methodArgs);
                    if (member == null || member.Name is "CloseGatheringAddons" or "AbortAutoGather") return false;
                    if ((op == OpCodes.Call || op == OpCodes.Callvirt) &&
                        member is MethodInfo { Name: "StopNavigation", IsStatic: false, IsGenericMethod: false } method &&
                        method.DeclaringType == owner && method.ReturnType == typeof(void) && method.GetParameters().Length == 0)
                        stops = true;
                }

                int size = op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or
                    OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString or
                    OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => checked(4 + 4 * (int)BinaryPrimitives.ReadUInt32LittleEndian(il)),
                    _ => -1
                };
                if ((uint)size > (uint)il.Length) return false;
                il = il[size..];
            }
            return stops;
        }
        catch (Exception)
        {
            // A truncated body, unresolved token or unavailable metadata cannot establish compatibility.
            return false;
        }
    }
}
