using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    // Avoid constructing a temporary Vector3 for each candidate in a native range query.
    // Leave the callers (in particular GetVisible's iteration, position reads and Add) intact.
    internal static class DistanceCheckOptimization
    {
        internal static bool Supports(Guid game, Guid unity)
        {
            if (unity != new Guid("d1993386-0053-4ca6-95aa-83f0db43ef43")) return false;
            switch (game.ToString("D"))
            {
                case "fb25902d-0a41-4387-a6de-431cdbdac50b":
                case "729c23ac-f153-4a1c-810f-517ce74b26ad":
                case "dd6b6b8f-af24-46c8-b2f6-ed05ca41cc41":
                case "bd42ef31-c451-43f5-bfc8-d5a684064bc1":
                case "a491db2a-be93-48f6-8b87-f0bded90c450":
                    return true;
                default:
                    return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool InRange(Vector3 a, Vector3 b, float distance)
        {
#if !IFZ_OFFLINE_HARNESS
            if (!Hook.Active()) return NativeRange(a, b, distance);
#endif
            // Match Vector3.op_Subtraction and get_sqrMagnitude, including their float
            // rounding and XYZ order. A negative distance is squared too; NaN must fail.
            float x = a.x - b.x, y = a.y - b.y, z = a.z - b.z;
            return x * x + y * y + z * z <= distance * distance;
        }

#if !IFZ_OFFLINE_HARNESS
        internal static readonly NativeRewrite Hook = new NativeRewrite(target => HasDependencyConflict());

        // Keep the fallback out of the warmed scalar body. An inlined Vector3
        // operation would ignore a subsequent Harmony detour on that operation.
        private delegate float Squared(ref Vector3 value);
        private static Func<Vector3, Vector3, Vector3> Subtract;
        private static Squared MagnitudeSquared;

        private static bool NativeRange(Vector3 a, Vector3 b, float distance)
        {
            var delta = Subtract(a, b);
            return MagnitudeSquared(ref delta) <= distance * distance;
        }
#endif

        internal static int Apply(Harmony owner)
        {
#if IFZ_OFFLINE_HARNESS
            return 0;
#else
            if (Hook.Target != null) return 0;
            try
            {
                Type ext = Type.GetType("Utilities.Extensions.VectorsExtensions, Ifz", false);
                Type vector = typeof(Vector3);
                if (ext == null || !Supports(ext.Module.ModuleVersionId, vector.Module.ModuleVersionId)) return 0;
                MethodInfo method = ext.GetMethod("InDistance", BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.DeclaredOnly, null, new[] { vector, vector, typeof(float) }, null);
                if (method == null || method.ReturnType != typeof(bool) || HasPatch(method)
                    || !IsStock(PatchProcessor.GetOriginalInstructions(method))) return 0;

                Subtract = (Func<Vector3, Vector3, Vector3>)vector.GetMethod("op_Subtraction", new[] { vector, vector })
                    .CreateDelegate(typeof(Func<Vector3, Vector3, Vector3>));
                MagnitudeSquared = (Squared)vector.GetMethod("get_sqrMagnitude").CreateDelegate(typeof(Squared));
                var rewrite = typeof(DistanceCheckOptimization).GetMethod(nameof(Rewrite),
                    BindingFlags.Static | BindingFlags.NonPublic);
                return Hook.Install(owner, method, rewrite);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("3D range optimization unavailable: " + e.Message);
                return 0;
            }
#endif
        }

        internal static bool HasDependencyConflict()
        {
#if IFZ_OFFLINE_HARNESS
            return false;
#else
            Type vector = typeof(Vector3);
            var ctor = vector.GetConstructor(new[] { typeof(float), typeof(float), typeof(float) });
            return HasPatch(ctor) || HasPatch(vector.GetMethod("op_Subtraction", new[] { vector, vector }))
                || HasPatch(vector.GetMethod("get_sqrMagnitude", Type.EmptyTypes));
#endif
        }

#if !IFZ_OFFLINE_HARNESS
        private static bool HasPatch(MethodBase method) => method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0;

        // Recheck the complete input on every Harmony rebuild. Earlier transpilers
        // changing the calculation, labels or flow keep their version of the body.
        private static bool IsStock(IList<CodeInstruction> body)
        {
            OpCode[] shape = { OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Call, OpCodes.Stloc_0,
                OpCodes.Ldloca_S, OpCodes.Call, OpCodes.Ldarg_2, OpCodes.Ldarg_2, OpCodes.Mul,
                OpCodes.Cgt_Un, OpCodes.Ldc_I4_0, OpCodes.Ceq, OpCodes.Ret };
            if (body.Count != shape.Length) return false;
            for (int i = 0; i < shape.Length; i++)
                if (body[i].opcode != shape[i] || body[i].labels.Count != 0 || body[i].blocks.Count != 0)
                    return false;
            if (!(body[4].operand is LocalVariableInfo local) || local.LocalIndex != 0
                || local.LocalType != typeof(Vector3)) return false;
            var vector = typeof(Vector3);
            var subtract = vector.GetMethod("op_Subtraction", new[] { vector, vector });
            var squared = vector.GetMethod("get_sqrMagnitude", Type.EmptyTypes);
            return !HasDependencyConflict() && body[2].Calls(subtract) && body[5].Calls(squared);
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (!Hook.Begin(__originalMethod)) return instructions;
            var body = new List<CodeInstruction>(instructions);
            if (!IsStock(body)) return body;
            var check = typeof(DistanceCheckOptimization).GetMethod(nameof(InRange),
                BindingFlags.NonPublic | BindingFlags.Static);
            return Hook.Woven(new[] { body[0], body[1], body[6], new CodeInstruction(OpCodes.Call, check), body[12] });
        }
#endif
    }
}
