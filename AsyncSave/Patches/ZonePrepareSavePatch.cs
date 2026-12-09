using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;

namespace AsyncSave.Patches
{
    /// Lets ZoneSnapshot.Capture run other mods' ZoneSystem.PrepareSave hooks around a cheaper body.
    ///
    /// Mods put save-only global keys into m_tempGlobalKeysSaveClone from a PrepareSave postfix (Path of
    /// Valheiman keeps all of its world state in one such key, never in m_globalKeys), so skipping the
    /// method loses them. Vanilla's body also rehashes every generated zone and copies every location,
    /// which is what the capture exists to avoid, so this body builds only the key clone. The zone and
    /// location clones stay null: a hook that reads them throws, and SnapshotCoroutine falls back to
    /// vanilla for that save.
    [HarmonyPatch(typeof(ZoneSystem), nameof(ZoneSystem.PrepareSave))]
    internal static class ZonePrepareSavePatch
    {
        internal static bool StandIn;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            return BodySwitch.Prepend(instructions, il, AccessTools.Field(typeof(ZonePrepareSavePatch), nameof(StandIn)),
                                      AccessTools.Method(typeof(ZonePrepareSavePatch), nameof(Body)), true);
        }

        public static void Body(ZoneSystem zs)
        {
            zs.m_tempGeneratedZonesSaveClone = null;
            zs.m_tempGlobalKeysSaveClone = new HashSet<string>(zs.m_globalKeys);
            zs.m_tempLocationsSaveClone = null;
        }
    }
}
