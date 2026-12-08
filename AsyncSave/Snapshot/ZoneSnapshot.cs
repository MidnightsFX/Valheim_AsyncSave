using System.Collections.Generic;
using System.Reflection;
using AsyncSave.Util;
using HarmonyLib;

namespace AsyncSave.Snapshot
{
    /// Allocation-free stand-in for ZoneSystem.PrepareSave's three clones.
    ///
    /// Vanilla builds a new HashSet&lt;Vector2s&gt;, a new HashSet&lt;string&gt; and a new
    /// List&lt;LocationInstance&gt; on every save. On a mature world that is a full rehash of every
    /// generated zone plus a multi-megabyte copy of every location instance, all on the main
    /// thread in one frame. We copy into pooled arrays instead: HashSet/Dictionary CopyTo are
    /// linear slot walks with no hashing and, once the arrays have grown to world size, no
    /// allocation.
    ///
    /// Enumeration order is preserved, which is what keeps the output byte-identical:
    /// vanilla's clone is built by sequential Add over the source's slot order, and CopyTo
    /// walks those same slots in the same order.
    ///
    /// Arrays grow monotonically within a session and are handed back by ReleasePools when
    /// the world unloads - same policy as the other snapshot pools.
    internal static class ZoneSnapshot
    {
        /// Vector2s since the chunked save format - generated zones are stored as shorts now,
        /// and the on-disk record shrank with them.
        public static Vector2s[] Zones = new Vector2s[16384];
        public static int ZoneCount;

        public static ZoneSystem.LocationInstance[] Locations = new ZoneSystem.LocationInstance[8192];
        public static int LocationCount;

        public static string[] GlobalKeys = new string[64];
        public static int GlobalKeyCount;

        /// Scratch for the save-thread equivalent of vanilla's RemoveWhere filter. Kept
        /// separate from GlobalKeys so the capture stays intact and the write is repeatable
        /// (the verify harness runs the write twice).
        public static string[] FilteredKeys = new string[64];

        public static bool LocationsGenerated;

        /// Deliberately separate from SnapshotState.ReadyForWrite. ZoneSystem.Save runs after
        /// ZDOMan.SaveChunks (ZNet.SaveWorldThread), and that one clears its own flag on the way
        /// out - sharing a flag would drop the zone write into the vanilla path with null
        /// m_temp*SaveClone fields and NRE inside vanilla's try/catch.
        public static volatile bool Ready;

        /// The method Capture stands in for. Only ever called when another mod has patched it -
        /// see the global keys in Capture.
        private static readonly MethodInfo _zonePrepareSave =
            AccessTools.DeclaredMethod(typeof(ZoneSystem), nameof(ZoneSystem.PrepareSave));

        private static bool _loggedHooked;

        /// Main thread, no yields - the copy must be atomic with respect to zone generation.
        public static void Capture(ZoneSystem zs)
        {
            var zones = zs.m_generatedZones;
            Grow(ref Zones, zones.Count);
            zones.CopyTo(Zones, 0);
            ZoneCount = zones.Count;

            // LocationInstance is a struct holding a reference to a shared ZoneLocation, so
            // this copy aliases the same ZoneLocation objects the save thread will read
            // m_prefabName from. Vanilla's List clone aliases them identically - no new
            // cross-thread exposure.
            var locations = zs.m_locationInstances;
            Grow(ref Locations, locations.Count);
            locations.Values.CopyTo(Locations, 0);
            LocationCount = locations.Count;

            // Other mods hook ZoneSystem.PrepareSave to put their own global keys into the clone
            // vanilla is about to write - Path of Valheiman keeps its whole world state in one
            // such key and never adds it to m_globalKeys. Skipping PrepareSave skips those hooks,
            // so the key was missing from every async save and only a vanilla-path save (shutdown)
            // had it: a crash or a kill then loaded the world without it.
            //
            // There is no way to run the hooks without running the method, so when something has
            // patched it - and only then - call it and take the keys from its clone. That costs
            // vanilla's zone and location clones for this save; an unpatched game keeps the
            // allocation-free path. Zones and locations still come from the arrays above.
            HashSet<string> keys = zs.m_globalKeys;
            bool hooked = PrepareSaveIsPatched();
            if (hooked)
            {
                zs.PrepareSave();
                keys = zs.m_tempGlobalKeysSaveClone;
            }

            Grow(ref GlobalKeys, keys.Count);
            keys.CopyTo(GlobalKeys, 0);
            GlobalKeyCount = keys.Count;
            Grow(ref FilteredKeys, keys.Count);

            if (hooked)
            {
                // ZoneSavePatch writes from our arrays and never reaches the code that clears
                // these, so drop them here, as ZoneSystem.Save does on its way out. No vanilla
                // save can be holding them: a sync save aborts the snapshot before it prepares,
                // and an async one does not start while a save thread is alive.
                zs.m_tempGeneratedZonesSaveClone = null;
                zs.m_tempGlobalKeysSaveClone = null;
                zs.m_tempLocationsSaveClone = null;
            }

            LocationsGenerated = zs.LocationsGenerated;
        }

        /// Asked on every capture rather than cached: mods patch whenever they load, and one
        /// lookup per save costs nothing next to the save itself.
        private static bool PrepareSaveIsPatched()
        {
            if (_zonePrepareSave == null) return false;
            // Spelled out: a bare `Patches` is the AsyncSave.Patches namespace from in here.
            HarmonyLib.Patches info = Harmony.GetPatchInfo(_zonePrepareSave);
            bool patched = info != null
                        && (info.Prefixes.Count > 0 || info.Postfixes.Count > 0
                         || info.Transpilers.Count > 0 || info.Finalizers.Count > 0);
            if (patched && !_loggedHooked)
            {
                _loggedHooked = true;
                Log.Info("AsyncSave: ZoneSystem.PrepareSave is patched by another mod; running it during " +
                         "the zone capture so the global keys it adds are saved.");
            }
            return patched;
        }

        public static void Reset()
        {
            Ready = false;
        }

        /// Drop the arrays back to seed size when a world unloads - see SnapshotState.ReleasePools.
        public static void ReleasePools()
        {
            Ready = false;
            Zones = new Vector2s[16384];
            ZoneCount = 0;
            Locations = new ZoneSystem.LocationInstance[8192];
            LocationCount = 0;
            GlobalKeys = new string[64];
            GlobalKeyCount = 0;
            FilteredKeys = new string[64];
        }

        /// Size the arrays for a world before its first save, from the live counts. These are the
        /// grows Capture would otherwise do on the first save's closing block; WorldLoadPatch
        /// calls this on the loading screen instead.
        public static void Presize(int zones, int locations, int keys)
        {
            Grow(ref Zones, zones);
            Grow(ref Locations, locations);
            Grow(ref GlobalKeys, keys);
            Grow(ref FilteredKeys, keys);
        }

        private static void Grow<T>(ref T[] arr, int need)
        {
            if (arr.Length >= need) return;
            int cap = arr.Length < 16 ? 16 : arr.Length;
            while (cap < need) cap *= 2;
            arr = new T[cap];
        }
    }
}
