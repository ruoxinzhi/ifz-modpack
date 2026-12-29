using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace IFZ.ModPack
{
    // MeshAnimator flushes additions first, removes the first match for each queued disable,
    // then invokes every surviving animator in list order. Only accelerate the removal loop.
    internal static class MeshBatchOptimization
    {
#if !IFZ_OFFLINE_HARNESS
        internal static readonly NativeRewrite Hook = new NativeRewrite(target => HasDependencyConflict(target.DeclaringType));
#endif

        internal static int Apply(Harmony owner)
        {
#if IFZ_OFFLINE_HARNESS
            // The stub host has neither the MeshAnimator assembly nor Harmony's IL reader.
            return 0;
#else
            if (Hook.Target != null) return 0;
            var rewrite = typeof(MeshBatchOptimization).GetMethod(nameof(Rewrite), BindingFlags.NonPublic | BindingFlags.Static);
            try
            {
                var manager = Type.GetType("FSG.MeshAnimator.MeshAnimatorManager, MeshAnimator", false);
                if (manager == null) return 0;
                // 12.15 and 12.2 respectively. The earlier archived MeshAnimator DLLs equal 12.2.
                Guid build = manager.Module.ModuleVersionId;
                if (build != new Guid("ea1916f0-9a52-4b07-a330-1cb615feb7cb")
                    && build != new Guid("55b997fe-6f3c-4c39-a25d-13e94eb6ced2")) return 0;
                var tick = manager.GetMethod("UpdateTick", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, new[] { typeof(float) }, null);
                if (tick == null || tick.ReturnType != typeof(void) || Harmony.GetPatchInfo(tick)?.Transpilers.Count > 0
                    || HasDependencyConflict(manager))
                    return 0;
                return Hook.Install(owner, tick, rewrite);
            }
            catch (Exception e)
            {
                ModPackLog.Warn("Mesh animation batching unavailable: " + e.Message);
                return 0;
            }
#endif
        }

#if !IFZ_OFFLINE_HARNESS
        // Batching substitutes dictionary lookups for repeated List.Remove calls. Only do
        // that for the audited Unity comparison semantics and unmodified list operations.
        internal static bool HasDependencyConflict(Type manager)
        {
            var obj = typeof(UnityEngine.Object);
            if (obj.Module.ModuleVersionId != new Guid("d1993386-0053-4ca6-95aa-83f0db43ef43")) return true;
            var animator = manager.Assembly.GetType("FSG.MeshAnimator.IMeshAnimator", false);
            if (animator == null) return true;
            var list = typeof(List<>).MakeGenericType(animator);
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            return Patched(obj.GetMethod("Equals", new[] { typeof(object) }))
                || Patched(obj.GetMethod("GetHashCode", Type.EmptyTypes))
                || Patched(obj.GetMethod("op_Equality", new[] { obj, obj }))
                || Patched(obj.GetMethod("CompareBaseObjects", hidden))
                || Patched(obj.GetMethod("IsNativeObjectAlive", hidden))
                || Patched(obj.GetMethod("GetCachedPtr", BindingFlags.NonPublic | BindingFlags.Instance))
                || Patched(list.GetMethod("Remove", new[] { animator }))
                || Patched(list.GetMethod("IndexOf", new[] { animator }))
                || Patched(list.GetMethod("RemoveAt")) || Patched(list.GetMethod("RemoveRange"));
        }

        private static bool Patched(MethodBase method) => method == null || Harmony.GetPatchInfo(method)?.Owners.Count > 0;

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator, MethodBase __originalMethod)
        {
            if (!Hook.Begin(__originalMethod)) return instructions;
            var code = new List<CodeInstruction>(instructions);
            Type manager = __originalMethod.DeclaringType;
            if (HasDependencyConflict(manager)) return code;
            Type animator = manager.Assembly.GetType("FSG.MeshAnimator.IMeshAnimator", true);
            Type shader = manager.Assembly.GetType("FSG.MeshAnimator.ShaderAnimated.ShaderMeshAnimator", true);
            Type list = typeof(List<>).MakeGenericType(animator);
            const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            FieldInfo active = manager.GetField("_animators", fields), pending = manager.GetField("_removeAnimators", fields);
            // A later mod can cause Harmony to rebuild this method. Don't jump across anyone
            // else's instructions, labels or exception regions if the original loop changed.
            if (!animator.IsAssignableFrom(shader) || active?.FieldType != list || pending?.FieldType != list
                || code.Count != 62 || !code[9].LoadsField(pending) || !code[20].LoadsField(active)
                || !code[22].Calls(list.GetMethod("Remove", new[] { animator })) || !code[32].LoadsField(pending)
                || !code[33].Calls(list.GetMethod("Clear")) || !code[34].LoadsField(active)) return code;
            var original = PatchProcessor.GetOriginalInstructions(__originalMethod);
            for (int i = 9; i <= 34; i++)
            {
                if (code[i].opcode != original[i].opcode || code[i].blocks.Count != 0
                    || code[i].labels.Count != original[i].labels.Count) return code;
                if (original[i].operand is Label)
                {
                    int target = i == 12 ? 34 : i == 15 ? 28 : 16;
                    if (!(code[i].operand is Label label) || !code[target].labels.Contains(label)) return code;
                }
                else if (!Equals(code[i].operand, original[i].operand)) return code;
            }

            MethodInfo batch = typeof(MeshBatchOptimization).GetMethod(nameof(TryBatch), BindingFlags.NonPublic | BindingFlags.Static)
                .MakeGenericMethod(animator, shader);
            Label clear = generator.DefineLabel();
            code[32].labels.Add(clear);
            // The stock empty-queue test, Clear, NextTick, callbacks and exception handling stay native.
            code.InsertRange(13, new[] {
                new CodeInstruction(OpCodes.Ldsfld, active), new CodeInstruction(OpCodes.Ldsfld, pending),
                new CodeInstruction(OpCodes.Call, batch), new CodeInstruction(OpCodes.Brtrue, clear)
            });
            return Hook.Woven(code);
        }
#endif

        private sealed class Scratch<T> where T : class
        {
            [ThreadStatic] internal static Scratch<T> Current;
            internal readonly Dictionary<T, int> Counts = new Dictionary<T, int>();
            internal int[] Indices = new int[32];
        }

        internal static bool TryBatch<T, TAnimator>(List<T> active, List<T> pending) where T : class
        {
            int n = active.Count, m = pending.Count;
            // Measured crossover on Unity Mono. Small queues fall through to the original loop.
            if (n < 128 || m < 4 || ReferenceEquals(active, pending)) return false;
#if !IFZ_OFFLINE_HARNESS
            if (!Hook.Active()) return false;
#endif
            var scratch = Scratch<T>.Current ?? (Scratch<T>.Current = new Scratch<T>());
            var counts = scratch.Counts;
            int found = 0;
            try
            {
                // Plan all removals before touching either list. Only the game's own animator
                // type is eligible; custom implementations keep native equality and side effects.
                if (scratch.Indices.Length < Math.Min(n, m)) scratch.Indices = new int[Math.Min(n, m)];
                for (int i = 0; i < m; i++)
                {
                    T value = pending[i];
                    if (value == null || value.GetType() != typeof(TAnimator)) return false;
                    counts.TryGetValue(value, out int count);
                    counts[value] = count + 1;
                }
                for (int i = 0; i < n; i++)
                {
                    T value = active[i];
                    if (value == null || value.GetType() != typeof(TAnimator)) return false;
                    if (!counts.TryGetValue(value, out int count) || count == 0) continue;
                    scratch.Indices[found++] = i;
                    if (found == m) break;
                    counts[value] = count - 1;
                }
            }
            catch (Exception) { return false; }
            finally { counts.Clear(); }

            // No callbacks or allocation after this point. The private list belongs to the main thread.
            if (found == 0) return true;
            var indices = scratch.Indices;
            int dest = indices[0];
            if (indices[found - 1] - dest + 1 != found)
            {
                int next = 1;
                for (int src = dest + 1; src < n; src++)
                {
                    if (next < found && src == indices[next]) next++;
                    else active[dest++] = active[src];
                }
            }
            active.RemoveRange(dest, found);
            return true;
        }
    }
}
