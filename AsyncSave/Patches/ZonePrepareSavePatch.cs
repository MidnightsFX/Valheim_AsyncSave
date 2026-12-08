using System.Collections.Generic;
using HarmonyLib;

namespace AsyncSave.Patches
{
    /// Lets ZoneSnapshot.Capture run other mods' ZoneSystem.PrepareSave hooks without vanilla's body.
    ///
    /// Mods put save-only global keys into m_tempGlobalKeysSaveClone from a PrepareSave postfix (Path of
    /// Valheiman keeps all of its world state in one such key, never in m_globalKeys), so skipping the
    /// method loses them. Vanilla's body also rehashes every generated zone and copies every location,
    /// which is what the capture exists to avoid. HarmonyX runs every other prefix and every postfix when
    /// one prefix skips the original, so this one builds only the key clone. The zone and location clones
    /// stay null: a hook that reads them throws, and SnapshotCoroutine falls back to vanilla for that
    /// save. Transpilers on the body do not run here.
    [HarmonyPatch(typeof(ZoneSystem), nameof(ZoneSystem.PrepareSave))]
    internal static class ZonePrepareSavePatch
    {
        internal static bool StandIn;

        [HarmonyPriority(Priority.Last)]
        static bool Prefix(ZoneSystem __instance, bool __runOriginal)
        {
            if (!StandIn || !__runOriginal) return true;

            __instance.m_tempGeneratedZonesSaveClone = null;
            __instance.m_tempGlobalKeysSaveClone = new HashSet<string>(__instance.m_globalKeys);
            __instance.m_tempLocationsSaveClone = null;
            return false;
        }
    }
}
