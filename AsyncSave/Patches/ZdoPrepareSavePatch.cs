using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using AsyncSave.Snapshot;
using AsyncSave.Util;

namespace AsyncSave.Patches
{
    /// Swaps the bodies of ZDOMan.PrepareSave and ZDOExtraData.PrepareSave for ours while the snapshot
    /// calls them, so other mods' prefixes, postfixes and finalizers run around a prepared save that
    /// costs nothing extra to hand over (see PreparedSave). Every other caller - the vanilla fallback,
    /// the verify harness, the kill switch - still gets vanilla's body.
    [HarmonyPatch]
    internal static class ZdoPrepareSavePatch
    {
        internal static bool Active;

        private static bool _zdoManPatched;
        private static bool _extraDataPatched;
        private static bool _warnedTranspilers;

        private static MethodInfo ZdoManPrepare => AccessTools.DeclaredMethod(typeof(ZDOMan), nameof(ZDOMan.PrepareSave));
        private static MethodInfo ExtraDataPrepare => AccessTools.DeclaredMethod(typeof(ZDOExtraData), nameof(ZDOExtraData.PrepareSave));

        [HarmonyTranspiler]
        [HarmonyPatch(typeof(ZDOMan), nameof(ZDOMan.PrepareSave))]
        static IEnumerable<CodeInstruction> ZdoManTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            _zdoManPatched = true;
            return BodySwitch.Prepend(instructions, il, AccessTools.Field(typeof(ZdoPrepareSavePatch), nameof(Active)),
                                      AccessTools.Method(typeof(SnapshotCoroutine), nameof(SnapshotCoroutine.PrepareSaveBody)), true);
        }

        [HarmonyTranspiler]
        [HarmonyPatch(typeof(ZDOExtraData), nameof(ZDOExtraData.PrepareSave))]
        static IEnumerable<CodeInstruction> ExtraDataTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            _extraDataPatched = true;
            return BodySwitch.Prepend(instructions, il, AccessTools.Field(typeof(ZdoPrepareSavePatch), nameof(Active)),
                                      AccessTools.Method(typeof(PreparedSave), nameof(PreparedSave.PublishTables)), false);
        }

        /// Whether another mod hooks either PrepareSave, so this save has to call it. Patches are read
        /// at every save rather than once, because a mod may patch after the world loads.
        public static bool HookedByOthers()
        {
            if (!_zdoManPatched || !_extraDataPatched) return false;
            return HasForeignHooks(ZdoManPrepare) | HasForeignHooks(ExtraDataPrepare);
        }

        private static bool HasForeignHooks(MethodBase method)
        {
            var info = method == null ? null : Harmony.GetPatchInfo(method);
            if (info == null) return false;

            if (!_warnedTranspilers)
            {
                foreach (var t in info.Transpilers)
                {
                    if (t.owner == AsyncSavePlugin.PluginGUID) continue;
                    _warnedTranspilers = true;
                    Log.Warn($"AsyncSave: {t.owner} changes the body of {method.DeclaringType.Name}.{method.Name}. " +
                             "Background world saves replace that body, so its change does not apply to them.");
                }
            }

            return Foreign(info.Prefixes) || Foreign(info.Postfixes) || Foreign(info.Finalizers);
        }

        private static bool Foreign(IEnumerable<Patch> patches)
        {
            foreach (var p in patches)
            {
                if (p.owner != AsyncSavePlugin.PluginGUID) return true;
            }
            return false;
        }
    }

    internal static class BodySwitch
    {
        /// Puts `if (flag) { body(); return; }` in front of a void method's original body. The rest of
        /// the method is left as it was, so other mods' transpilers still find what they look for.
        public static IEnumerable<CodeInstruction> Prepend(IEnumerable<CodeInstruction> instructions, ILGenerator il,
                                                           FieldInfo flag, MethodInfo body, bool passThis)
        {
            var code = new List<CodeInstruction>(instructions);
            Label original = il.DefineLabel();
            code[0].labels.Add(original);

            var head = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldsfld, flag),
                new CodeInstruction(OpCodes.Brfalse, original),
            };
            if (passThis) head.Add(new CodeInstruction(OpCodes.Ldarg_0));
            head.Add(new CodeInstruction(OpCodes.Call, body));
            head.Add(new CodeInstruction(OpCodes.Ret));

            code.InsertRange(0, head);
            return code;
        }
    }
}
