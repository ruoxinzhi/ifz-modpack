using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    internal static class OutlinePassOptimization
    {
#if !IFZ_OFFLINE_HARNESS
        internal static readonly NativeRewrite Hook = new NativeRewrite(target => HasConflict(target.DeclaringType, target));
#endif

        internal static int Apply(Harmony owner)
        {
#if IFZ_OFFLINE_HARNESS
            return 0;
#else
            if (Hook.Target != null) return 0;
            try
            {
                var effect = Type.GetType("OutlineEffect.OutlineEffect, Ifz", false);
                if (effect == null || !Supported(effect.Module.ModuleVersionId)) return 0;
                var tick = effect.GetMethod("LateUpdate", BindingFlags.Public | BindingFlags.Instance |
                    BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (tick == null || tick.ReturnType != typeof(void) || HasConflict(effect)) return 0;
                var rewrite = typeof(OutlinePassOptimization).GetMethod(nameof(Rewrite), BindingFlags.NonPublic | BindingFlags.Static);
                return Hook.Install(owner, tick, rewrite);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("Building outline pass unavailable: " + e.Message);
                return 0;
            }
#endif
        }

#if !IFZ_OFFLINE_HARNESS
        private static bool Supported(Guid id)
        {
            return id == new Guid("fb25902d-0a41-4387-a6de-431cdbdac50b")
                || id == new Guid("729c23ac-f153-4a1c-810f-517ce74b26ad")
                || id == new Guid("dd6b6b8f-af24-46c8-b2f6-ed05ca41cc41")
                || id == new Guid("bd42ef31-c451-43f5-bfc8-d5a684064bc1")
                || id == new Guid("a491db2a-be93-48f6-8b87-f0bded90c450");
        }

        internal static bool HasConflict(Type effect, MethodBase ignore = null)
        {
            foreach (MethodBase method in Harmony.GetAllPatchedMethods())
            {
                if (method == ignore) continue;
                Type type = method.DeclaringType;
                if (type != effect && type != typeof(cakeslice.Outline) && type != typeof(BuildingOutline)
                    && type?.FullName != "OutlineEffect.MaterialMeshPair"
                    && !(type == typeof(Renderer) && method.Name == "get_isVisible")
                    && !(type?.FullName == "Gameplay.Buildings.Building" && method.Name == "get_LodRenderers")) continue;
                if (Harmony.GetPatchInfo(method)?.Owners.Count > 0) return true;
            }
            return false;
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator, MethodBase __originalMethod)
        {
            if (!Hook.Begin(__originalMethod)) return instructions;
            var code = new List<CodeInstruction>(instructions);
            if (HasConflict(__originalMethod.DeclaringType, __originalMethod)) return code;
            var getter = typeof(cakeslice.Outline).GetMethod("get_Renderers");
            var count = typeof(IReadOnlyCollection<Renderer>).GetMethod("get_Count");
            var item = typeof(IReadOnlyList<Renderer>).GetMethod("get_Item");
            // Harmony can rebuild the method after another mod changes it. Require the stock
            // loop, including its branch targets, before sharing a local between these reads.
            int first = code.Count == 390 ? 154 : 77;
            if ((code.Count != 390 && code.Count != 312) || !code[first].Calls(getter)
                || !code[first + 1].Calls(count) || !code[first + 7].Calls(getter)
                || !code[first + 9].Calls(item) || !code[first + 55].Calls(getter)
                || !code[first + 57].Calls(item)) return code;
            var original = PatchProcessor.GetOriginalInstructions(__originalMethod);
            if (original.Count != code.Count) return code;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode != original[i].opcode || code[i].labels.Count != original[i].labels.Count
                    || code[i].blocks.Count != original[i].blocks.Count) return code;
                if (original[i].operand is Label label)
                {
                    int to = original.FindIndex(c => c.labels.Contains(label));
                    if (to < 0 || !(code[i].operand is Label actual) || !code[to].labels.Contains(actual)) return code;
                }
                else if (original[i].operand is LocalBuilder local)
                {
                    if (!(code[i].operand is LocalBuilder actual) || local.LocalIndex != actual.LocalIndex) return code;
                }
                else if (!Equals(code[i].operand, original[i].operand)) return code;
            }

            var renderers = generator.DeclareLocal(typeof(IReadOnlyList<Renderer>));
            var repeat = typeof(OutlinePassOptimization).GetMethod(nameof(Repeat), BindingFlags.NonPublic | BindingFlags.Static);
            foreach (int index in new[] { first + 55, first + 7 })
            {
                code[index] = new CodeInstruction(OpCodes.Ldloc, renderers);
                code.Insert(index + 1, new CodeInstruction(OpCodes.Call, repeat));
            }
            // Capture the virtual getter's result for this outline only, before Count. No
            // data is kept across outlines, nested calls, cameras, frames or scene changes.
            code.InsertRange(first + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, renderers) });
            return Hook.Woven(code);
        }
#endif

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IReadOnlyList<Renderer> Repeat(cakeslice.Outline outline, IReadOnlyList<Renderer> first)
        {
#if !IFZ_OFFLINE_HARNESS
            if (!Hook.Active()) return outline.Renderers;
#endif
            // StructureOutline inherits the pure getter for the same readonly backing list.
            if (outline.GetType() == typeof(Cameras.StructureOutline)) return first;
            if (outline.GetType() != typeof(BuildingOutline) || !(first is List<Renderer> list)) return outline.Renderers;
            // BuildingOutline rescans the same LODs and writes slot zero on each read.
            // Native RemoveAt walks backwards: a removed prop cannot shift slot zero, and
            // removing zero ends this loop. Preserve the write and List enumerator semantics.
            list[0] = list[0];
            return list;
        }
    }
}
