#if !IFZ_OFFLINE_HARNESS
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace IFZ.ModPack
{
    // Harmony runs the whole transpiler chain again when ANY patch is added. Its
    // public patch table still describes the previous chain while it does so. Only
    // our own synchronous install may optimize; all other passes (including IL
    // inspection) must pass through the input, even for a peer ordered after us.
    internal sealed class NativeRewrite
    {
        // A patch on a dependency does not rebuild its caller. This bundled pair
        // publishes every Patch/Unpatch (including replacement of existing keys)
        // in a shared dictionary. Read its revision, never its mutable entries.
        private static readonly Func<int> Revision = BindRevision();
        private volatile int _checkedRevision;
        [ThreadStatic] private static NativeRewrite _installing;
        private MethodInfo _rewrite;
        private Harmony _owner;
        private readonly Func<MethodInfo, bool> _conflict;
        internal MethodInfo Target { get; private set; }
        internal volatile bool Enabled;

        internal NativeRewrite(Func<MethodInfo, bool> conflict) { _conflict = conflict; }

        private static Func<int> BindRevision()
        {
            try
            {
                if (typeof(Harmony).Module.ModuleVersionId != new Guid("c1b76592-a291-4f0b-b3f3-cedfb35fd4e3")
                    || typeof(object).Module.ModuleVersionId != new Guid("321eb2db-7c6d-43ea-8fc3-9b54eaca3452")) return null;
                var shared = typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState", true);
                var state = AccessTools.Field(shared, "state");
                var table = typeof(Dictionary<MethodBase, byte[]>);
                var version = AccessTools.Field(table, "_version");
                if (state?.FieldType != table || !state.IsStatic || state.GetValue(null) == null
                    || version?.FieldType != typeof(int) || version.IsStatic) return null;
                var read = new DynamicMethod("ReadPatchRevision", typeof(int), Type.EmptyTypes, shared, true);
                var il = read.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, state);
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Ldfld, version);
                il.Emit(OpCodes.Ret);
                var result = (Func<int>)read.CreateDelegate(typeof(Func<int>));
                result();
                return result;
            }
            catch (Exception) { return null; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Active()
        {
            if (!Enabled) return false;
            int revision = Revision();
            return revision == _checkedRevision || CheckDependencies(revision);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool CheckDependencies(int revision)
        {
            try
            {
                if (!_conflict(Target))
                {
                    // Never credit a revision published during the scan.
                    _checkedRevision = revision;
                    return Enabled && revision == Revision();
                }
            }
            catch (Exception e) { ModPackLog.Warn("Native dependency check failed: " + e.Message); }
            Enabled = false;
            return false;
        }

        internal int Install(Harmony owner, MethodInfo target, MethodInfo rewrite)
        {
            if (Revision == null || Target != null || _installing != null) return 0;
            _owner = owner;
            _rewrite = rewrite;
            Target = target;
            _installing = this;
            bool installed = false;
            try
            {
                owner.Patch(target, null, null, new HarmonyMethod(rewrite) { priority = int.MinValue });
                installed = Enabled && Registered();
                return installed ? 1 : 0;
            }
            finally
            {
                _installing = null;
                if (!installed) Remove();
            }
        }

        internal bool Begin(MethodBase target)
        {
            if (_installing != this || Target != target) return false;
            _installing = null;
            _checkedRevision = Revision();
            // Close the gap between preflight and acquiring Harmony's patch lock.
            return !(Harmony.GetPatchInfo(target)?.Transpilers.Count > 0);
        }

        internal IEnumerable<CodeInstruction> Woven(IEnumerable<CodeInstruction> code)
        {
            Enabled = true;
            return code;
        }

        private bool Registered()
        {
            var info = Harmony.GetPatchInfo(Target);
            if (info != null)
                foreach (var patch in info.Transpilers)
                    if (patch.owner == _owner.Id && patch.PatchMethod == _rewrite) return true;
            return false;
        }

        internal void Remove()
        {
            Enabled = false;
            if (Target == null) return;
            // A peer can throw while Harmony rebuilds this target. Keep the handle
            // for the next lifecycle boundary and never install a second copy.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (Registered()) _owner.Unpatch(Target, HarmonyPatchType.Transpiler, _owner.Id);
                    if (!Registered()) { Target = null; return; }
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("Native optimization cleanup failed: " + Target + " | " + e.Message);
                }
            }
        }

        internal void Revalidate()
        {
            if (Target == null) return;
            try
            {
                if (Enabled && Registered())
                {
                    var info = Harmony.GetPatchInfo(Target);
                    if (info.Transpilers.Count == 1 && !_conflict(Target)) return;
                }
            }
            catch (Exception e) { ModPackLog.Warn("Native optimization recheck failed: " + Target + " | " + e.Message); }
            Remove();
        }
    }
}
#endif
